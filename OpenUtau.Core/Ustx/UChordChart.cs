using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace OpenUtau.Core.Ustx;

// Numeric values are part of the UTV desktop format.
public enum UScaleMode { Major = 1, NaturalMinor = 2, HarmonicMinor = 3 }

public enum UChordQuality {
    Major = 1, Minor = 2, Diminished = 3, Augmented = 4, Suspended2 = 5, Suspended4 = 6,
    Seventh = 7, Major7 = 8, Minor7 = 9, HalfDiminished7 = 10, Diminished7 = 11,
    Sixth = 12, Minor6 = 13, Add9 = 14, Power = 15, MinorMajor7 = 16, AugmentedMajor7 = 17
}

// Project ticks, half open. Bass is an optional absolute pitch class, including
// non-chord bass notes. Adjacent equal symbols remain separate rhythmic events.
public sealed record UChord([property: JsonRequired] Guid Id, [property: JsonRequired] int Start,
        [property: JsonRequired] int End, [property: JsonRequired] int Root,
        [property: JsonRequired] UChordQuality Quality, int? Bass = null) {
    public static UChord Create(int start, int end, int root, UChordQuality quality, int? bass = null) {
        var chord = new UChord(Guid.NewGuid(), start, end, root, quality, bass);
        chord.Validate();
        return chord;
    }

    internal void Validate() {
        if (Id == Guid.Empty || Start < 0 || End <= Start || (uint)Root >= 12 || !Enum.IsDefined(Quality) ||
                Bass is < 0 or > 11)
            throw new InvalidDataException("Invalid chord or tick range.");
    }
}

// A snapshot is shared by the timeline, harmony tools and undo queue. No edits
// in-place, no overlapping chords and no implicit continuation through gaps.
public sealed class UChordChart {
    public static UChordChart Empty { get; } = new(UScaleMode.Major, []);
    public UScaleMode Scale { get; }
    public IReadOnlyList<UChord> Events { get; }
    [JsonIgnore] public int EndTick => Events.Count == 0 ? 0 : Events[^1].End;
    [JsonIgnore] public bool IsEmpty => Events.Count == 0 && Scale == UScaleMode.Major;

    [JsonConstructor]
    public UChordChart(UScaleMode scale, IReadOnlyList<UChord> events) {
        if (!Enum.IsDefined(scale) || events == null || events.Any(chord => chord == null))
            throw new InvalidDataException("Invalid chord chart.");
        Scale = scale;
        var ordered = events.OrderBy(chord => chord.Start).ToArray();
        var ids = new HashSet<Guid>();
        int end = 0;
        foreach (var item in ordered) {
            item.Validate();
            if (item.Start < end || !ids.Add(item.Id))
                throw new InvalidDataException("Overlapping or duplicate chords.");
            end = item.End;
        }
        Events = Array.AsReadOnly(ordered);
    }

    public bool Same(UChordChart? other) => this == other ||
        other != null && Scale == other.Scale && Events.SequenceEqual(other.Events);

    // First event whose end is strictly after tick. May be Count.
    public int FirstAfter(int tick) {
        int lo = 0, hi = Events.Count;
        while (lo < hi) {
            int mid = lo + (hi - lo) / 2;
            if (Events[mid].End <= tick) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    public UChord? At(int tick) {
        int index = FirstAfter(tick);
        return index < Events.Count && Events[index].Start <= tick ? Events[index] : null;
    }

    public IEnumerable<UChord> InRange(int start, int end) {
        if (start >= end) yield break;
        for (int i = FirstAfter(start); i < Events.Count && Events[i].Start < end; ++i)
            yield return Events[i];
    }

    public UChordChart WithScale(UScaleMode scale) => scale == Scale ? this : new(scale, Events);

    // Preserve the parts of boundary chords outside the user selection.
    public UChordChart Replace(int start, int end, params UChord[] replacement) {
        if (start < 0 || end <= start || replacement.Any(chord => chord.Start < start || chord.End > end))
            throw new ArgumentOutOfRangeException(nameof(start));
        var kept = new List<UChord>(Events.Count + replacement.Length);
        foreach (var chord in Events) {
            if (chord.End <= start || chord.Start >= end) {
                kept.Add(chord);
                continue;
            }
            if (chord.Start < start) kept.Add(chord with { End = start });
            if (chord.End > end)
                kept.Add(chord with { Start = end, Id = chord.Start < start ? Guid.NewGuid() : chord.Id });
        }
        kept.AddRange(replacement);
        return new(Scale, kept);
    }
}
