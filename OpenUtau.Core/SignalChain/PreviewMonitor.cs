using System;
using System.Threading;
using NAudio.Wave;

namespace OpenUtau.Core.SignalChain;

// Preview is a device-only input. The running master, its meters and an
// independent export never consume this audio or wait for a file to decode.
internal sealed class PreviewMonitor : ISampleProvider, ISignalSource {
    internal sealed class Request(string? file) {
        internal readonly string? File = file;
        internal ISignalSource? Input;
        internal volatile bool Finished;
        int cursor;

        internal int Add(float[] buffer, int offset, int count) {
            if (Finished) return 0;
            var input = Volatile.Read(ref Input);
            if (input == null) return count; // Device stays ready during load.
            int end = input.Mix(cursor, buffer, offset, count);
            int read = Math.Clamp(end - cursor, 0, count);
            cursor = end;
            if (read < count) Finished = true;
            return read;
        }
    }

    Request? active;
    internal Request? Active => Volatile.Read(ref active);
    internal Request? Replace(Request? next) => Interlocked.Exchange(ref active, next);
    internal bool Remove(Request item) => Interlocked.CompareExchange(ref active, null, item) == item;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);
    public bool IsReady(int position, int count) => true;
    public int Mix(int position, float[] buffer, int index, int count) =>
        Active is { } item ? position + item.Add(buffer, index, count) : 0;

    public int Read(float[] buffer, int offset, int count) {
        Array.Clear(buffer, offset, count);
        return Mix(0, buffer, offset, count);
    }
}

// A single decoder feeds a single consumer. Both cursors count interleaved
// samples. Keep a bounded window even for hour-long recordings.
internal sealed class SamplePreview : ISignalSource {
    const int Capacity = 65536;
    readonly float[] samples = new float[Capacity];
    readonly float[] block = new float[4096];
    long produced, consumed;
    volatile bool complete;

    internal void Fill(ISampleProvider provider) {
        if (complete) return;
        while (produced - Volatile.Read(ref consumed) <= Capacity - block.Length) {
            int n = provider.Read(block, 0, block.Length);
            if (n == 0) { complete = true; return; }
            int slot = (int)(produced & (Capacity - 1));
            int first = Math.Min(n, Capacity - slot);
            for (int i = 0; i < n; i++) if (!float.IsFinite(block[i])) block[i] = 0;
            Array.Copy(block, 0, samples, slot, first);
            Array.Copy(block, first, samples, 0, n - first);
            Volatile.Write(ref produced, produced + n);
        }
    }

    public bool IsReady(int position, int count) => true;
    public int Mix(int position, float[] buffer, int index, int count) {
        bool eof = complete;
        int n = (int)Math.Min(Volatile.Read(ref produced) - consumed, count);
        if (n > 0) {
            int slot = (int)(consumed & (Capacity - 1));
            int first = Math.Min(n, Capacity - slot);
            MixBuffer.Sum(samples, slot, buffer, index, first);
            if (n > first) MixBuffer.Sum(samples, 0, buffer, index + first, n - first);
            Volatile.Write(ref consumed, consumed + n);
        }
        // On slow media let the monitor catch up without skipping audio or
        // delaying the project clock. A short read only signals a real EOF.
        return position + (eof ? n : count);
    }
}
