using System;
using System.IO;
using OpenUtau.Core.SignalChain;

namespace OpenUtau.Core.Ustx;

/// <summary>A non-destructive window into the decoded recording. Frame numbers
/// are at the playback rate, independent of the tempo at the destination.</summary>
public sealed record UAudioEdit {
    public const double MinGainDb = -60, MaxGainDb = 24;
    public int SourceFrames { get; init; }
    public int StartFrame { get; init; }
    public int Frames { get; init; }
    public double GainDb { get; init; }
    public bool Reverse { get; init; }
    // A cut through a fade keeps the original slope and phase, including on
    // the shorter side of the cut. A new handle gesture resets that side.
    public int InLength { get; init; }
    public int InOffset { get; init; }
    public int OutLength { get; init; }
    public int OutOffset { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitNull)]
    public UAudioWarp? Warp { get; init; }

    // A cut through a stretched clip maps endpoints back into the same
    // original. Repeated pitch changes never build up resampling loss.
    internal UAudioEdit Retime(double durationRatio, double semitones) {
        Validate();
        if (!(durationRatio is >= .5 and <= 2) || !(semitones is >= -12 and <= 12))
            throw new ArgumentOutOfRangeException(nameof(durationRatio));
        int start = Warp?.OriginalAt(StartFrame) ?? StartFrame;
        int end = Warp?.OriginalAt(StartFrame + Frames) ?? StartFrame + Frames;
        int rawFrames = Warp?.OriginalFrames ?? SourceFrames;
        start = Math.Min(rawFrames - 1, start);
        int length = Math.Max(1, end - start);
        int output = checked((int)Math.Round(length * durationRatio, MidpointRounding.AwayFromZero));
        if (Math.Abs(Frames - output) <= 1 && Warp?.Semitones == semitones &&
                Math.Abs(Warp.OutputFrames - durationRatio * Warp.InputFrames) < 1e-6) return this;
        var warp = output == length && semitones == 0 ? null : new UAudioWarp {
            OriginalFrames = rawFrames, InputStart = start, InputFrames = length,
            OutputFrames = output, Semitones = semitones,
        };
        int Scale(int value) => checked((int)Math.Round(value * (double)output / Frames));
        return this with {
            SourceFrames = warp == null ? rawFrames : output,
            StartFrame = warp == null ? start : 0, Frames = output, Warp = warp,
            InLength = Scale(InLength), InOffset = Scale(InOffset),
            OutLength = Scale(OutLength), OutOffset = Scale(OutOffset),
        };
    }

    internal int Before => Reverse ? SourceFrames - StartFrame - Frames : StartFrame;
    internal int After => SourceFrames - Frames - Before;
    internal static int Frame(UProject project, int tick) =>
        checked((int)(project.timeAxis.TickPosToMsPos(tick) * AudioSettings.SampleRate / 1000));
    internal static double Ms(int frames) => frames * (1000d / AudioSettings.SampleRate);

    internal void Validate() {
        Warp?.Validate();
        if ((Warp != null && Warp.OutputFrames != SourceFrames) ||
            Frames < 1 || StartFrame < 0 || SourceFrames < Frames || StartFrame > SourceFrames - Frames ||
            !double.IsFinite(GainDb) || GainDb < MinGainDb || GainDb > MaxGainDb ||
            InOffset < 0 || InOffset > InLength || OutOffset < 0 || OutOffset > OutLength)
            throw new InvalidDataException("Invalid audio edit.");
    }

    /// <summary>Take a playback-frame snapshot of the current source window, including legacy tick handles.</summary>
    public static UAudioEdit Capture(UProject project, UWavePart part) {
        if (part.instrument != null || part.Missing) throw new InvalidOperationException("section.missing");
        if (part.audio != null) return part.audio;
        int Frames(double ms) => checked((int)(ms * AudioSettings.SampleRate / 1000));
        int total = part.Samples != null && part.channels > 0 ? part.Samples.Length / part.channels :
            checked((int)Math.Round(part.fileDurationMs * AudioSettings.SampleRate / 1000));
        int start = Frames(part.GetSkipMs(project));
        int length = total - start - Frames(part.GetTrimMs(project));
        if (start < 0 || length <= 0 || length > total - start)
            throw new InvalidOperationException("section.short");
        return new UAudioEdit {
            SourceFrames = total, StartFrame = start, Frames = length,
            InLength = Frames(project.timeAxis.MsBetweenTickPos(part.position, part.position + part.fadein)),
            OutLength = Frames(project.timeAxis.MsBetweenTickPos(part.End - part.fadeout, part.End)),
        };
    }

    internal UAudioEdit Slice(UProject project, UWavePart part, int from, int to) {
        int origin = Frame(project, part.position);
        int left = from <= part.position ? 0 : Math.Clamp(Frame(project, from) - origin, 0, Frames);
        int right = to >= part.End ? Frames : Math.Clamp(Frame(project, to) - origin, 0, Frames);
        if (right <= left) throw new InvalidOperationException("section.short");
        return this with {
            StartFrame = StartFrame + (Reverse ? Frames - right : left),
            Frames = right - left,
            InOffset = (int)Math.Min(InLength, (long)InOffset + left),
            OutOffset = (int)Math.Min(OutLength, (long)OutOffset + Frames - right),
        };
    }

    internal UAudioEdit Resize(UProject project, UWavePart part, int ticks, bool fromStart) {
        int delta = fromStart
            ? Frame(project, part.position) - Frame(project, part.position - ticks)
            : Frame(project, part.End + ticks) - Frame(project, part.End);
        delta = Math.Clamp(delta, 1 - Frames, fromStart ? Before : After);
        return this with {
            StartFrame = fromStart != Reverse ? StartFrame - delta : StartFrame,
            Frames = Frames + delta,
        };
    }

    internal UAudioEdit Fade(UProject project, UWavePart part, int ticks, bool fromStart) {
        int frames = fromStart
            ? Frame(project, part.position + ticks) - Frame(project, part.position)
            : Frame(project, part.End) - Frame(project, part.End - ticks);
        return fromStart
            ? this with { InLength = Math.Max(0, frames), InOffset = 0 }
            : this with { OutLength = Math.Max(0, frames), OutOffset = 0 };
    }

    // Project the frame-precise bounds back onto the existing timeline handles.
    internal void SetHandles(UProject project, UWavePart part) {
        var axis = project.timeAxis;
        double start = axis.TickPosToMsPos(part.position);
        int end = axis.MsPosToTickPos(start + Ms(Frames));
        part.skip = Math.Max(0, part.position - axis.MsPosToTickPos(start - Ms(Before)));
        part.trim = Math.Max(0, axis.MsPosToTickPos(start + Ms(Frames + After)) - end);
    }
}
