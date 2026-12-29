using System;
using System.Collections.Generic;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Editing;

public readonly record struct ChordRange(int Start, int End) {
    // A ruler selection is explicit. Otherwise edit the chord under the pointer
    // or the unoccupied portion of that measure, respecting meter changes.
    public static ChordRange At(UProject project, int tick, int left = 0, int right = 0) {
        if (left >= 0 && right > left) return new(left, right);
        tick = Math.Max(0, tick);
        var chart = project.Harmony;
        if (chart.At(tick) is { } current) return new(current.Start, current.End);
        project.timeAxis.TickPosToBarBeat(tick, out int bar, out _, out _);
        int start = project.timeAxis.BarBeatToTickPos(bar, 0);
        int end = project.timeAxis.BarBeatToTickPos(bar + 1, 0);
        int next = chart.FirstAfter(tick);
        if (next > 0) start = Math.Max(start, chart.Events[next - 1].End);
        if (next < chart.Events.Count) end = Math.Min(end, chart.Events[next].Start);
        return new(start, end);
    }

    public const int MaxSlots = 128;

    // Text editing and preview do not mutate the project. Every token spans one
    // equal subdivision. Use cumulative integer boundaries to avoid tick drift.
    public bool TryFill(UChordChart chart, string text, out UChordChart result, out string error) {
        result = chart;
        error = "";
        var tokens = text.Split((char[]?)null, MaxSlots + 1, StringSplitOptions.RemoveEmptyEntries);
        if (Start < 0 || End <= Start || tokens.Length is 0 or > MaxSlots || tokens.Length > End - Start)
            return false;
        var events = new List<UChord>();
        long length = End - Start;
        for (int i = 0; i < tokens.Length; ++i) {
            if (tokens[i] == "-") continue;
            if (!ChordSymbols.TryRead(tokens[i], out int root, out var quality, out var bass)) {
                error = tokens[i];
                return false;
            }
            int from = Start + (int)(length * i / tokens.Length);
            int to = Start + (int)(length * (i + 1) / tokens.Length);
            var old = chart.At(from);
            events.Add(old != null && old.Start == from && old.End == to
                ? old with { Root = root, Quality = quality, Bass = bass }
                : UChord.Create(from, to, root, quality, bass));
        }
        var updated = chart.Replace(Start, End, events.ToArray());
        if (!updated.Same(chart)) result = updated;
        return true;
    }

    // A one-way copy. The musician can change every note and swap instruments
    // without writing back into the harmonic guide.
    public IReadOnlyList<UInstrumentNote> ToMidi(UChordChart chart) {
        var notes = new List<UInstrumentNote>();
        int[] previous = [];
        int last = -1;
        foreach (var chord in chart.InRange(Start, End)) {
            int left = Math.Max(Start, chord.Start);
            int right = Math.Min(End, chord.End);
            int tick = left - Start;
            void Add(int key, int velocity) => notes.Add(new UInstrumentNote {
                Key = key, Tick = tick, Length = right - left, Velocity = velocity
            });
            Add(36 + (chord.Bass ?? chord.Root), 84);
            previous = Voicing(chord, left == last ? previous : []);
            foreach (var key in previous) Add(key, 74);
            last = right;
        }
        return notes;
    }

    // Compare compact inversions in a fixed register. Prefer nearby keys and
    // keep common tones in place rather than shifting the whole chord in parallel.
    static int[] Voicing(UChord chord, int[] previous) {
        var offsets = ChordSymbols.Intervals(chord.Quality);
        int count = offsets.Length;
        var result = new int[count];
        Span<int> candidate = stackalloc int[count];
        int best = int.MaxValue;
        for (int bottom = 52; bottom <= 67; bottom++) {
            int lowest = (bottom + 12 - chord.Root) % 12;
            bool matches = false;
            for (int i = 0; i < count; i++) {
                int offset = (offsets[i] + 12 - lowest) % 12;
                matches |= offset == 0;
                candidate[i] = bottom + offset;
            }
            if (!matches) continue;
            candidate.Sort();
            int cost = 0;
            for (int i = 0; i < count; i++) {
                int distance = Math.Abs(candidate[i] - 63);
                cost += distance;
                if (previous.Length == 0) continue;
                int closest = int.MaxValue;
                foreach (var old in previous) closest = Math.Min(closest, Math.Abs(candidate[i] - old));
                cost += 10 * closest * closest + Math.Abs(candidate[i] - previous[Math.Min(i, previous.Length - 1)]);
            }
            if (cost >= best) continue;
            best = cost;
            candidate.CopyTo(result);
        }
        return result;
    }
}
