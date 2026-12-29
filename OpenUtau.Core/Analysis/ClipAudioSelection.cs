using System;
using System.IO;
using System.Threading;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Analysis;

/// <summary>One immutable analysis input for both note and pitch prediction.
/// Start and end use absolute timeline ticks, with the end excluded.</summary>
public sealed class ClipAudioSelection {
    public int Start { get; }
    public int End { get; }
    public int SampleRate => AudioSettings.SampleRate;
    internal float[] Mono { get; }

    ClipAudioSelection(int start, int end, float[] mono) =>
        (Start, End, Mono) = (start, end, mono);

    public static (int Start, int End) Intersect(UWavePart clip, int rangeStart, int rangeEnd) =>
        rangeStart < rangeEnd
            ? (Math.Max(clip.position, rangeStart), Math.Min(clip.End, rangeEnd))
            : (clip.position, clip.End);

    public static ClipAudioSelection Read(UProject project, UWavePart clip, int start, int end,
            CancellationToken token = default) {
        token.ThrowIfCancellationRequested();
        if (clip.IsLiveInstrument) throw new InvalidOperationException("Freeze the instrument before analysis.");
        if (start < clip.position || end > clip.End || start >= end)
            throw new ArgumentOutOfRangeException(nameof(start));
        if (clip.WaitForSamples(token) is { } error)
            throw new InvalidDataException("Could not decode the selected clip.", error);
        var source = clip.TrimSamples(project);
        int Frame(int tick) => checked((int)(project.timeAxis.TickPosToMsPos(tick) * AudioSettings.SampleRate / 1000));
        int first = Frame(start);
        int count = checked(Frame(end) - first);
        if (count < 1) throw new InvalidDataException("Empty audio selection.");
        var mono = new float[count];
        var buffer = new float[8192];
        for (int i = 0; i < count;) {
            token.ThrowIfCancellationRequested();
            int frames = Math.Min(count - i, buffer.Length / 2);
            Array.Clear(buffer, 0, frames * 2);
            source.Mix(checked((first + i) * 2), buffer, 0, frames * 2);
            for (int j = 0; j < frames; j++)
                mono[i + j] = .5f * (buffer[j * 2] + buffer[j * 2 + 1]);
            i += frames;
        }
        return new ClipAudioSelection(start, end, mono);
    }
}
