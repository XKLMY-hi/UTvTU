using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.SignalChain;

namespace OpenUtau.Core.Vst;

// Track identity survives reordering. Share a synth when more than one clip uses
// the same sound on a track. A trimmed/faded clip needs its own audio envelope.
internal readonly record struct LiveSound(UTrack? Track, string Uid, string? State, Guid Layer) {
    internal static LiveSound For(UProject project, UWavePart part, bool draft = false) {
        var clip = part.instrument!;
        bool isolated = draft || part.skip != 0 || part.trim != 0 || part.fadein != 0 || part.fadeout != 0;
        var track = part.trackNo == project.tracks.Count && draft ? null : project.tracks[part.trackNo];
        return new(track, clip.PluginUid, clip.StateBase64, isolated ? clip.InstanceId : Guid.Empty);
    }

    // Dedicated key space so an older live wave clip on this same track
    // cannot claim the stream that is being driven by the shared piano roll.
    internal static LiveSound ForTrack(UTrack track, int lane = 0) {
        if (track.Sound is not { Role: TrackSoundRole.Instrument } sound)
            throw new InvalidOperationException("This track has no instrument.");
        return new(track, sound.PluginUid!, sound.StateBase64,
            new Guid(lane, 0, 0, 0, 0, 0, 0, 0x55, 0x54, 0x56, 0x49));
    }

    // Presets can be megabytes. Compare strings on equality, avoid hashing pages
    // of identical base64 when rebuilding a transport on the same project.
    public override int GetHashCode() => HashCode.Combine(Track, Uid, State?.Length, Layer);

    internal VstPluginEntry Resolve(string name) =>
        BuiltinInstruments.Resolve(Uid, name, requireFile: true);
}

// The job is captured while the arrangement is stable. All positions, including
// those sent to the instrument, are absolute stereo frames on the project clock.
internal sealed partial record LiveInstrumentPlan(LiveSound Sound, int TrackNo, string Name, int First, int End,
        int FadeIn, int FadeOut, InstrumentNote[] Notes, InstrumentClock Clock, bool Draft, PlaybackLoop? Loop = null) {
    internal const int Rate = InstrumentRender.Rate;
    internal static int Frame(TimeAxis axis, int tick) => checked((int)(axis.TickPosToMsPos(tick) * Rate / 1000));

    internal static InstrumentNote[] EditedScore(TimeAxis axis, UWavePart part, IEnumerable<UInstrumentNote> edited) {
        var notes = new List<InstrumentNote>();
        AppendNotes(axis, part, edited, Math.Max(0, Frame(axis, part.position)), Frame(axis, part.End), notes);
        return notes.ToArray();
    }

    static void AppendNotes(TimeAxis axis, UWavePart clip, IEnumerable<UInstrumentNote> input,
            int left, int right, List<InstrumentNote> notes) {
        int origin = checked(clip.position - clip.skip);
        foreach (var note in input) {
            if (!note.IsValid()) throw new InvalidDataException("Invalid MIDI note.");
            int tick = checked(origin + note.Tick);
            int start = Math.Max(left, Frame(axis, tick));
            int finish = Math.Min(right, Frame(axis, checked(tick + note.Length)));
            if (finish <= start) continue;
            notes.Add(new InstrumentNote(notes.Count, start, finish, note.Key,
                note.Velocity / 127f, note.Channel - 1));
        }
    }

    internal static LiveInstrumentPlan[] Capture(UProject project, UWavePart[] parts, UWavePart? draft = null,
            InstrumentScoreCache? cache = null) {
        if (!parts.Any(p => p.IsLiveInstrument)) return Array.Empty<LiveInstrumentPlan>();
        var axis = project.timeAxis;
        var clock = InstrumentClock.Capture(axis, 0, Rate, project.resolution);
        var plans = new List<LiveInstrumentPlan>();
        foreach (var group in parts.Where(p => p.IsLiveInstrument).GroupBy(p =>
                (Sound: LiveSound.For(project, p, p == draft), Draft: p == draft))) {
            var clips = group.ToArray();
            var part = clips[0];
            int first = int.MaxValue, end = 0;
            var scores = group.Key.Draft ? null : cache;
            var score = scores?.Find(clips, clock, project.resolution);
            var notes = score == null ? new List<InstrumentNote>(clips.Sum(c => c.instrument!.Notes.Count)) : null;
            foreach (var clip in clips) {
                int left = Math.Max(0, Frame(axis, clip.position));
                int right = Frame(axis, clip.End);
                if (right <= left) continue;
                if (right > int.MaxValue / 2) throw new InvalidDataException("Instrument timeline is too long.");
                first = Math.Min(first, left);
                end = Math.Max(end, right);
                if (notes != null) AppendNotes(axis, clip, clip.instrument!.Notes, left, right, notes);
            }
            if (end <= first) continue;
            if (score == null) {
                score = notes!.ToArray();
                scores?.Store(clips, clock, project.resolution, score);
            }
            int fadeIn = Math.Max(0, Frame(axis, checked(part.position + part.fadein)) - Frame(axis, part.position));
            int fadeOut = Math.Max(0, Frame(axis, part.End) - Frame(axis, checked(part.End - part.fadeout)));
            plans.Add(new(group.Key.Sound, part.trackNo, part.instrument!.PluginName, first, end, fadeIn, fadeOut,
                score, clock, group.Key.Draft));
        }
        return plans.ToArray();
    }
}
