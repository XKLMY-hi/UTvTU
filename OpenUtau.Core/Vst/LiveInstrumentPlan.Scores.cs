using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Vst;

internal sealed partial record LiveInstrumentPlan {
    // Unlayered note edits can be sent to the running producer. An edit
    // that adds a new gain layer requires a different routing graph.
    internal bool Revisable => !Draft && Sound.ScoreLane == 0 && VoiceFades == null && OutputFades == null;

    internal static LiveInstrumentPlan ForAssignment(UProject project, UTrack track) =>
        new(LiveSound.ForTrack(track), track.TrackNo, track.Sound!.Name!, 0, 0, 0, 0, [],
            InstrumentClock.Capture(project.timeAxis, 0, Rate, project.resolution), false);

    // Each track drives a single synth across clip boundaries. Capture only MIDI
    // performance here. Text and singing parameters remain on the original notes.
    internal static LiveInstrumentPlan[] CaptureScores(UProject project, int startTick = 0, int endTick = -1,
            int trackNo = -1, IReadOnlyCollection<int>? selected = null, UTrack? previewPatch = null,
            InstrumentScoreCache? cache = null) {
        if (!project.tracks.Any(t => t.IsInstrument)) return [];
        var axis = project.timeAxis;
        var parts = project.parts.OfType<UVoicePart>().Where(p =>
            (trackNo == -1 || p.trackNo == trackNo) && (selected == null || selected.Contains(p.trackNo)) &&
            project.tracks[p.trackNo].IsInstrument && (endTick == -1 || p.position < endTick));
        var plans = new List<LiveInstrumentPlan>();
        var clock = InstrumentClock.Capture(axis, 0, Rate, project.resolution);
        int start = Frame(axis, startTick);
        int until = endTick == -1 ? int.MaxValue : Frame(axis, endTick);
        foreach (var group in parts.GroupBy(p => p.trackNo)) {
            var track = project.tracks[group.Key];
            bool editing = track == previewPatch;
            var ordered = group.OrderBy(p => p.position).ToArray();
            int count = ordered.Sum(p => p.notes.Count);
            InstrumentScoreCache.ScoreClip[]? copy = null;
            if (cache != null && !editing) {
                if (count < 512) cache.Forget(track);
                else {
                    if (cache.Find(track, ordered, clock, project.resolution, until) is { } cached) {
                        foreach (var layer in cached) if (layer.End > start) plans.Add(layer);
                        continue;
                    }
                    copy = new InstrumentScoreCache.ScoreClip[ordered.Length];
                }
            }
            var notes = new List<InstrumentNote>(count);
            Dictionary<int, InstrumentEnvelope>? fades = null;
            int first = int.MaxValue, end = 0;
            for (int i = 0; i < ordered.Length; i++) {
                var part = ordered[i];
                lock (part) {
                    if (copy != null) copy[i] = new InstrumentScoreCache.ScoreClip(part);
                    foreach (var note in part.notes) {
                        if (note.tone is < 0 or > 127 || note.duration <= 0)
                            throw new InvalidDataException("Invalid instrument note.");
                        int tick = checked(part.position + note.position);
                        int on = Math.Max(0, Frame(axis, tick));
                        if (on >= until) break;
                        int off = Frame(axis, checked(tick + note.duration));
                        if (off <= on || editing && off <= start) continue;
                        var performance = note.Playing;
                        if (performance.FadeInTicks > 0 || performance.FadeOutTicks > 0) {
                            var fade = InstrumentEnvelope.Capture(axis, tick, note.duration, on, off, performance);
                            if (fade.Active) (fades ??= new()).Add(notes.Count, fade);
                        }
                        notes.Add(new(notes.Count, on, off, note.tone, performance.Velocity / 127f, performance.Channel - 1));
                        first = Math.Min(first, on);
                        end = Math.Max(end, off);
                    }
                }
            }
            // A patch editor is one live synth. Audition its raw sound on
            // the track before any per-note output envelopes. An empty
            // score gets a single transient key without editing the part.
            if (editing && notes.Count == 0) {
                first = start;
                end = checked(start + Rate / 2);
                notes.Add(new(0, first, end, 60, 0.75f, 0));
            }
            if (notes.Count == 0) continue;
            end = checked(end + InstrumentTiming.TailSeconds * Rate);
            if (end <= start) continue;
            if (end > int.MaxValue / 2) throw new InvalidDataException("Instrument timeline is too long.");
            var plan = new LiveInstrumentPlan(LiveSound.ForTrack(track), track.TrackNo, track.Sound!.Name!,
                first, end, 0, 0, notes.ToArray(), clock, editing);
            if (fades == null || editing) {
                plans.Add(plan);
                if (copy != null) cache!.Store(track, copy, project.resolution, until, [plan]);
            } else {
                var layers = plan.WithFades(fades).ToArray();
                foreach (var layer in layers) if (layer.End > start) plans.Add(layer);
                if (copy != null) cache!.Store(track, copy, project.resolution, until, layers);
            }
        }
        return plans.ToArray();
    }

    // New note-ons outside the delivery have already been excluded. Send a
    // real note-off at the cut for held keys, then let the instrument decay.
    // Never render the unused rest of a sustained note in a short selection.
    internal LiveInstrumentPlan ForDelivery(int cut, int tail) {
        if (First >= cut || tail < 0) throw new ArgumentOutOfRangeException();
        long last = 0;
        InstrumentNote[] notes = Notes;
        for (int i = 0; i < notes.Length; i++) {
            if (notes[i].End > cut) {
                if (ReferenceEquals(notes, Notes)) notes = Notes.ToArray();
                notes[i] = notes[i] with { End = cut };
            }
            last = Math.Max(last, notes[i].End);
        }
        long end = Math.Min((long)cut + tail, last + Math.Max(tail, InstrumentTiming.TailSeconds * Rate));
        if (end > int.MaxValue / 2) throw new InvalidDataException("Instrument timeline is too long.");
        return this with { Notes = notes, End = (int)end };
    }
}
