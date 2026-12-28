using System;
using System.IO.MemoryMappedFiles;
using System.Threading;

namespace OpenUtau.Core.Vst;

public enum InstrumentOutput { Device, DeviceWithMeter, SharedMemory, Resident }

public readonly record struct InstrumentPcmBlock(long Sequence, long Generation, long Frame, int Frames);

// A single child writes complete stereo blocks. Readers never block, retry a torn write,
// or reuse a block from an older play/seek. No mapping is opened for frozen playback.
public sealed class InstrumentPcm : IDisposable {
    public const int Rate = InstrumentRender.Rate;
    public const int FramesPerBlock = InstrumentRender.Block;
    public const int SamplesPerBlock = FramesPerBlock * 2;
    public const int Capacity = 8;
    const int Header = 64;
    const int SlotSize = Header + SamplesPerBlock * sizeof(float);
    const int Size = Header + SlotSize * Capacity;
    readonly MemoryMappedFile file;
    readonly MemoryMappedViewAccessor view;
    long sequence, generation;
    int closed;

    internal InstrumentPcm(string pipe, bool writer) {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The isolated instrument host requires Windows.");
        string name = @"Local\" + pipe + "-pcm";
        file = writer ? MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.ReadWrite) :
            MemoryMappedFile.CreateNew(name, Size);
        try {
            view = file.CreateViewAccessor(0, Size, writer ? MemoryMappedFileAccess.ReadWrite : MemoryMappedFileAccess.Read);
            if (writer) Reset();
        } catch {
            file.Dispose();
            throw;
        }
    }

    static int Address(long number) => Header + (int)(number & (Capacity - 1)) * SlotSize;

    public long Latest {
        get {
            if (Volatile.Read(ref closed) != 0) return 0;
            try { return view.ReadInt64(0); }
            catch (ObjectDisposedException) { return 0; }
        }
    }

    internal void Reset() {
        view.Write(8, ++generation);
        Thread.MemoryBarrier();
        view.Write(0, 0L);
    }

    internal void Write(long frame, float[] samples, int offset, int frames) {
        if (frames is < 1 or > FramesPerBlock || frame < 0)
            throw new ArgumentOutOfRangeException(nameof(frames));
        long number = ++sequence;
        int slot = Address(number);
        // The two sequence reads in TryRead must bracket one completed write.
        view.Write(slot, -number);
        Thread.MemoryBarrier();
        view.Write(slot + 8, generation);
        view.Write(slot + 16, frame);
        view.Write(slot + 24, frames);
        view.WriteArray(slot + Header, samples, offset, frames * 2);
        Thread.MemoryBarrier();
        view.Write(slot, number);
        Thread.MemoryBarrier();
        view.Write(0, number);
    }

    // The caller supplies storage once. On failure no residual audio remains in the buffer.
    public bool TryRead(long number, float[] stereo, out InstrumentPcmBlock block) {
        if (stereo.Length < SamplesPerBlock) throw new ArgumentException("A full stereo block is required.", nameof(stereo));
        block = default;
        Array.Clear(stereo, 0, SamplesPerBlock);
        if (number <= 0 || Volatile.Read(ref closed) != 0) return false;
        try {
            int slot = Address(number);
            if (view.ReadInt64(slot) != number) return false;
            Thread.MemoryBarrier();
            long epoch = view.ReadInt64(slot + 8);
            long frame = view.ReadInt64(slot + 16);
            int count = view.ReadInt32(slot + 24);
            if (epoch <= 0 || frame < 0 || count is < 1 or > FramesPerBlock) return false;
            view.ReadArray(slot + Header, stereo, 0, count * 2);
            Thread.MemoryBarrier();
            if (view.ReadInt64(slot) == number && view.ReadInt64(8) == epoch) {
                block = new InstrumentPcmBlock(number, epoch, frame, count);
                return true;
            }
        } catch (ObjectDisposedException) { }
        Array.Clear(stereo, 0, SamplesPerBlock);
        return false;
    }

    public void Dispose() {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        view.Dispose();
        file.Dispose();
    }
}
