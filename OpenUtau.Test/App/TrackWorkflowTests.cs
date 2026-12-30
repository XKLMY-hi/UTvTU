#nullable enable
using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace OpenUtau.Test.App;

public sealed partial class StudioHomeTests {
    [AvaloniaFact]
    public async Task EmptyTrackFromTemplateIsNeverReplacedByVoiceCaptureOrHomeShortcuts() {
        using var vm = new MainWindowViewModel();
        var template = OpenUtau.Core.Format.Ustx.Create();
        template.tracks[0].Sound = PianoSource;
        var path = Path.Combine(folder.FullName, "Keys.utv");
        OpenUtau.Core.Format.UtvProject.SaveTemplate(path, template);
        vm.OpenTemplate(path);
        var project = Doc.Project;
        var assigned = Assert.Single(project.tracks);
        Assert.Empty(project.parts);
        Assert.Equal(PianoSource, assigned.Sound);
        Assert.Null(TrackSoundEditing.InitialTrack(project));
        var plan = new VoiceRecordingPlan(project, null, 0, 0, 0);
        var take = plan.Draft(AudioFile("New take.wav"));
        Assert.Null(take.WaitForSamples(default));
        await take.Peaks;
        plan.Commit(take, "Mic");
        Assert.Equal(2, project.tracks.Count);
        Assert.Same(assigned, project.tracks[0]);
        Assert.Equal(PianoSource, assigned.Sound);
        Assert.Equal(UTrackSound.Sample, project.tracks[1].Sound);
        Assert.Equal(1, take.trackNo);
        Doc.Undo();
        Assert.Same(assigned, Assert.Single(project.tracks));
        Assert.Empty(project.parts);
    }

    [AvaloniaFact]
    public async Task HomeAudioImportBindsBothTracksAndDoesNotReinterpretAnExistingInstrument() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var project = Doc.Project;
        string first = AudioFile("take1.wav");
        vm.ImportAudioFiles([first, AudioFile("take2.wav")], initial: true);
        foreach (var audio in project.parts.Cast<UWavePart>()) await audio.Peaks;
        Assert.Equal(2, project.tracks.Count);
        Assert.All(project.tracks, channel => Assert.Equal(UTrackSound.Sample, channel.Sound));
        Assert.Equal((1, 0, 0), Doc.GetUtvCopyCounts());
        Doc.Undo();
        Assert.Null(Assert.Single(project.tracks).Sound);
        Doc.Redo();
        Assert.All(project.tracks, channel => Assert.Equal(UTrackSound.Sample, channel.Sound));
        var track = vm.SetTrackSource(PianoSource, project.tracks[1], 0)!;
        vm.ImportAudioFiles([first], tick: 960, destination: track);
        foreach (var audio in project.parts.Cast<UWavePart>()) await audio.Peaks;
        Assert.Equal(PianoSource, track.Sound);
    }

    [AvaloniaFact]
    public void InstrumentLibraryPresentsRealNamesAndVendors() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1366, Height = 800 };
        try {
            window.Show();
            Click(window.FindControl<Button>("MidiTab")!);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var row = window.FindControl<Grid>("MidiPanel")!.GetVisualDescendants().OfType<Button>()
                .Single(x => x.DataContext is VstPluginItem e && e.Uid == BuiltinInstruments.Piano);
            var text = row.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).ToArray();
            Assert.Contains(text, t => t.Text == "Studio Piano" && t.Bounds.Width > 50);
            Assert.Contains(text, t => t.Text?.Contains("UTvTU") == true && t.Bounds.Height > 8);
            Assert.DoesNotContain(text, t => t.Text?.Contains("Avalonia.Controls") == true);
            Assert.Equal("Synth", StudioInstruments.DisplayName(" ", @"D:\Plugins\Synth.vst3\", "placeholder"));
            Assert.Equal("Grand", StudioInstruments.DisplayName(" Grand ", null, "uid"));
        } finally { CloseTestShell(window); }
    }

    [AvaloniaFact]
    public void EmptyTrackSourceStaysAssignedAndChangesInPlaceThroughUndoAndReload() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var p = Doc.Project;
        var track = p.tracks[0];
        using var head = new TrackHeaderViewModel(track);
        var sound = UTrackSound.Instrument(BuiltinInstruments.Piano, "Studio Piano");
        Assert.Same(track, vm.SetTrackSource(sound, track, 0));
        Assert.True(head.IsInstrumentTrack);
        Assert.False(head.HasVocalControls);
        Assert.False(TrackSourceInfo.Read(p, track).RedirectPencil);
        Assert.Equal("Studio Piano", head.SourceLabel);
        Assert.Empty(p.parts);
        var part = vm.StartInstrumentPart(sound, 960, track, notes: [
            new UInstrumentNote { Key = 64, Length = 240, Velocity = 45, Channel = 5 }
        ])!;
        Assert.Equal(960, part.position);
        Assert.Same(part, Assert.Single(p.parts));
        Assert.Single(p.tracks);
        Assert.True(TrackVoiceSelection.Select(p, track, null));
        Assert.True(track.UsesSinger && head.HasVocalControls);
        Assert.Same(part, Assert.Single(p.parts));
        Assert.Equal("a", part.notes.Single().lyric);
        Assert.Equal(5, part.notes.Single().Playing.Channel);
        Assert.Equal((3, 0, 0), Doc.GetUtvCopyCounts());
        var path = Path.Combine(folder.FullName, "sound.utv");
        Assert.True(vm.SaveProject(path));
        vm.OpenProject([path]);
        Doc.Undo();
        Assert.Equal(sound, Doc.Project.tracks[0].Sound);
        Assert.Equal(45, ((UVoicePart)Doc.Project.parts.Single()).notes.Single().Playing.Velocity);
        Doc.Undo();
        Assert.Empty(Doc.Project.parts);
        Assert.Equal(sound, Doc.Project.tracks[0].Sound);
        Doc.Undo();
        Assert.Null(Doc.Project.tracks[0].Sound);
    }

    [AvaloniaFact]
    public async Task SampleSwitchKeepsTheOriginalNotesAndAudioAndInvalidFileDoesNotEdit() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var p = Doc.Project;
        var track = p.tracks[0];
        var sound = UTrackSound.Instrument(BuiltinInstruments.Bass, "Bass");
        var part = vm.StartInstrumentPart(sound, 0, track)!;
        Assert.ThrowsAny<Exception>(() => vm.SetTrackSource(UTrackSound.Sample, track, 0,
            sample: Path.Combine(folder.FullName, "missing.wav")));
        Assert.Equal(sound, track.Sound);
        Assert.Equal((1, 0, 0), Doc.GetUtvCopyCounts());
        Assert.Same(track, vm.SetTrackSource(UTrackSound.Sample, track, 240, sample: AudioFile("kick.wav")));
        var sample = Assert.Single(p.parts.OfType<UWavePart>());
        await sample.Peaks;
        Assert.Equal(240, sample.position);
        Assert.Equal(UTrackSound.Sample, track.Sound);
        Assert.True(TrackSourceInfo.Read(p, track).RedirectPencil);
        using var header = new TrackHeaderViewModel(track);
        Assert.Equal(2, header.ClipCount);
        Assert.Equal(sample.DisplayName, header.SourceLabel);
        Assert.Contains(ThemeManager.GetString("track.sound.inactive"),
            TrackHeader.Sources(p, track).Single(item => item.Part == part).Label);
        Assert.Same(track, vm.SetTrackSource(sound, track, 0));
        Assert.Same(part, p.parts.OfType<UVoicePart>().Single());
        Assert.Same(sample, p.parts.OfType<UWavePart>().Single());
        Doc.Undo();
        Doc.Undo();
        Assert.Same(part, Assert.Single(p.parts));
        Assert.Equal(sound, track.Sound);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyMusicMigratesOnlyOnEditAndUndoRestoresOriginalWave(bool live) {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var p = Doc.Project;
        var clip = new UInstrumentClip {
            Live = live, PluginUid = BuiltinInstruments.Pad, PluginName = "Soft Pad",
            Notes = [new() { Tick = 60, Length = 420, Velocity = 76, Key = 60, Channel = 2 },
                new() { Tick = 120, Length = 420, Velocity = 100, Key = 67, Channel = 3 }]
        };
        var wave = new UWavePart { instrument = clip, trackNo = 0, position = 480, skip = 120, fadein = 10 };
        if (!live) wave.FilePath = AudioFile("legacy.wav");
        wave.Load(p);
        if (!live) await wave.Peaks;
        Doc.StartUndoGroup();
        Doc.ExecuteCmd(new AddPartCommand(p, wave));
        Doc.EndUndoGroup();
        var part = vm.UpgradeInstrumentClip(wave)!;
        Assert.True(p.tracks[0].IsInstrument);
        Assert.Same(part, Assert.Single(p.parts));
        Assert.Equal(480, part.position);
        Assert.Equal(2, part.notes.Count);
        Assert.All(part.notes, n => Assert.Equal((0, "a", 10), (n.position, n.lyric, n.Playing.FadeInTicks)));
        Assert.Equal(360, part.notes.Single(n => n.tone == 60).duration);
        Assert.Equal(76, part.notes.Single(n => n.tone == 60).Playing.Velocity);
        Assert.Equal(3, part.notes.Single(n => n.tone == 67).Playing.Channel);
        Assert.Equal((2, 0, 0), Doc.GetUtvCopyCounts());
        Doc.Undo();
        Assert.Same(wave, Assert.Single(p.parts));
        Assert.Same(clip, wave.instrument);
        Assert.Null(p.tracks[0].Sound);
        Doc.Redo();
        var file = Path.Combine(folder.FullName, "upgrade.utv");
        Assert.True(vm.SaveProject(file));
        vm.OpenProject([file]);
        Doc.Undo();
        Assert.Equal(live, Assert.IsType<UWavePart>(Assert.Single(Doc.Project.parts)).IsLiveInstrument);
    }

    [AvaloniaTheory]
    [InlineData(800, 480)]
    [InlineData(1366, 800)]
    public async Task EmbeddedSoundPickerHasThreeChoicesIndependentSearchAndNoSideEffects(int width, int height) {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = width, Height = height };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        using var library = new SidebarViewModel();
        try {
            window.Show();
            var vm = window.ViewModel;
            vm.PluginBrowser.InstrumentSearch = "bass";
            library.Samples.Clear();
            var first = AudioFile("brush.wav");
            library.Samples.Add(new SampleItem(first));
            library.Samples.Add(new SampleItem(AudioFile("kick.wav")));
            library.SampleQuery = "kick";
            var picker = new TrackSoundDialog(Doc.Project, null, vm.PluginBrowser, library);
            var pending = picker.ShowDialog(window);
            Layout();
            Assert.True(picker.Kinds.IsEffectivelyVisible);
            Assert.False(picker.Picker.IsEffectivelyVisible);
            foreach (var button in new[] { picker.KindInstrument, picker.KindSinger, picker.KindSample }) {
                Assert.True(button.IsEffectivelyVisible);
                Assert.True(button.Bounds.Width >= 300 && button.Bounds.Height >= 48, button.Bounds.ToString());
                Assert.Contains(button.GetVisualDescendants().OfType<TextBlock>(), t => !string.IsNullOrWhiteSpace(t.Text));
            }
            Click(picker.KindInstrument);
            Layout();
            Assert.True(picker.SoundList.IsEffectivelyVisible);
            Assert.True(picker.SoundList.Bounds.Height >= 85, picker.SoundList.Bounds.ToString());
            Assert.True(picker.SoundList.ItemCount >= 5);
            picker.Query.Text = "studio piano";
            Layout();
            var piano = Assert.IsType<TrackSoundRow>(picker.SoundList.SelectedItem);
            Assert.Equal(BuiltinInstruments.Piano, piano.Sound.PluginUid);
            Assert.Equal("bass", vm.PluginBrowser.InstrumentSearch);
            Assert.Contains(picker.SoundList.GetVisualDescendants().OfType<TextBlock>(), t =>
                t.Text == "Studio Piano" && t.Bounds.Width > 48 && t.IsEffectivelyVisible);
            Click(picker.TabSinger);
            Layout();
            Assert.True(picker.Voices.IsEffectivelyVisible);
            Assert.False(picker.Browser.IsEffectivelyVisible);
            Click(picker.TabSample);
            picker.Query.Text = "brus";
            Layout();
            Assert.Single(picker.SoundList.Items.Cast<TrackSoundRow>());
            Assert.Equal("kick", library.SampleQuery);
            Assert.True(picker.Confirm.IsEnabled && picker.Confirm.IsEffectivelyVisible);
            Click(picker.Confirm);
            await pending;
            Assert.Equal(first, picker.Result?.Sample);
            Assert.Equal(UTrackSound.Sample, picker.Result?.Sound);
            Assert.Single(Doc.Project.tracks);
            Assert.Empty(Doc.Project.parts);
            Assert.False(Doc.GetUndoState(out _));
        } finally { CloseTestShell(window); }
    }

    [AvaloniaFact]
    public async Task NewInstrumentOpensTheSharedRollAndTheSameHeaderCanBecomeAVocalOrSampleTrack() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1366, Height = 800 };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        async Task WaitFor(Func<bool> state) {
            for (int i = 0; i < 200 && !state(); i++) { await Task.Delay(10); Layout(); }
            Assert.True(state());
            Layout();
        }
        TrackSoundDialog Select() {
            Layout();
            return Assert.Single(window.GetVisualDescendants().OfType<TrackSoundDialog>());
        }
        try {
            window.Show();
            Layout();
            var project = Doc.Project;
            Click(window.FindControl<Button>("AddTrackButton")!);
            var picker = Select();
            Assert.True(picker.Kinds.IsEffectivelyVisible);
            Click(picker.KindInstrument);
            picker.Query.Text = "studio piano";
            Layout();
            Click(picker.Confirm);
            await WaitFor(() => window.ViewModel.ViewSwitcher.ShowPianoRoll);
            var part = Assert.IsType<UVoicePart>(Assert.Single(project.parts));
            var track = project.tracks[part.trackNo];
            Assert.True(track.IsInstrument);
            Assert.Single(window.GetVisualDescendants().OfType<PianoRoll>());
            Assert.Empty(window.GetVisualDescendants().OfType<InstrumentDialog>());
            var header = window.GetVisualDescendants().OfType<TrackHeader>()
                .Single(h => h.DataContext is TrackHeaderViewModel vm && vm.TrackNo == track.TrackNo + 1);
            Assert.True(header.ClipSourceButton.IsVisible);
            Assert.Equal("Studio Piano", header.ClipSourceButton.Content);
            Click(header.ClipSourceButton);
            picker = Select();
            Assert.True(picker.TabSinger.IsVisible);
            Click(picker.TabSinger);
            Layout();
            Click(picker.Voices.FindControl<Button>("WriteMelody")!);
            await WaitFor(() => track.UsesSinger);
            Assert.True(header.SingerButton.IsVisible);
            Click(header.SingerButton);
            picker = Select();
            Click(picker.TabSample);
            Layout();
            Assert.True(picker.Hint.IsEffectivelyVisible);
            Click(picker.EmptySample);
            await WaitFor(() => track.Sound == UTrackSound.Sample);
            Assert.Same(part, Assert.Single(project.parts));
            Assert.True(header.ClipSourceButton.IsVisible);
            Assert.Equal(ThemeManager.GetString("track.sound.sample"), header.ViewModel!.SourceLabel);
            Doc.Undo();
            Assert.True(track.UsesSinger);
            Doc.Undo();
            Assert.Equal(BuiltinInstruments.Piano, track.Sound?.PluginUid);
            Doc.Undo();
            Assert.Single(project.tracks);
            Assert.Empty(project.parts);
        } finally {
            foreach (var dlg in window.GetVisualDescendants().OfType<TrackSoundDialog>().ToArray()) dlg.Close();
            CloseTestShell(window);
            await PlaybackManager.Inst.ReleaseInstrumentsAsync();
        }
    }

    [AvaloniaFact]
    public async Task CopyingToAnInstrumentPreservesPerformanceAndPronunciationWithoutSharingNotes() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false);
        try {
            window.Show();
            var project = Doc.Project;
            var voice = window.ViewModel.StartVocalPart(null, false, 480);
            var word = project.CreateNote(60, 60, 360);
            word.lyric = "好";
            word.Performance = new NotePerformance { Channel = 7, Velocity = 93, FadeInTicks = 5 };
            Doc.StartUndoGroup();
            Doc.ExecuteCmd(new AddNoteCommand(voice, word));
            Doc.EndUndoGroup();
            var operation = window.CopyMelodyAsync(voice);
            Dispatcher.UIThread.RunJobs();
            var picker = Assert.Single(window.GetVisualDescendants().OfType<TrackSoundDialog>());
            Click(picker.Confirm);
            await operation.WaitAsync(TimeSpan.FromSeconds(5));
            var copy = project.parts.OfType<UVoicePart>().Single(p => p != voice);
            Assert.True(project.tracks[copy.trackNo].IsInstrument);
            Assert.Equal(voice.position, copy.position);
            var note = Assert.Single(copy.notes);
            Assert.NotSame(word, note);
            Assert.Equal((word.lyric, word.position, word.duration, word.tone, word.Playing),
                (note.lyric, note.position, note.duration, note.tone, note.Playing));
            Doc.Undo();
            Assert.Same(voice, Assert.Single(project.parts));
        } finally {
            CloseTestShell(window);
            await PlaybackManager.Inst.ReleaseInstrumentsAsync();
        }
    }

    [AvaloniaFact]
    public async Task LegacyBatchReusesEachPatchAndRestoresOriginalAudioInOneUndo() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 800, Height = 520 };
        try {
            window.Show();
            var project = Doc.Project;
            var lead = project.tracks[0];
            lead.Volume = -5;
            lead.Pan = 0.25;
            var audio = AudioFile("old.wav");
            var originals = new[] { BuiltinInstruments.Piano, BuiltinInstruments.Bass, BuiltinInstruments.Piano }
                .Select((uid, i) => new UWavePart {
                    name = "Take " + i, trackNo = 0, position = i * 960, FilePath = audio,
                    instrument = new UInstrumentClip {
                        PluginUid = uid, PluginName = uid, Notes = [new() { Key = 60 + i, Length = 240 }]
                    }
                }).ToArray();
            foreach (var part in originals) {
                part.Load(project);
                await part.Peaks;
            }
            Doc.StartUndoGroup();
            foreach (var part in originals) Doc.ExecuteCmd(new AddPartCommand(project, part));
            Doc.EndUndoGroup();
            var dialog = new InstrumentRefreshDialog(project, originals);
            var shown = dialog.ShowDialog(window);
            Dispatcher.UIThread.RunJobs();
            Click(dialog.FindControl<Button>("UpdateButton")!);
            Dispatcher.UIThread.RunJobs();
            Assert.True(dialog.IsClosed, dialog.FindControl<TextBlock>("Status")!.Text);
            await shown;
            Assert.Equal([BuiltinInstruments.Piano, BuiltinInstruments.Bass],
                project.tracks.Select(t => t.Sound!.PluginUid!).ToArray());
            Assert.All(project.tracks, t => Assert.Equal((-5d, 0.25d), (t.Volume, t.Pan)));
            Assert.Equal([0, 1, 0], project.parts.OrderBy(part => part.position).Select(part => part.trackNo).ToArray());
            Assert.Equal([60, 61, 62], project.parts.OfType<UVoicePart>().OrderBy(p => p.position)
                .Select(p => Assert.Single(p.notes).tone).ToArray());
            Assert.True(File.Exists(audio));
            Assert.Empty(project.parts.OfType<UWavePart>());
            Doc.Undo();
            Assert.Null(Assert.Single(project.tracks).Sound);
            Assert.All(originals, part => Assert.Contains(part, project.parts));
            Doc.Redo();
            Assert.Equal(3, project.parts.OfType<UVoicePart>().Count());
            Assert.Equal((2, 0, 0), Doc.GetUtvCopyCounts());
        } finally {
            CloseTestShell(window);
        }
    }

    [AvaloniaFact]
    public void SwitchingAwayAndBackRecallsOnlyTheSamePluginAndRespectsCustomTrackNames() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var p = Doc.Project;
        var patch = UTrackSound.Instrument("test:lead", "First lead", "AQID");
        var track = vm.SetTrackSource(patch, null, 0)!;
        Assert.Equal("First lead", track.TrackName);
        var other = UTrackSound.Instrument("test:bass", "Second sound");
        Assert.Same(track, vm.SetTrackSource(other, track, 0));
        Assert.Equal("Second sound", track.TrackName);
        Doc.Undo();
        Assert.Equal("First lead", track.TrackName);
        Assert.Equal(patch, track.Sound);
        Doc.StartUndoGroup();
        Doc.ExecuteCmd(new RenameTrackCommand(p, track, "副歌"));
        Doc.EndUndoGroup();
        Assert.True(TrackVoiceSelection.Select(p, track, null));
        Assert.True(track.UsesSinger);
        Assert.Equal("AQID", track.Sound!.LastPatch!.StateBase64);
        Assert.Same(track, vm.SetTrackSource(UTrackSound.Sample, track, 0));
        Assert.False(track.IsInstrument);
        Assert.Equal("副歌", track.TrackName);
        var path = Path.Combine(folder.FullName, "remember.utv");
        Assert.True(vm.SaveProject(path));
        vm.OpenProject([path]);
        track = Doc.Project.tracks[1];
        Assert.Null(track.Sound!.PluginUid);
        Assert.Equal("test:lead", track.Sound.LastPatch!.PluginUid);
        Assert.Null(other.SwitchingFrom(track.Sound).StateBase64);
        Assert.Same(track, vm.SetTrackSource(patch with { StateBase64 = null }, track, 0));
        Assert.Equal(patch, track.Sound);
        Assert.Equal("副歌", track.TrackName);
        Assert.True(vm.SaveProject(path));
        vm.OpenProject([path]);
        track = Doc.Project.tracks[1];
        Doc.Undo();
        Assert.Equal(TrackSoundRole.Sample, track.Sound!.Role);
        Doc.Undo();
        Assert.True(track.UsesSinger);
        Doc.Undo();
        Assert.Equal(patch, track.Sound);
        Assert.Equal("副歌", track.TrackName);
        Doc.Undo();
        Assert.Equal("First lead", track.TrackName);
        Assert.Throws<InvalidDataException>(() => new UTrack { Sound = UTrackSound.Sample with {
            LastPatch = new UTrackPatch { PluginUid = "test", StateBase64 = "???" }
        } });
        Assert.Throws<InvalidDataException>(() => new UTrack { Sound = patch with {
            LastPatch = new UTrackPatch { PluginUid = "test", StateBase64 = "AQID" }
        } });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreviewButtonShowsStopDuringPlaybackAndTransfersTheSelectedWarmSound(bool vst) {
        using var synth = vst ? new OpenUtau.Test.Core.Vst.LocalSynth() : null;
        string query = vst ? "Named VST3 Preview" : "Studio Piano";
        if (synth != null) synth.Entry.Name = query;
        var manager = PlaybackManager.Inst;
        var previous = manager.AudioOutput;
        var device = new OpenUtau.Test.Core.Vst.LiveInstrumentPlaybackTests.Device();
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1100, Height = 690 };
        using var library = new SidebarViewModel();
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        try {
            manager.AudioOutput = device;
            window.Show();
            Layout();
            var vm = window.ViewModel;
            var project = Doc.Project;
            var picker = new TrackSoundDialog(project, null, vm.PluginBrowser, library);
            var pending = picker.ShowDialog(window);
            Layout();
            Click(picker.KindInstrument);
            picker.Query.Text = query;
            Layout();
            var row = Assert.IsType<TrackSoundRow>(picker.SoundList.SelectedItem);
            Assert.Equal(query, row.Name);
            var preview = Assert.Single(picker.SoundList.GetVisualDescendants().OfType<Button>()
                .Where(b => b.DataContext == row && b.IsEffectivelyVisible));
            Click(preview);
            Layout();
            Assert.True(row.IsPreviewing);
            Assert.Empty(project.parts);
            var buffer = new float[1024];
            bool heard = false;
            for (int i = 0; i < 900; ++i) {
                await Task.Delay(12);
                if (device.Output == null) continue;
                if (device.Output.Read(buffer, 0, buffer.Length) != 0 && buffer.Any(x => Math.Abs(x) > .0001f)) {
                    heard = true;
                    break;
                }
            }
            Assert.True(heard);
            Assert.True(row.IsPreviewing);
            Assert.False(Doc.GetUndoState(out _));
            Click(picker.Confirm);
            await pending;
            Assert.False(row.IsPreviewing);
            await using var selected = Assert.IsType<TrackSoundSelection>(picker.Result);
            var session = Assert.IsType<InstrumentAudition>(selected.Session);
            var score = vm.StartInstrumentPart(selected.Sound, 0, project.tracks[0])!;
            var track = project.tracks[score.trackNo];
            selected.Attach(project, track);
            Assert.Null(selected.Session);
            Assert.Equal(session.ProcessId, manager.LiveInstruments.Status(LiveSound.ForTrack(track)).Pid);
            Assert.True(session.IsAlive);
            Assert.Same(score, Assert.Single(project.parts));
            Assert.Empty(project.parts.OfType<UWavePart>());
        } finally {
            foreach (var active in window.GetVisualDescendants().OfType<TrackSoundDialog>().ToArray()) active.Close();
            manager.StopPlayback();
            CloseTestShell(window);
            await manager.ReleaseInstrumentsAsync();
            manager.AudioOutput = previous;
        }
    }
}
