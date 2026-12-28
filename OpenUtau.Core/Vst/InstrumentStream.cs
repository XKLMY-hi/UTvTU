using System;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Threading;

namespace OpenUtau.Core.Vst;

// One producer (plug-in process) and one consumer (project output). The IPC control pipe
// is not involved in audio delivery. Both cursors carry a generation so an old output
// callback cannot consume or advance samples belonging to a new seek.
internal unsafe sealed class InstrumentStream : IDisposable {
    internal const int Capacity = 65536; // stereo frames, power of two
    const int Header = 192;
    const int Size = Header + Capacity * 2 * sizeof(float);
    readonly MemoryMappedFile mapping;
    readonly MemoryMappedViewAccessor view;
    readonly EventWaitHandle wake;
    byte* address;
    int closed, readers;

    internal InstrumentStream(string key, bool producer) {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        string name = @"Local\" + key + "-timeline";
        mapping = producer ? MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.ReadWrite) :
            MemoryMappedFile.CreateNew(name, Size);
        try {
            view = mapping.CreateViewAccessor(0, Size, MemoryMappedFileAccess.ReadWrite);
            wake = producer ? EventWaitHandle.OpenExisting(name + "-wake") :
                new EventWaitHandle(false, EventResetMode.AutoReset, name + "-wake");
            byte* ptr = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            address = ptr + view.PointerOffset;
            // Touch the host's own mapping before starting the child. The child
            // filling a shared page need not populate the host's page tables.
            // A producer attaches to an existing session and must not clear it.
            if (!producer) Samples.Clear();
        } catch {
            if (address != null) view?.SafeMemoryMappedViewHandle.ReleasePointer();
            wake?.Dispose();
            view?.Dispose();
            mapping.Dispose();
            throw;
        }
    }

    ref long Produced => ref *(long*)address;
    ref long Consumed => ref *(long*)(address + 64);
    ref int Parked => ref *(int*)(address + 132);
    ref int Failure => ref *(int*)(address + 128);
    Span<float> Samples => new(address + Header, Capacity * 2);
    static long Cursor(int generation, int frame) => ((long)generation << 32) | (uint)frame;
    static int Epoch(long cursor) => (int)(cursor >> 32);
    static int Frame(long cursor) => (int)cursor;

    // Producer operations. The worker always joins the producer before unmapping.
    internal void Begin(int generation, int start) {
        if (generation <= 0 || start < 0) throw new ArgumentOutOfRangeException();
        Volatile.Write(ref Produced, Cursor(generation, start));
        Volatile.Write(ref Consumed, Cursor(generation, start));
        Volatile.Write(ref Failure, 0);
    }

    internal int Requested(int generation) {
        long value = Volatile.Read(ref Consumed);
        return Epoch(value) == generation ? Frame(value) : int.MaxValue;
    }

    internal void Write(int generation, int frame, ReadOnlySpan<float> stereo) {
        int frames = stereo.Length / 2;
        if (frame < 0 || stereo.Length != 2 * frames || frames <= 0 || frames > Capacity)
            throw new ArgumentOutOfRangeException(nameof(stereo));
        int end = checked(frame + frames);
        if ((long)end - Requested(generation) > Capacity)
            throw new InvalidOperationException("The live instrument queue is full.");
        int slot = (frame & (Capacity - 1)) * 2;
        int count = Math.Min(stereo.Length, Capacity * 2 - slot);
        stereo[..count].CopyTo(Samples.Slice(slot));
        stereo[count..].CopyTo(Samples);
        Volatile.Write(ref Produced, Cursor(generation, end));
    }

    internal void Fail(int generation) => Volatile.Write(ref Failure, generation);
    internal void Signal() => wake.Set();
    // Windows can run the high-priority producer synchronously on Set(), costing
    // the audio callback a sizable part of its deadline. Poll *only on the worker*
    // during playback. Park indefinitely on pause or before a distant first part.
    internal void WaitForRead(int generation, int observed, bool park, int milliseconds) {
        if (!park) {
            wake.WaitOne(milliseconds);
            return;
        }
        Interlocked.Exchange(ref Parked, 1);
        try {
            // The consumer may have advanced between filling the ring and arming.
            if (Requested(generation) == observed) wake.WaitOne();
        } finally { Volatile.Write(ref Parked, 0); }
    }

    // No locks, allocations, IPC requests, spin or waiting on the host audio thread.
    // Retirement and unmapping can race with a final callback on a detached output.
    bool Enter() {
        Interlocked.Increment(ref readers);
        if (Volatile.Read(ref closed) == 0) return true;
        Interlocked.Decrement(ref readers);
        return false;
    }

    internal bool Failed(int generation) {
        if (!Enter()) return true;
        try { return Volatile.Read(ref Failure) == generation; }
        finally { Interlocked.Decrement(ref readers); }
    }

    internal int BufferedFrames(int generation) {
        if (!Enter()) return 0;
        try {
            long head = Volatile.Read(ref Consumed);
            long tail = Volatile.Read(ref Produced);
            return Epoch(head) == generation && Epoch(tail) == generation ? Math.Max(0, Frame(tail) - Frame(head)) : 0;
        } finally { Interlocked.Decrement(ref readers); }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int Read(int generation, int frame, Span<float> output) {
        if (frame < 0 || output.Length % 2 != 0 || output.Length > Capacity * 2) throw new ArgumentOutOfRangeException();
        if (!Enter()) return 0;
        try {
            long head = Volatile.Read(ref Consumed);
            if (Epoch(head) != generation || frame < Frame(head)) return 0;
            long tail = Volatile.Read(ref Produced);
            if (Epoch(tail) != generation) return 0;
            int frames = output.Length / 2;
            int available = Math.Clamp(Frame(tail) - frame, 0, frames);
            if (available != 0) {
                int slot = (frame & (Capacity - 1)) * 2;
                int first = Math.Min(2 * available, Capacity * 2 - slot);
                Samples.Slice(slot, first).CopyTo(output);
                Samples[..(available * 2 - first)].CopyTo(output[first..]);
            }
            int next = checked(frame + frames);
            // Advance by the requested duration even on underflow. Late MIDI must
            // never shift other tracks or be replayed after the playhead has moved.
            if (Interlocked.CompareExchange(ref Consumed, Cursor(generation, next), head) != head ||
                Epoch(Volatile.Read(ref Produced)) != generation) return 0;
            WakeParkedWriter();
            return available;
        } finally { Interlocked.Decrement(ref readers); }
    }

    internal bool WriterParked => Volatile.Read(ref Parked) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void WakeParkedWriter() {
        if (WriterParked && Interlocked.Exchange(ref Parked, 0) != 0) wake.Set();
    }

    internal void Retire(int generation) {
        if (!Enter()) return;
        try {
            while (true) {
                long value = Volatile.Read(ref Consumed);
                if (Epoch(value) != generation || Frame(value) == int.MaxValue) return;
                if (Interlocked.CompareExchange(ref Consumed, Cursor(generation, int.MaxValue), value) == value) {
                    // Active producers check this cursor before each block and
                    // after a bounded wait. Waking all of them from Stop can
                    // preempt the UI with several plug-in resets at once.
                    WakeParkedWriter();
                    return;
                }
            }
        } finally { Interlocked.Decrement(ref readers); }
    }

    public void Dispose() {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        SpinWait.SpinUntil(() => Volatile.Read(ref readers) == 0);
        view.SafeMemoryMappedViewHandle.ReleasePointer();
        address = null;
        wake.Dispose();
        view.Dispose();
        mapping.Dispose();
    }
}
