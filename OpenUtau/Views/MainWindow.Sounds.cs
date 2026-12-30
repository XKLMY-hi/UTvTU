using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Views;

public partial class MainWindow {
    internal static MainWindow? SoundOwner(Control anchor) => TopLevel.GetTopLevel(anchor) switch {
        MainWindow main => main,
        WindowEx { WorkspaceOwner: MainWindow owner } => owner,
        _ => null
    };

    bool SoundTargetIsCurrent(UProject project, UTrack? track) =>
        !shellDisposed && !ToolDialogHost.HasDialogs && renderTool?.IsRendering != true &&
        ReferenceEquals(DocManager.Inst.Project, project) && (track == null || TrackSoundEditing.Current(project, track));

    async Task<TrackSoundSelection?> ChooseSoundAsync(UProject project, UTrack? track,
            TrackSoundRole? role, bool dedicated) {
        if (!SoundTargetIsCurrent(project, track)) return null;
        var picker = new TrackSoundDialog(project, track, viewModel.PluginBrowser, sidebarViewModel, role, dedicated);
        await picker.ShowDialog(this);
        if (!SoundTargetIsCurrent(project, track)) {
            if (picker.Result != null) await picker.Result.DisposeAsync();
            return null;
        }
        if (picker.Manage == TrackSoundRole.Instrument) ShowPluginSettings();
        if (picker.Manage == TrackSoundRole.Singer) ShowResourceCenter(false);
        return picker.Result;
    }

    async void OnAddTrack(object? sender, RoutedEventArgs e) {
        e.Handled = true;
        await ChooseTrackAsync();
    }

    // A single entry for the arrangement, its trailing add row, mixer, and
    // all kinds of track headers, including empty and mixed legacy channels.
    internal async Task ChooseTrackAsync(UTrack? track = null) {
        var project = DocManager.Inst.Project;
        if (!SoundTargetIsCurrent(project, track)) return;
        try {
            TrackSoundRole? page = null;
            if (track != null) {
                page = TrackSourceInfo.Read(project, track).Kind switch {
                    TrackSourceKind.Instrument => TrackSoundRole.Instrument,
                    TrackSourceKind.Voice => TrackSoundRole.Singer,
                    TrackSourceKind.Audio => TrackSoundRole.Sample,
                    _ => null,
                };
            }
            int tick = Math.Max(0, DocManager.Inst.playPosTick);
            await using var choice = await ChooseSoundAsync(project, track, page, dedicated: false);
            if (choice == null || !SoundTargetIsCurrent(project, track)) return;
            if (!await ResolveLyrics(DraftPurpose.Replace) || !await CanOpenClip(null) ||
                    !SoundTargetIsCurrent(project, track)) return;
            if (choice.Sound.Role == TrackSoundRole.Singer) {
                if (track == null) await WriteFromResourceAsync(choice.Singer);
                else TrackVoiceSelection.Select(project, track, choice.Singer);
            } else if (choice.Sound.Role == TrackSoundRole.Instrument && track == null) {
                await WriteInstrumentAsync(project, choice.Sound, null, tick, choice: choice);
            } else {
                var changed = viewModel.SetTrackSource(choice.Sound, track, tick, sample: choice.Sample);
                if (changed?.IsInstrument == true) choice.Attach(project, changed);
            }
        } catch (Exception error) {
            if (!shellDisposed) await MessageBox.ShowError(this, error);
        }
    }

    internal async Task EditTrackPatchAsync(UTrack track, UVoicePart? part = null) {
        var project = DocManager.Inst.Project;
        if (!SoundTargetIsCurrent(project, track) || PlaybackManager.Inst.IsRecording) return;
        FinishPartEdit();
        pianoRoll?.CancelActiveInput();
        if (TrackPatchTarget.Capture(track) is not { } target) return;
        part ??= project.parts.OfType<UVoicePart>().Where(p => p.trackNo == track.TrackNo)
            .OrderBy(p => Math.Abs((long)p.position - DocManager.Inst.playPosTick)).FirstOrDefault();
        if (part != null && (!project.parts.Contains(part) || part.trackNo != track.TrackNo)) return;
        await new InstrumentPatchDialog(target, part).ShowDialog(this);
    }

    async Task<UVoicePart?> WriteInstrumentAsync(UProject project, UTrackSound sound, UTrack? destination,
            int tick, IReadOnlyList<UInstrumentNote>? notes = null, UVoicePart? copy = null,
            TrackSoundSelection? choice = null) {
        if (!SoundTargetIsCurrent(project, destination) || copy != null && !project.parts.Contains(copy)) return null;
        var score = viewModel.StartInstrumentPart(sound, tick, destination, Home is { HasSession: false }, notes, copy);
        if (score == null) return null;
        await ShowInstrumentScoreAsync(project, score, choice);
        return score;
    }

    async Task ShowInstrumentScoreAsync(UProject project, UVoicePart part, TrackSoundSelection? choice = null) {
        if (project != DocManager.Inst.Project || !project.parts.Contains(part) || shellDisposed) return;
        var track = project.tracks[part.trackNo];
        if (choice != null) choice.Attach(project, track);
        else PlaybackManager.Inst.AttachInstrument(project, track);
        HideToolWorkspace();
        HideWelcome();
        await OpenPianoRollPartAsync(part, part.position);
    }

    async Task<UVoicePart?> EditInstrumentAsync(UWavePart? existing, string? uid = null,
            UTrack? destination = null, int? start = null, IReadOnlyList<UInstrumentNote>? notes = null,
            UVoicePart? copy = null) {
        var project = DocManager.Inst.Project;
        if (!SoundTargetIsCurrent(project, destination) ||
                existing != null && (existing.instrument == null || !project.parts.Contains(existing))) return null;
        int origin = Math.Max(0, start ?? DocManager.Inst.playPosTick);
        try {
            if (!await CanOpenClip(existing) || !await ResolveLyrics(DraftPurpose.Replace) ||
                    !SoundTargetIsCurrent(project, destination)) return null;
            FinishPartEdit();
            pianoRoll?.CancelActiveInput();
            if (existing != null) {
                if (viewModel.UpgradeInstrumentClip(existing) is not { } migrated) return null;
                await ShowInstrumentScoreAsync(project, migrated);
                return migrated;
            }
            UTrackSound? sound = null;
            if (uid != null) {
                var entry = viewModel.PluginBrowser.FindInstruments(null).FirstOrDefault(row => row.Uid == uid);
                if (entry != null) sound = UTrackSound.Instrument(entry.Uid, entry.Name);
            } else if (destination?.IsInstrument == true) sound = destination.Sound;
            await using var choice = sound == null
                ? await ChooseSoundAsync(project, destination, TrackSoundRole.Instrument, dedicated: true)
                : null;
            sound ??= choice?.Sound;
            if (sound == null) return null;
            return await WriteInstrumentAsync(project, sound, destination, origin, notes, copy, choice);
        } catch (Exception error) {
            if (!shellDisposed) await MessageBox.ShowError(this, error);
            return null;
        }
    }

    internal async Task AddAudioOnTrackAsync(UTrack track, int? start = null) {
        var project = DocManager.Inst.Project;
        int tick = Math.Max(0, start ?? DocManager.Inst.playPosTick);
        try {
            await using var choice = await ChooseSoundAsync(project, track, TrackSoundRole.Sample, dedicated: true);
            if (choice?.Sample == null || !SoundTargetIsCurrent(project, track)) return;
            // Adding audio is also valid on an instrument or vocal track.
            viewModel.ImportAudioFiles([choice.Sample], tick: tick, destination: track);
        } catch (Exception error) {
            if (!shellDisposed) await MessageBox.ShowError(this, error);
        }
    }
}
