using System;

namespace OpenUtau.Core.SignalChain;

// Frame boundaries are shared by the master, metronome and isolated instruments.
// The device keeps running across a wrap; each source sees exact project positions.
internal readonly record struct PlaybackLoop(int First, int End, int FirstTick) {
    internal int MapFrame(long frame) => frame < End ? (int)frame :
        First + (int)((frame - First) % (End - First));

    internal int Sample(int sample) => sample < End * 2 ? sample :
        First * 2 + (sample - First * 2) % ((End - First) * 2);

    internal int Span(int sample, int remaining) => Math.Min(remaining, End * 2 - sample);
}

internal sealed class LoopingSource(ISignalSource input, PlaybackLoop loop) : ISignalSource {
    internal PlaybackLoop Loop { get; } = loop.End > loop.First && loop.First >= 0 && loop.End <= int.MaxValue / 2
        ? loop : throw new ArgumentOutOfRangeException(nameof(loop));

    public bool IsReady(int position, int count) {
        // Check both sides of the seam before advancing a single streaming cursor.
        while (count > 0) {
            int sample = Loop.Sample(position);
            int n = Loop.Span(sample, count);
            if (!input.IsReady(sample, n)) return false;
            position += n;
            count -= n;
        }
        return true;
    }

    public int Mix(int position, float[] buffer, int index, int count) {
        while (count > 0) {
            int sample = Loop.Sample(position);
            int n = Loop.Span(sample, count);
            // Silence up to the end marker is part of the selected range.
            input.Mix(sample, buffer, index, n);
            position += n;
            index += n;
            count -= n;
        }
        return position;
    }

    public void Reset() => input.Reset();
}
