using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using K4os.Hash.xxHash;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Vst;

/// <summary>Compare the musical clock heard by a frozen clip, in clip-relative ticks.
/// A move inside a constant tempo region and changes before or after the clip are immaterial.</summary>
public static class InstrumentTiming {
    const string Format = "1-";
    internal const int TailSeconds = 2;

    public static string? Capture(TimeAxis axis, int resolution, int origin, UInstrumentClip clip) {
        if (clip.Notes is not { Count: > 0 } || resolution <= 0) return null;
        int length = 0;
        foreach (var note in clip.Notes) {
            if (note == null || !note.IsValid()) return null;
            length = Math.Max(length, note.Tick + note.Length);
        }
        long last = (long)origin + length;
        if (last >= int.MaxValue) return null;
        double endMs = axis.TickPosToMsPos(last) + TailSeconds * 1000;
        int end = (int)Math.Min(int.MaxValue, Math.Ceiling(axis.MsPosToNonExactTickPos(endMs)));
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(resolution);
        writer.Write(length);
        int numerator = 0, denominator = 0;
        double bpm = 0;
        void Write(int tick) {
            var signature = axis.TimeSignatureAtTick(tick);
            double tempo = axis.GetBpmAtTick(tick);
            if (tempo == bpm && signature.beatPerBar == numerator && signature.beatUnit == denominator) return;
            writer.Write((long)tick - origin);
            writer.Write(bpm = tempo);
            writer.Write(numerator = signature.beatPerBar);
            writer.Write(denominator = signature.beatUnit);
        }
        Write(origin);
        foreach (var change in axis.TemposBetweenTicks(origin, end)) {
            if (change.position > origin && change.position < end && axis.TickPosToMsPos(change.position) < endMs)
                Write(change.position);
        }
        return Format + XXH64.DigestOf(buffer.GetBuffer(), 0, (int)buffer.Length).ToString("X16");
    }

    public static bool NeedsUpdate(UProject project, UWavePart part) {
        if (part.instrument is not { Live: false, FrozenTiming: { } stamp } clip ||
            !stamp.StartsWith(Format, StringComparison.Ordinal) || stamp.Length != Format.Length + 16) return false;
        long origin = (long)part.position - part.skip;
        return origin is >= int.MinValue and < int.MaxValue &&
            Capture(project.timeAxis, project.resolution, (int)origin, clip) is { } current && current != stamp;
    }

    public static IReadOnlyList<UWavePart> StaleClips(UProject project) =>
        project.parts.OfType<UWavePart>().Where(wave => NeedsUpdate(project, wave))
            .OrderBy(wave => wave.trackNo).ThenBy(wave => wave.position).ToArray();
}
