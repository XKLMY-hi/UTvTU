using System;
using System.Linq;
using System.Runtime.CompilerServices;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Vst;

// Cache schedules, never audio: modulation, effects and release tails still run
// on each pass. A shared part may move, change roles, or be restored by undo.
// Compare the actual playable fields, not just its name, note count or identity.
internal sealed partial class InstrumentScoreCache {
    readonly record struct KeyEvent(int Tick, int Length, int Tone, NotePerformance Performance) {
        internal KeyEvent(UNote note) : this(note.position, note.duration, note.tone, note.Playing) { }
    }

    // The projection and its comparison copy are read under the same part lock.
    internal sealed class ScoreClip(UVoicePart part) {
        readonly int position = part.position;
        readonly KeyEvent[] notes = part.notes.Select(n => new KeyEvent(n)).ToArray();

        internal bool Matches(UVoicePart part) {
            lock (part) {
                if (position != part.position || notes.Length != part.notes.Count) return false;
                int index = 0;
                foreach (var note in part.notes)
                    if (notes[index++] != new KeyEvent(note)) return false;
                return true;
            }
        }
    }

    sealed record TrackScore(ScoreClip[] Clips, int Resolution, int Until, LiveInstrumentPlan[] Plans);
    readonly ConditionalWeakTable<UTrack, TrackScore> scores = new();

    internal LiveInstrumentPlan[]? Find(UTrack track, UVoicePart[] parts, InstrumentClock clock, int resolution, int until) {
        if (!scores.TryGetValue(track, out var entry) || parts.Length != entry.Clips.Length ||
                entry.Until != until || entry.Resolution != resolution) return null;
        var first = entry.Plans[0];
        if (first.TrackNo != track.TrackNo || first.Sound.Uid != track.Sound!.PluginUid ||
                first.Sound.State != track.Sound.StateBase64 || first.Name != track.Sound.Name ||
                !clock.Changes.AsSpan().SequenceEqual(first.Clock.Changes)) return null;
        for (int i = 0; i < parts.Length; i++) if (!entry.Clips[i].Matches(parts[i])) return null;
        return entry.Plans;
    }

    internal void Store(UTrack track, ScoreClip[] clips, int resolution, int until, LiveInstrumentPlan[] plans) =>
        scores.AddOrUpdate(track, new TrackScore(clips, resolution, until, plans));

    internal void Forget(UTrack track) => scores.Remove(track);
}
