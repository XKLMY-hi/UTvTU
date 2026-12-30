using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.App.Editing;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;

namespace OpenUtau.App.ViewModels;

// Score clips always stay on the channel. Only old projects represented MIDI as
// wave clips. Migrate those on an explicit edit, never just by opening the file.
internal static class TrackSoundEditing {
    internal static bool Current(UProject project, UTrack track) =>
        ReferenceEquals(project, DocManager.Inst.Project) && (uint)track.TrackNo < project.tracks.Count &&
        ReferenceEquals(project.tracks[track.TrackNo], track);

    internal static UVoicePart ReadLegacy(UProject project, UWavePart wave) {
        var clip = wave.instrument ?? throw new InvalidOperationException("Missing instrument data.");
        var part = new UVoicePart {
            name = wave.name, comment = wave.comment, position = wave.position,
            trackNo = wave.trackNo, Duration = wave.Duration
        };
        foreach (var stored in clip.Notes) {
            if (!stored.IsValid()) throw new InvalidDataException("Invalid MIDI note.");
            long start = (long)stored.Tick - wave.skip;
            long end = Math.Min(start + stored.Length, wave.Duration);
            start = Math.Max(start, 0);
            if (end <= start) continue;
            var hit = stored.Copy();
            hit.Tick = (int)start;
            hit.Length = (int)(end - start);
            var note = InstrumentScore.CreateNote(project, hit);
            int fadeIn = (int)Math.Clamp(wave.fadein - start, 0, hit.Length);
            int fadeOut = (int)Math.Clamp(end - (wave.Duration - wave.fadeout), 0, hit.Length);
            if (fadeIn > 0 || fadeOut > 0)
                note.Performance = note.Playing with { FadeInTicks = fadeIn, FadeOutTicks = fadeOut };
            part.notes.Add(note);
        }
        return part;
    }

    internal static void UniqueName(UProject project, UVoicePart part) {
        var names = project.parts.OfType<UVoicePart>().Where(p => p.trackNo == part.trackNo && p.position == part.position)
            .Select(p => p.name).ToHashSet();
        string name = part.name;
        for (int i = 2; names.Contains(part.name); i++) part.name = $"{name} ({i})";
    }

    internal static bool Assign(UProject project, UTrack track, UTrackSound sound, DocumentEditGesture edit) {
        if (!edit.CanExecute || !Current(project, track)) return false;
        var legacy = project.parts.OfType<UWavePart>()
            .Where(p => p.trackNo == track.TrackNo && p.instrument != null)
            .Select(p => (Wave: p, Score: ReadLegacy(project, p))).ToArray();
        if (track.Sound != sound && !edit.Execute(new SetTrackSoundCommand(project, track, sound))) return false;
        foreach (var (wave, score) in legacy) {
            UniqueName(project, score);
            if (!Current(project, track) || !edit.Execute(new RemovePartCommand(project, wave)) ||
                    !edit.Execute(new AddPartCommand(project, score))) return false;
        }
        return Current(project, track);
    }
}

public partial class MainWindowViewModel {
    // Add, reassign or extend a track in one undo group. A sample must be
    // readable before opening that group. The actual media stays in UTV.
    internal UTrack? SetTrackSource(UTrackSound sound, UTrack? destination, int tick,
            bool initial = false, UVoicePart? score = null, string? sample = null, UWavePart? replace = null) {
        var doc = DocManager.Inst;
        var project = doc.Project;
        if (doc.HasOpenUndoGroup || destination != null && !TrackSoundEditing.Current(project, destination) ||
                replace != null && !project.parts.Contains(replace)) return null;
        var audio = sample == null ? null : ReadAudio(project, sample, tick);
        if (destination == null && initial && CanReuseInitialTrack(project)) destination = project.tracks[0];
        var track = destination ?? new UTrack(project) { Sound = sound, TrackNo = project.tracks.Count };
        if (destination == null) {
            if (sound.Name != null) track.TrackName = sound.Name;
            else if (sample != null) track.TrackName = Path.GetFileNameWithoutExtension(sample);
        }
        using (var gesture = new DocumentEditGesture(project, destination == null ? "command.track.add" : "track.sound.change",
                deferValidate: true)) {
            if (!gesture.CanExecute) return null;
            if (destination == null && !gesture.Execute(new AddTrackCommand(project, track))) return null;
            if (replace != null && !gesture.Execute(new RemovePartCommand(project, replace))) return null;
            if (!TrackSoundEditing.Assign(project, track, sound, gesture)) return null;
            if (score != null) {
                score.trackNo = track.TrackNo;
                TrackSoundEditing.UniqueName(project, score);
                if (!gesture.Execute(new AddPartCommand(project, score))) return null;
            }
            if (audio != null) {
                audio.trackNo = track.TrackNo;
                if (!gesture.Execute(new AddPartCommand(project, audio))) return null;
            }
        }
        if (!TrackSoundEditing.Current(project, track)) return null;
        TracksViewModel.SelectTrack(track);
        if (((UPart?)score ?? audio) is { } added) {
            TracksViewModel.DeselectParts();
            TracksViewModel.SelectPart(added);
        }
        return track;
    }

    internal UVoicePart? StartInstrumentPart(UTrackSound sound, int tick, UTrack? destination = null,
            bool initial = false, IReadOnlyList<UInstrumentNote>? notes = null, UVoicePart? copy = null) {
        if (sound.Role != TrackSoundRole.Instrument) throw new ArgumentException(nameof(sound));
        var project = DocManager.Inst.Project;
        tick = Math.Max(0, tick);
        var score = copy == null
            ? InstrumentScore.CreatePart(project, 0, tick, sound.Name!, notes ?? [])
            : (UVoicePart)copy.Clone();
        score.position = tick;
        if (score.notes.Count == 0 && copy == null) {
            project.timeAxis.TickPosToBarBeat(tick, out int bar, out _, out _);
            score.Duration = project.timeAxis.BarBeatToTickPos(bar + 4, 0) - project.timeAxis.BarBeatToTickPos(bar, 0);
        }
        return SetTrackSource(sound, destination, tick, initial, score) == null ? null : score;
    }

    internal UVoicePart? UpgradeInstrumentClip(UWavePart wave) {
        var project = DocManager.Inst.Project;
        if (wave.instrument is not { } clip || !project.parts.Contains(wave)) return null;
        var score = TrackSoundEditing.ReadLegacy(project, wave);
        var owner = project.tracks[wave.trackNo];
        var sound = UTrackSound.Instrument(clip.PluginUid,
            StudioInstruments.DisplayName(clip.PluginName, null, clip.PluginUid),
            string.IsNullOrEmpty(clip.StateBase64) ? null : clip.StateBase64);
        // Opening a single legacy clip must never retimbre its neighbours.
        bool split = project.parts.Any(p => p != wave && p.trackNo == wave.trackNo &&
            (p is UWavePart { instrument: not null } || p is UVoicePart && owner.Sound != sound));
        return SetTrackSource(sound, split ? null : owner, wave.position, score: score, replace: wave) == null
            ? null : score;
    }
}
