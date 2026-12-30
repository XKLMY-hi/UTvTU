using System;
using System.Linq;
using System.Runtime.CompilerServices;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Vst;

// Only the playback rack retains projections. A long MIDI file is unchanged on
// most seeks. Compare the mutable project by value before reusing a schedule.
// Each entry is scoped to its first clip and does not keep any project alive.
internal sealed partial class InstrumentScoreCache {
    readonly record struct Note(int Tick, int Length, int Key, int Velocity, int Channel) {
        internal Note(UInstrumentNote n) : this(n.Tick, n.Length, n.Key, n.Velocity, n.Channel) { }
    }

    sealed class Clip(UWavePart part) {
        readonly int position = part.position, end = part.End, skip = part.skip;
        readonly Note[] notes = part.instrument!.Notes.Select(n => new Note(n)).ToArray();

        internal bool Matches(UWavePart current) {
            var events = current.instrument!.Notes;
            if (current.position != position || current.End != end || current.skip != skip ||
                    events.Count != notes.Length) return false;
            for (int i = 0; i < notes.Length; ++i) {
                if (notes[i] != new Note(events[i])) return false;
            }
            return true;
        }
    }

    sealed record Entry(Clip[] Clips, InstrumentClock Clock, int Resolution, InstrumentNote[] Score);
    readonly ConditionalWeakTable<UWavePart, Entry> previous = new();

    internal InstrumentNote[]? Find(UWavePart[] parts, InstrumentClock clock, int resolution) {
        if (!previous.TryGetValue(parts[0], out var entry) || parts.Length != entry.Clips.Length ||
                entry.Resolution != resolution || !clock.Changes.AsSpan().SequenceEqual(entry.Clock.Changes))
            return null;
        for (int i = 0; i < parts.Length; ++i) {
            if (!entry.Clips[i].Matches(parts[i])) return null;
        }
        return entry.Score;
    }

    internal void Store(UWavePart[] parts, InstrumentClock clock, int resolution, InstrumentNote[] score) {
        // The copy is only useful for substantial scores. Avoid retaining extra
        // state for short phrases or for an uncommitted editor draft.
        if (score.Length < 512) return;
        previous.AddOrUpdate(parts[0], new Entry(parts.Select(p => new Clip(p)).ToArray(), clock, resolution, score));
    }

    internal void ClearLegacy() => previous.Clear();
    internal void Clear() {
        previous.Clear();
        scores.Clear();
    }
}
