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

    // A template can contain one named, routed or already assigned channel
    // with no clips and a clean undo log. That channel belongs to the user.
    internal static UTrack? InitialTrack(UProject project) {
        var manager = DocManager.Inst;
        if (project != manager.Project || project.Saved || !string.IsNullOrEmpty(project.FilePath) ||
            !manager.ChangesSaved || manager.HasOpenUndoGroup || manager.GetUndoState(out _) || manager.GetRedoState(out _) ||
            manager.GetUtvCopyCounts() != (0, 0, 0) ||
            project.tracks.Count != 1 || project.parts.Count != 0) return null;
        var track = project.tracks[0];
        if (track.TrackName != "Track1" || track.TrackNo != 0 || track.Singer != null || track.Sound != null ||
            !track.Automation.IsEmpty || !track.Routing.IsDirect ||
            !string.IsNullOrEmpty(track.singer) || track.Volume != 0 || track.Pan != 0 ||
            track.Mute || track.Solo || track.MixFx != null || track.TrackColor != "Blue" ||
            track.EffectRack?.Count > 0 || track.VstSlots.Any(slot => slot.IsLoaded || !string.IsNullOrEmpty(slot.PluginUid)) ||
            track.TrackExpressions.Count > 0 || !string.IsNullOrEmpty(track.ExpressionGraph)) return null;
        return track;
    }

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

    // Preflight the entire selection before issuing the first command. Reuse
    // the channel for one patch when safe. A different patch, an unselected
    // legacy part or an existing singer must never be retimbred implicitly.
    internal static UVoicePart[] Upgrade(UProject project, IReadOnlyList<UWavePart> selected) {
        var doc = DocManager.Inst;
        if (doc.Project != project || doc.HasOpenUndoGroup || selected.Count == 0 ||
                selected.Any(p => p.instrument == null || !project.parts.Contains(p))) return [];
        var included = selected.ToHashSet();
        var plan = selected.Distinct().Select(wave => {
            var clip = wave.instrument!;
            var sound = UTrackSound.Instrument(clip.PluginUid,
                StudioInstruments.DisplayName(clip.PluginName, null, clip.PluginUid),
                string.IsNullOrEmpty(clip.StateBase64) ? null : clip.StateBase64);
            return (Owner: project.tracks[wave.trackNo], Sound: sound, Wave: wave, Part: ReadLegacy(project, wave));
        }).ToArray();
        using var gesture = new DocumentEditGesture(project, "instrument.upgrade", deferValidate: true);
        foreach (var channel in plan.GroupBy(item => item.Owner)) {
            var owner = channel.Key;
            var patches = channel.GroupBy(item => item.Sound).ToArray();
            bool keepOriginal = project.parts.OfType<UWavePart>().Any(p =>
                p.trackNo == owner.TrackNo && p.instrument != null && !included.Contains(p));
            bool scored = project.parts.Any(p => p.trackNo == owner.TrackNo && p is UVoicePart);
            var reuse = keepOriginal ? null : scored ? owner.Sound : patches[0].Key;
            foreach (var patch in patches) {
                var track = owner;
                if (reuse != patch.Key) {
                    track = owner.CopyChannel(project.tracks.Count, patch.Key.Name!, includeAutomation: true);
                    track.Sound = patch.Key;
                    track.Solo = owner.Solo;
                    track.Muted = owner.Muted;
                    if (!gesture.Execute(new AddTrackCommand(project, track))) return [];
                } else if (track.Sound != patch.Key &&
                        !gesture.Execute(new SetTrackSoundCommand(project, track, patch.Key))) return [];
                foreach (var item in patch) {
                    item.Part.trackNo = track.TrackNo;
                    UniqueName(project, item.Part);
                    if (!gesture.Execute(new RemovePartCommand(project, item.Wave)) ||
                            !gesture.Execute(new AddPartCommand(project, item.Part))) return [];
                }
            }
        }
        return plan.Select(item => item.Part).ToArray();
    }

    internal static void UniqueName(UProject project, UVoicePart part) {
        var names = project.parts.OfType<UVoicePart>().Where(p => p.trackNo == part.trackNo && p.position == part.position)
            .Select(p => p.name).ToHashSet();
        string name = part.name;
        for (int i = 2; names.Contains(part.name); i++) part.name = $"{name} ({i})";
    }

    // Only follow a generated source name. Keep custom and numbered track
    // names unchanged when a different sound is chosen for the same part.
    internal static bool UpdateTitle(UProject project, UTrack track, string? next, DocumentEditGesture edit) {
        var previous = track.Sound?.Role switch {
            TrackSoundRole.Instrument => track.Sound.Name,
            TrackSoundRole.Singer => track.Singer?.LocalizedName,
            TrackSoundRole.Sample => project.parts.OfType<UWavePart>().FirstOrDefault(x =>
                x.trackNo == track.TrackNo && x.instrument == null) is { } wave
                ? Path.GetFileNameWithoutExtension(wave.FilePath) : null,
            _ => null,
        };
        if (string.IsNullOrWhiteSpace(previous) || track.TrackName != previous) return true;
        if (string.IsNullOrWhiteSpace(next)) next = $"Track{track.TrackNo + 1}";
        return next == previous || edit.Execute(new RenameTrackCommand(project, track, next));
    }

    internal static bool Assign(UProject project, UTrack track, UTrackSound sound, DocumentEditGesture edit,
            string? title = null) {
        if (!edit.CanExecute || !Current(project, track)) return false;
        var legacy = project.parts.OfType<UWavePart>()
            .Where(p => p.trackNo == track.TrackNo && p.instrument != null)
            .Select(p => (Wave: p, Score: ReadLegacy(project, p))).ToArray();
        sound = sound.SwitchingFrom(track.Sound);
        if (track.Sound != sound && (!UpdateTitle(project, track, title ?? sound.Name, edit) ||
                !edit.Execute(new SetTrackSoundCommand(project, track, sound)))) return false;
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
            bool initial = false, UVoicePart? score = null, string? sample = null) {
        var doc = DocManager.Inst;
        var project = doc.Project;
        if (doc.HasOpenUndoGroup || destination != null && !TrackSoundEditing.Current(project, destination)) return null;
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
            if (!TrackSoundEditing.Assign(project, track, sound, gesture, Path.GetFileNameWithoutExtension(sample))) return null;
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
        var score = TrackSoundEditing.Upgrade(project, [wave]).SingleOrDefault();
        if (score != null && DocManager.Inst.Project == project) {
            TracksViewModel.SelectTrack(project.tracks[score.trackNo]);
            TracksViewModel.DeselectParts();
            TracksViewModel.SelectPart(score);
        }
        return score;
    }
}
