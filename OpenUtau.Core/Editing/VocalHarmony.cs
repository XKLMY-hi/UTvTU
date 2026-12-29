using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Editing;

public enum VocalInterval { ThirdAbove, ThirdBelow, SixthAbove, SixthBelow, OctaveAbove, OctaveBelow, Unison }

public readonly record struct HarmonyNote(
    int Position, int Length, int Lead, int Tone, string Lyric, bool ChordTone);

/// <summary>A preview of a new monophonic part. No live notes, plug-ins or
/// synthesizer jobs are created until the user accepts the proposal.</summary>
public sealed class VocalHarmony {
    readonly UProject project;
    readonly UVoicePart source;
    readonly int start, duration, tonic;
    readonly UChordChart chart;
    readonly UNote[] originals;
    readonly int originalCount;

    public UTrack Lead { get; }
    public IReadOnlyList<HarmonyNote> Notes { get; }
    public int IncludedByTie { get; }
    public int Lowest { get; }
    public int Highest { get; }
    public int ChordTones { get; }
    public bool InRange => Lowest >= 0 && Highest <= 127;
    public bool IsCurrent {
        get {
            if (!project.parts.Contains(source) || start != source.position || duration != source.Duration ||
                    originalCount != source.notes.Count || chart != project.Harmony || tonic != project.key ||
                    project.tracks.ElementAtOrDefault(source.trackNo) != Lead) return false;
            for (int i = 0; i < originals.Length; i++) {
                var note = originals[i];
                var item = Notes[i];
                if (!source.notes.Contains(note) || note.position != item.Position || note.duration != item.Length ||
                        note.lyric != item.Lyric || note.tone != item.Lead) return false;
            }
            return true;
        }
    }

    public VocalHarmony(UProject project, UVoicePart source, IEnumerable<UNote> selected,
            VocalInterval interval, bool followChords) {
        if (!project.parts.Contains(source) || (uint)source.trackNo >= project.tracks.Count)
            throw new InvalidOperationException("harmony.stale");
        if (!Enum.IsDefined(interval)) throw new ArgumentOutOfRangeException(nameof(interval));
        this.project = project;
        this.source = source;
        Lead = project.tracks[source.trackNo];
        start = source.position;
        duration = source.Duration;
        tonic = project.key;
        chart = project.Harmony;
        originalCount = source.notes.Count;

        // Extends may not have been recomputed yet. Recreate the grouping from
        // contiguous '+' lyrics so selecting the tail never drops the vowel onset.
        var all = source.notes.ToArray();
        var chosen = selected.ToHashSet();
        if (chosen.Count > 0 && !chosen.IsSubsetOf(all))
            throw new InvalidOperationException("harmony.stale");
        var taken = new List<UNote>();
        for (int i = 0; i < all.Length;) {
            int first = i++;
            bool include = chosen.Count == 0 || chosen.Contains(all[first]);
            while (i < all.Length && all[i - 1].End == all[i].position && all[i].lyric.StartsWith('+')) {
                include |= chosen.Contains(all[i]);
                ++i;
            }
            if (include) for (int j = first; j < i; ++j) taken.Add(all[j]);
        }
        if (taken.Count == 0) throw new InvalidOperationException("harmony.empty");
        IncludedByTie = chosen.Count == 0 ? 0 : taken.Count - chosen.Count;
        originals = taken.ToArray();

        var notes = new HarmonyNote[taken.Count];
        int previousEnd = -1, previousOffset = 0;
        int lowest = int.MaxValue, highest = int.MinValue, followed = 0;
        for (int i = 0; i < taken.Count; ++i) {
            var note = taken[i];
            if (note.position < 0 || note.duration < 10 || note.position < previousEnd ||
                    (long)note.position + note.duration > duration || (long)start + note.End > int.MaxValue)
                throw new InvalidOperationException("harmony.overlap");

            int tone = Transpose(note.tone, tonic, chart.Scale, interval);
            bool chordTone = false;
            if (followChords && interval is (VocalInterval.ThirdAbove or VocalInterval.ThirdBelow or
                    VocalInterval.SixthAbove or VocalInterval.SixthBelow) &&
                    chart.At(start + note.position) is { } chord) {
                int motion = previousEnd == note.position ? previousOffset : tone - note.tone;
                if (TryChordTone(chord, note.tone, tone, motion, interval, out var aligned)) {
                    tone = aligned;
                    chordTone = true;
                    ++followed;
                }
            }
            notes[i] = new(note.position, note.duration, note.tone, tone, note.lyric, chordTone);
            lowest = Math.Min(lowest, tone);
            highest = Math.Max(highest, tone);
            previousEnd = note.End;
            previousOffset = tone - note.tone;
        }
        Notes = Array.AsReadOnly(notes);
        Lowest = lowest;
        Highest = highest;
        ChordTones = followed;
    }

    static int Transpose(int tone, int tonic, UScaleMode mode, VocalInterval interval) {
        if (interval == VocalInterval.Unison) return tone;
        if (interval == VocalInterval.OctaveAbove) return tone + 12;
        if (interval == VocalInterval.OctaveBelow) return tone - 12;
        int direction = interval is VocalInterval.ThirdAbove or VocalInterval.SixthAbove ? 1 : -1;
        int remaining = interval is VocalInterval.ThirdAbove or VocalInterval.ThirdBelow ? 2 : 5;
        var scale = ChordSymbols.Scale(mode);
        while (remaining > 0) {
            tone += direction;
            if (scale.Contains(((tone - tonic) % 12 + 12) % 12)) --remaining;
        }
        return tone;
    }

    static bool TryChordTone(UChord chord, int lead, int target, int priorOffset, VocalInterval interval, out int tone) {
        bool third = interval is VocalInterval.ThirdAbove or VocalInterval.ThirdBelow;
        int best = int.MaxValue;
        tone = target;
        var intervals = ChordSymbols.Intervals(chord.Quality);
        // Stay on the requested side of the lead, and do not collapse an
        // upper sixth to near-unison or let a lower third cross below an octave.
        for (int distance = third ? 2 : 6; distance <= (third ? 7 : 11); distance++) {
            int offset = target > lead ? distance : -distance;
            int candidate = lead + offset;
            int pitchClass = ((candidate - chord.Root) % 12 + 12) % 12;
            bool matches = false;
            foreach (int pitch in intervals) matches |= pitch % 12 == pitchClass;
            if (!matches) continue;
            int cost = 16 * Math.Abs(candidate - target) + Math.Abs(offset - priorOffset);
            if (cost < best) {
                tone = candidate;
                best = cost;
            }
        }
        return best != int.MaxValue;
    }

    public (UTrack Track, UVoicePart Part) Create(string name) {
        if (!IsCurrent) throw new InvalidOperationException("harmony.stale");
        if (!InRange) throw new InvalidOperationException("harmony.range");
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException(nameof(name));
        var track = Lead.CopyVoiceSettings(Lead.TrackNo + 1, name.Trim());
        track.Volume = -6;
        track.Muted = project.tracks.Any(t => t.Solo);
        track.Routing = TrackRouting.Direct.Output(Lead.Routing.Group);

        // Retain the full clip length for a whole-part copy. For a disjoint
        // selection keep its gaps and slice the curves to the two outer notes.
        bool full = Notes.Count == originalCount;
        int left = full ? 0 : originals[0].position;
        int right = full ? duration : originals[^1].End;
        var part = new UVoicePart {
            position = start + left, Duration = right - left, name = track.TrackName, trackNo = track.TrackNo,
            comment = source.comment, Unknown = source.Unknown?.Copy()
        };
        if (full) {
            part.curves = source.curves.Select(curve => curve.Clone()).ToList();
            part.maskedCurves = source.maskedCurves.Select(curve => curve.Clone()).ToList();
        } else PartRegion.CopyCurves(source, part, left, right);
        for (int i = 0; i < Notes.Count; ++i) {
            var note = originals[i].Clone();
            note.position -= left;
            note.tone = Notes[i].Tone;
            part.notes.Add(note);
        }
        part.BindVoice(project, track, exactLength: true);
        return (track, part);
    }
}
