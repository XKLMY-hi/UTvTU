using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Editing;

// Coordinates are absolute project ticks, right edge excluded. Prepare copies
// before issuing any commands so a failure cannot leave half of a cut in place.
public static class PartRegion {
    public static UPart Copy(UProject project, UPart part, int from, int to, int destination) {
        if (from < part.position || to > part.End || from >= to || destination < 0 ||
            destination > int.MaxValue - (to - from)) throw new ArgumentOutOfRangeException(nameof(from));
        return part switch {
            UWavePart wave => Audio(project, wave, from, to, destination),
            UVoicePart voice => Voice(project, voice, from, to, destination),
            _ => throw new NotSupportedException(part.GetType().Name),
        };
    }

    static UWavePart Audio(UProject project, UWavePart wave, int from, int to, int destination) {
        if (wave.Missing) throw new InvalidOperationException("section.missing");
        var copy = wave.CopyForTiming(project, duplicate: true);
        var axis = project.timeAxis;
        copy.position = destination;
        int duration = to - from;
        if (wave.instrument == null) {
            var edit = UAudioEdit.Capture(project, wave).Slice(project, wave, from, to);
            copy.audio = edit;
            edit.SetHandles(project, copy);
            copy.Validate(new ValidateOptions(), project, project.tracks[wave.trackNo]);
            copy.fadein = Math.Clamp(wave.fadein - (from - wave.position), 0, copy.Duration);
            copy.fadeout = Math.Clamp(wave.fadeout - (wave.End - to), 0, copy.Duration);
            return copy;
        }
        if (wave.IsLiveInstrument || from == destination) {
            // Live instruments keep their editable score, phase and hidden notes.
            copy.skip = checked(wave.skip + from - wave.position);
        } else {
            // A recorded file is measured in samples. Moving across a tempo change
            // must not select a different piece of the recording.
            double at = axis.TickPosToMsPos(destination);
            double skipped = axis.MsBetweenTickPos(wave.position - wave.skip, from);
            copy.skip = Math.Max(0, checked(destination - axis.MsPosToTickPos(at - skipped)));
            duration = checked(axis.MsPosToTickPos(at + axis.MsBetweenTickPos(from, to)) - destination);
        }
        copy.trim = 0;
        var track = project.tracks[wave.trackNo];
        copy.Validate(new ValidateOptions(), project, track);
        copy.trim = Math.Max(0, copy.Duration - duration);
        copy.Validate(new ValidateOptions(), project, track);
        if (copy.Duration < 1) throw new InvalidOperationException("section.short");
        copy.fadein = Math.Clamp(wave.fadein - (from - wave.position), 0, copy.Duration);
        copy.fadeout = Math.Clamp(wave.fadeout - (wave.End - to), 0, copy.Duration);
        return copy;
    }

    static UVoicePart Voice(UProject project, UVoicePart part, int from, int to, int destination) {
        int left = from - part.position, right = to - part.position;
        var result = new UVoicePart {
            name = part.name, comment = part.comment, Unknown = part.Unknown?.Copy(),
            position = destination, trackNo = part.trackNo, duration = to - from,
        };
        foreach (var original in part.notes) {
            int begin = Math.Max(original.position, left), end = Math.Min(original.End, right);
            if (end <= begin) continue;
            // UNote.Validate would silently lengthen shorter fragments into the
            // next clip. Reject the operation and let the user move the boundary.
            if (end - begin < 10) throw new InvalidOperationException("section.short");
            var note = original.Clone();
            note.position = begin - left;
            note.duration = end - begin;
            if (begin > original.position || end < original.End) {
                var axis = project.timeAxis;
                double lead = axis.MsBetweenTickPos(part.position + original.position, part.position + begin);
                if (lead > 0) {
                    foreach (var point in note.pitch.data) point.X -= (float)lead;
                    note.pitch.snapFirst = false;
                }
                var vibrato = note.vibrato;
                double start = original.End - original.duration * vibrato.length / 100d;
                double cut = Math.Max(start, begin);
                if (cut > start) {
                    double delta = axis.TickPosToMsPos(part.position + cut) - axis.TickPosToMsPos(part.position + start);
                    vibrato.shift = (float)((vibrato.shift + delta * 100 / vibrato.period) % 100);
                }
                vibrato.length = (float)(100 * Math.Max(0, end - cut) / note.duration);
            }
            result.notes.Add(note);
        }
        CopyCurves(part, result, left, right);
        return result;
    }

    internal static void CopyCurves(UVoicePart part, UVoicePart result, int left, int right) {
        result.curves = part.curves.Select(c => SliceCurve(c, left, right)).ToList();
        result.maskedCurves = part.maskedCurves.Select(c => SliceRuns(c, left, right)).ToList();
    }

    static UCurve SliceCurve(UCurve source, int left, int right) {
        var target = new UCurve(source.abbr) { descriptor = source.descriptor };
        if (source.xs.Count == 0) return target;
        void Add(int x, int y) { target.xs.Add(x - left); target.ys.Add(y); }
        if (source.xs[0] < left && source.xs[^1] > left && source.xs.BinarySearch(left) < 0)
            Add(left, source.Sample(left));
        for (int i = 0; i < source.xs.Count; i++) {
            if (source.xs[i] >= left && source.xs[i] <= right) Add(source.xs[i], source.ys[i]);
        }
        if (source.xs[0] < right && source.xs[^1] > right && source.xs.BinarySearch(right) < 0)
            Add(right, source.Sample(right));
        return target;
    }

    static UMaskedCurve SliceRuns(UMaskedCurve source, int left, int right) {
        var target = new UMaskedCurve(source.abbr);
        const int step = UMaskedCurve.interval;
        foreach (var run in source.runs) {
            if (run.End < left || run.x > right || run.ys.Length == 0) continue;
            int start = Math.Max(0, (int)Math.Ceiling((run.x - (double)left) / step) * step);
            int end = Math.Min(right, run.End) - left;
            if (end < start) continue;
            var values = new float[(end - start) / step + 1];
            for (int i = 0; i < values.Length; i++)
                source.TrySample(left + start + i * step, out values[i]);
            target.runs.Add(new UMaskedRun { x = start, ys = values });
        }
        return target;
    }
}
