using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using OpenUtau.Core.Util;
using OpenUtau.Test.TestSupport;
using UTvTU.Next;
using Xunit;

namespace OpenUtau.Test.App;

[Collection("WorkspaceSession")]
public sealed partial class StudioHomeTests : IDisposable {
    readonly DocManagerTestSetup.ScopedDispatcher dispatcher =
        DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
    readonly UProject previous = DocManager.Inst.Project;
    readonly bool recovery = DocManager.Inst.EnableUtvRecovery;
    readonly bool recovered = DocManager.Inst.Recovered;
    readonly string oldData = PathManager.Inst.DataPath;
    readonly Preferences.SerializablePreferences oldSettings = Preferences.Default;
    readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("utv-home-");
    static readonly PropertyInfo DataPath = typeof(PathManager).GetProperty(nameof(PathManager.DataPath))!;
    static DocManager Doc => DocManager.Inst;

    readonly ITestOutputHelper log;

    public StudioHomeTests(ITestOutputHelper log) {
        this.log = log;
        Doc.EnableUtvRecovery = false;
        DataPath.SetValue(PathManager.Inst, folder.FullName);
        Preferences.Default = new Preferences.SerializablePreferences { ReduceMotion = true };
    }

    public void Dispose() {
        if (Doc.ActiveUndoGroup != null) Doc.EndUndoGroup();
        Doc.EnableUtvRecovery = false;
        Doc.ExecuteCmd(new LoadProjectNotification(previous));
        Doc.Recovered = recovered;
        Doc.EnableUtvRecovery = recovery;
        DataPath.SetValue(PathManager.Inst, oldData);
        Preferences.Default = oldSettings;
        dispatcher.Dispose();
        folder.Delete(true);
    }

    static void AssertShellDetached(MainWindow window) {
        Assert.False(window.IsVisible);
        var subscribers = (System.Collections.Generic.IEnumerable<ICmdSubscriber>)typeof(DocManager)
            .GetField("subscribers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Doc)!;
        Assert.DoesNotContain(window, subscribers);
        Assert.DoesNotContain(window.ViewModel.TracksViewModel, subscribers);
    }

    // A dirty document makes Close() show the save prompt. Leaving that open leaks
    // the shell into other document tests after the Avalonia dispatcher has stopped.
    static void CloseTestShell(MainWindow window) {
        Doc.ExecuteCmd(new LoadProjectNotification(new UProject { Saved = true }));
        window.Close();
        AssertShellDetached(window);
    }

    static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [AvaloniaFact]
    public async Task DockShortcutsCreateActualToolsAndKeepDraftInputLocal() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1300, Height = 800 };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        void Fire(Control source, Key key, KeyModifiers modifiers = KeyModifiers.Control) {
            source.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers });
            Layout();
        }
        try {
            window.Show();
            var vm = window.ViewModel;
            var views = vm.ViewSwitcher;
            Layout();
            Fire(window, Key.D2);
            Assert.True(views.ShowWorkspace);
            Fire(window, Key.D3);
            Assert.True(views.ShowMixer);
            Assert.NotNull(window.FindControl<ContentControl>("MixerContainer")!.Content);
            Fire(window, Key.D1);
            Assert.True(views.ShowWorkspace);
            vm.ImportAudioFiles([AudioFile("keys.wav")], destination: Doc.Project.tracks[0], tick: 0);
            var audio = Assert.IsType<UWavePart>(Assert.Single(Doc.Project.parts));
            await audio.Peaks;
            vm.TracksViewModel.DeselectParts();
            vm.TracksViewModel.SelectPart(audio);
            window.Focus();
            Fire(window, Key.Enter, KeyModifiers.None);
            var editor = Assert.Single(window.GetVisualDescendants().OfType<AudioClipDialog>());
            Assert.True(views.ShowClip && editor.IsEffectivelyVisible);
            editor.Gain.Value = -5m;
            editor.Focus();
            Fire(editor, Key.Z);
            Fire(editor, Key.Delete, KeyModifiers.None);
            Assert.Same(audio, Assert.Single(Doc.Project.parts));
            Fire(editor, Key.D3);
            Assert.True(views.ShowMixer);
            Fire(window, Key.D2);
            Assert.True(editor.IsEffectivelyVisible && views.ShowClip);
            Assert.Equal(-5m, editor.Gain.Value);
            Fire(editor, Key.D1);
            Assert.True(views.ShowWorkspace);
            Assert.False(editor.IsClosed);
            Assert.Empty(window.GetVisualDescendants().OfType<InstrumentDialog>());
            editor.Close();
        } finally { CloseTestShell(window); }
    }

    [AvaloniaTheory]
    [InlineData(800, 480)]
    [InlineData(1366, 768)]
    [InlineData(1440, 900)]
    public async Task DockAudioOverviewSelectsAcrossTempoChangesAndHonorsUndo(int width, int height) {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = width, Height = height };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        try {
            window.Show();
            var project = Doc.Project;
            var vm = window.ViewModel;
            Doc.StartUndoGroup("Tempo");
            Doc.ExecuteCmd(new AddTempoChangeCommand(project, 480, 60));
            Doc.EndUndoGroup();
            vm.ImportAudioFiles([AudioFile("guitar.wav")], destination: project.tracks[0], tick: 0);
            var clip = Assert.IsType<UWavePart>(Assert.Single(project.parts));
            await clip.Peaks;
            vm.TracksViewModel.DeselectParts();
            vm.TracksViewModel.SelectPart(clip);
            Click(window.FindControl<Button>("ViewTabPianoRoll")!);
            Layout();
            var editor = Assert.Single(window.GetVisualDescendants().OfType<AudioClipDialog>());
            await editor.EnvelopeReady.WaitAsync(TimeSpan.FromSeconds(5));
            Layout();
            var wave = editor.Waveform!;
            Assert.True(wave.HasEnvelope);
            Assert.Equal(1, wave.Seconds, 6);
            Assert.True(wave.Bounds.Width >= 250 && wave.Bounds.Height > 80);
            var pane = window.FindControl<Border>("ClipPane")!;
            var corner = editor.Apply.TranslatePoint(new Point(editor.Apply.Bounds.Width, editor.Apply.Bounds.Height), pane)!.Value;
            log.WriteLine($"{width}x{height}: pane={pane.Bounds}, waveform={wave.Bounds}, apply bottom right={corner}");
            Assert.InRange(corner.Y, 0, pane.Bounds.Height + 1);
            Assert.InRange(corner.X, 0, pane.Bounds.Width + 1);
            var revision = Doc.Revision;
            Point At(double x) => wave.TranslatePoint(new Point(x * wave.Bounds.Width, wave.Bounds.Height / 2), window)!.Value;
            window.MouseMove(At(.9));
            window.MouseDown(At(.9), MouseButton.Left);
            window.MouseMove(At(.1));
            window.MouseUp(At(.1), MouseButton.Left);
            Layout();
            Assert.InRange(Doc.rangeStartTick, 93, 99);
            Assert.InRange(Doc.rangeEndTick, 669, 675);
            Assert.True(editor.Fit.IsEnabled);
            Assert.Equal(.1, wave.Range.Start, 2);
            Assert.Equal(.9, wave.Range.End, 2);
            Doc.ExecuteCmd(new SetPlayPosTickNotification(600));
            Assert.Equal(.75, wave.Playhead, 4);
            Doc.ExecuteCmd(new SetRangeSelectionNotification(0, 480));
            Assert.True(editor.Fit.IsEnabled);
            Click(editor.Fit);
            Assert.Equal(50m, editor.Duration.Value);
            Assert.Equal(.5, wave.Seconds, 6);
            Assert.Equal(-1, wave.Playhead);
            Doc.ExecuteCmd(new SetRangeSelectionNotification(0, 120));
            Assert.False(editor.Fit.IsEnabled);
            Assert.Equal(revision, Doc.Revision);
            Doc.StartUndoGroup("Remove");
            Doc.ExecuteCmd(new RemovePartCommand(project, clip));
            Doc.EndUndoGroup();
            Click(editor.Apply);
            await editor.Pending;
            Assert.False(editor.IsClosed || editor.StillValid);
            Assert.Null(editor.Result);
            Doc.Undo();
            Assert.True(editor.StillValid);
            Assert.Equal(50m, editor.Duration.Value);
            Assert.False(vm.LibraryPanel.IsCollapsed);
            if (width == 800) Assert.False(vm.ViewSwitcher.ShowLibrary);
            editor.Close();
            Layout();
            Assert.True(vm.ViewSwitcher.ShowLibrary);
            Assert.False(vm.LibraryPanel.IsCollapsed);
        } finally { CloseTestShell(window); }
    }

    [AvaloniaFact]
    public async Task DraftChoicesSaveExactlyTheChosenAudioAndRejectChangedTargets() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1366, Height = 768 };
        var host = window.FindControl<WorkspaceDialogHost>("ToolDialogHost")!;
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        ClipDecisionDialog Prompt() {
            Layout();
            return Assert.Single(host.GetVisualDescendants().OfType<ClipDecisionDialog>());
        }
        try {
            window.Show();
            var vm = window.ViewModel;
            string path = Path.Combine(folder.FullName, "take.utv");
            vm.ImportAudioFiles([AudioFile("take.wav")], destination: Doc.Project.tracks[0], tick: 0);
            var original = Assert.IsType<UWavePart>(Assert.Single(Doc.Project.parts));
            await original.Peaks;
            Assert.True(vm.SaveProject(path));
            vm.TracksViewModel.DeselectParts();
            vm.TracksViewModel.SelectPart(original);
            Click(window.FindControl<Button>("ViewTabPianoRoll")!);
            Layout();
            var editor = Assert.Single(window.GetVisualDescendants().OfType<AudioClipDialog>());
            editor.Gain.Value = -7;
            var save = window.Save();
            Click(Prompt().Proceed);
            await save.WaitAsync(TimeSpan.FromSeconds(8));
            Layout();
            Assert.False(editor.IsClosed);
            Assert.True(editor.HasPendingEdits);
            async Task<UWavePart> StoredAsync() {
                var wave = Assert.IsType<UWavePart>(Assert.Single(OpenUtau.Core.Format.UtvProject.OpenCopy(path).parts));
                // OpenCopy starts a background decoder on the extracted asset.
                // The next save or fixture teardown may replace or remove it.
                await wave.Peaks.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.False(wave.Missing);
                return wave;
            }
            Assert.Null((await StoredAsync()).audio);
            var render = window.ResolveDraft(DraftPurpose.Render);
            Click(Prompt().Back);
            Assert.False(await render.WaitAsync(TimeSpan.FromSeconds(5)));
            Layout();
            Assert.False(editor.IsClosed);
            Assert.True(editor.IsEffectivelyVisible);
            editor.Pitch.Value = 2;
            save = window.Save();
            var stale = Prompt();
            Doc.StartUndoGroup("move");
            Doc.ExecuteCmd(new MovePartCommand(Doc.Project, original, 960, 0));
            Doc.EndUndoGroup();
            Click(stale.Apply);
            await save.WaitAsync(TimeSpan.FromSeconds(5));
            Layout();
            Assert.False(editor.IsClosed);
            Assert.Null((await StoredAsync()).audio);
            Assert.False(Doc.ChangesSaved);
            Doc.Undo();
            save = window.Save();
            Click(Prompt().Apply);
            await save.WaitAsync(TimeSpan.FromSeconds(15));
            Layout();
            Assert.True(editor.IsClosed && Doc.ChangesSaved);
            var stored = await StoredAsync();
            Assert.Equal(-7, stored.audio!.GainDb);
            Assert.Equal(2, stored.audio.Warp!.Semitones);
            var edited = Assert.IsType<UWavePart>(Assert.Single(Doc.Project.parts));
            Assert.NotSame(original, edited);
            await edited.Peaks.WaitAsync(TimeSpan.FromSeconds(15));
            Doc.Undo();
            Assert.Same(original, Assert.Single(Doc.Project.parts));
            Assert.Null(original.audio);
            Assert.True(vm.SaveProject(path));
            vm.TracksViewModel.DeselectParts();
            vm.TracksViewModel.SelectPart(original);
            Click(window.FindControl<Button>("ViewTabPianoRoll")!);
            Layout();
            editor = Assert.Single(window.GetVisualDescendants().OfType<AudioClipDialog>());
            editor.Gain.Value = 4;
            window.Close();
            Click(Prompt().Proceed);
            for (int i = 0; i < 100 && window.IsVisible; i++) { await Task.Delay(5); Layout(); }
            AssertShellDetached(window);
            Assert.Null((await StoredAsync()).audio);
        } finally {
            if (window.IsVisible) {
                host.Shutdown();
                CloseTestShell(window);
            }
        }
    }

    [AvaloniaFact]
    public async Task DockAudioDraftSurvivesMixerEditAndAppliesAsOneUndoableChange() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1366, Height = 768 };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        try {
            window.Show();
            var project = Doc.Project;
            var vm = window.ViewModel;
            var track = project.tracks[0];
            vm.ImportAudioFiles([AudioFile("drums.wav")], destination: track, tick: 240);
            var wave = Assert.IsType<UWavePart>(Assert.Single(project.parts));
            await wave.Peaks;
            vm.TracksViewModel.DeselectParts();
            vm.TracksViewModel.SelectPart(wave);
            Layout();
            Assert.Same(wave, vm.PianoRollNavigation.TargetAudio);
            Assert.Null(vm.PianoRollNavigation.TargetInstrument);
            Click(window.FindControl<Button>("ViewTabPianoRoll")!);
            Layout();
            var dialog = Assert.Single(window.GetVisualDescendants().OfType<AudioClipDialog>());
            Assert.True(dialog.Docked && dialog.IsEffectivelyVisible);
            Assert.Same(wave, dialog.SourceClip);
            Assert.True(vm.ViewSwitcher.ShowTimeline && vm.ViewSwitcher.ShowClip);
            Assert.True(window.FindControl<Grid>("ArrangementArea")!.IsEffectivelyVisible);
            Assert.False(window.FindControl<Button>("DetachViewButton")!.IsEffectivelyVisible);
            var original = wave.audio;
            dialog.Gain.Value = -3;
            dialog.Reverse.IsChecked = true;
            Assert.True(dialog.HasPendingEdits);
            window.OnMenuMixer(window, new RoutedEventArgs());
            Layout();
            Assert.True(vm.ViewSwitcher.ShowMixer && !dialog.IsEffectivelyVisible);
            using (var edit = new OpenUtau.App.Editing.TrackMixEditSession(track)) Assert.True(edit.SetVolume(-4));
            window.OnMenuMixer(window, new RoutedEventArgs());
            Layout();
            Assert.True(vm.ViewSwitcher.ShowClip && dialog.IsEffectivelyVisible);
            Assert.Equal(-3m, dialog.Gain.Value);
            Assert.Equal(original, wave.audio);
            Assert.True(dialog.StillValid);
            Click(window.FindControl<Button>("ViewTabWorkspace")!);
            Layout();
            Assert.False(dialog.IsEffectivelyVisible);
            Assert.False(window.FindControl<WorkspaceDialogHost>("ToolDialogHost")!.HasDialogs);
            Assert.True(vm.ViewSwitcher.ShowWorkspace && !dialog.IsClosed);
            Click(window.FindControl<Button>("ClipTab")!);
            Layout();
            Assert.True(dialog.IsEffectivelyVisible);
            Click(dialog.Apply);
            await dialog.Pending;
            for (int i = 0; i < 60 && original == wave.audio; ++i) await Task.Delay(8);
            Layout();
            Assert.True(dialog.IsClosed);
            Assert.False(window.FindControl<Button>("ClipTab")!.IsVisible);
            Assert.Equal(-3, wave.audio!.GainDb);
            Assert.True(wave.audio.Reverse);
            Assert.Equal(-4, track.Volume);
            Doc.Undo();
            Assert.Equal(original, wave.audio);
            Assert.Equal(-4, track.Volume);
            Doc.Undo();
            Assert.Equal(0, track.Volume);
        } finally {
            window.FindControl<WorkspaceDialogHost>("ToolDialogHost")!.Shutdown();
            CloseTestShell(window);
        }
    }

    [AvaloniaTheory]
    [InlineData(800, 480)]
    [InlineData(1366, 768)]
    [InlineData(1440, 900)]
    public async Task DockInstrumentKeepsKeyboardAndActionsInView(int width, int height) {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = width, Height = height };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        try {
            window.Show();
            var create = new InstrumentDialog(Doc.Project, null, startTick: 0, destinationTrack: Doc.Project.tracks[0]).ShowDialog(window);
            Layout();
            var editor = Assert.Single(window.GetVisualDescendants().OfType<InstrumentDialog>());
            var pane = window.FindControl<Border>("ClipPane")!;
            var piano = editor.FindControl<InstrumentPianoRoll>("Piano")!;
            Button Action(string name) => editor.FindControl<Button>(name)!;
            void Check(params string[] names) {
                foreach (string name in names) {
                    var button = Action(name);
                    Assert.True(button.IsEffectivelyVisible, name);
                    var pos = button.TranslatePoint(default, pane)!.Value;
                    Assert.InRange(pos.X + button.Bounds.Width, button.Bounds.Width, pane.Bounds.Width + 1);
                    Assert.InRange(pos.Y + button.Bounds.Height, button.Bounds.Height, pane.Bounds.Height + 1);
                }
            }
            double start = piano.Bounds.Height;
            log.WriteLine($"{width}x{height}: pane={pane.Bounds}, piano={piano.Bounds}, editor={editor.Bounds}");
            Assert.True(start >= 120);
            Check("ScanInstruments", "PreviewStop", "RecordView", "Fit", "FileToggle", "UndoEdit", "RedoEdit",
                "CancelButton", "ApplyLive", "MixPreview", "Freeze");
            var files = editor.FindControl<Grid>("FileBar")!;
            Assert.False(files.IsVisible);
            Click(Action("FileToggle"));
            Layout();
            Assert.True(files.IsEffectivelyVisible);
            Assert.True(piano.Bounds.Height >= 90);
            Check("Import", "Export", "ApplyLive");
            Click(Action("FileToggle"));
            Layout();
            Assert.Equal(start, piano.Bounds.Height);
            if (height > 700) {
                var button = window.FindControl<Button>("StudioFocusButton")!;
                Click(button);
                Layout();
                Assert.True(piano.Bounds.Height > start + 100);
                Check("ApplyLive");
                Click(button);
                Layout();
                Assert.Equal(start, piano.Bounds.Height);
            }
            Click(Action("CancelButton"));
            await create.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(Doc.Project.parts);
        } finally { CloseTestShell(window); }
    }

    [AvaloniaFact]
    public async Task DockInstrumentDraftSurvivesViewChangesAndProtectsUnsavedNotes() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1440, Height = 900 };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        try {
            window.Show();
            var project = Doc.Project;
            var vm = window.ViewModel;
            var track = project.tracks[0];
            var create = new InstrumentDialog(project, null, startTick: 480, destinationTrack: track).ShowDialog(window);
            Layout();
            var editor = Assert.Single(window.GetVisualDescendants().OfType<InstrumentDialog>());
            Assert.True(editor.IsEffectivelyVisible && vm.ViewSwitcher.ShowClip);
            Assert.True(vm.ViewSwitcher.ShowTimeline);
            Assert.True(window.FindControl<ContentControl>("ClipEditorHost")!.IsEffectivelyVisible);
            Assert.True(editor.FindControl<InstrumentPianoRoll>("Piano")!.Bounds.Height >= 96);
            var revision = Doc.Revision;
            Click(editor.FindControl<Button>("ListView")!);
            Click(editor.FindControl<Button>("Add")!);
            Layout();
            Assert.True(editor.HasPendingEdits);
            Assert.Single(editor.NewClip().Notes);
            window.OnMenuMixer(window, new RoutedEventArgs());
            Layout();
            Assert.True(vm.ViewSwitcher.ShowMixer);
            window.OnMenuMixer(window, new RoutedEventArgs());
            Layout();
            Assert.True(vm.ViewSwitcher.ShowClip);
            Assert.Same(editor, Assert.Single(window.GetVisualDescendants().OfType<InstrumentDialog>()));
            Assert.Single(editor.NewClip().Notes);
            Assert.Equal(revision, Doc.Revision);
            window.Close();
            Layout();
            Assert.True(window.IsVisible);
            var host = window.FindControl<WorkspaceDialogHost>("ToolDialogHost")!;
            var quit = Assert.Single(host.GetVisualDescendants().OfType<ClipDecisionDialog>());
            Click(quit.Back);
            // Returning focus and completing the cancelled close run on the
            // UI dispatcher after the dialog leaves its host.
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            for (int i = 0; i < 100 && host.IsBlocking; i++) { await Task.Delay(5); Layout(); }
            Assert.False(host.IsBlocking);
            Assert.True(window.IsVisible);
            var openOther = window.AddInstrumentOnTrackAsync(track, 1920);
            Layout();
            var replace = Assert.Single(host.GetVisualDescendants().OfType<ClipDecisionDialog>());
            Click(replace.Back);
            await openOther.WaitAsync(TimeSpan.FromSeconds(5));
            Layout();
            Assert.Single(editor.NewClip().Notes);
            var path = Path.Combine(folder.FullName, "live.utv");
            Assert.True(vm.SaveProject(path));
            var save = window.Save();
            Layout();
            var prompt = Assert.Single(host.GetVisualDescendants().OfType<ClipDecisionDialog>());
            Assert.True(prompt.Apply.IsEnabled);
            Click(prompt.Apply);
            await save.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(Doc.ChangesSaved);
            var saved = OpenUtau.Core.Format.UtvProject.OpenCopy(path);
            var live = Assert.IsType<UWavePart>(Assert.Single(saved.parts));
            Assert.Single(live.instrument!.Notes);
            await create.WaitAsync(TimeSpan.FromSeconds(10));
            Layout();
            var clip = Assert.IsType<UWavePart>(Assert.Single(project.parts));
            Assert.Equal(480, clip.position);
            Assert.Equal(BuiltinInstruments.Piano, clip.instrument!.PluginUid);
            Assert.Single(clip.instrument.Notes);
            Assert.False(vm.ViewSwitcher.ShowClip);
            vm.TracksViewModel.DeselectParts();
            vm.TracksViewModel.SelectPart(clip);
            var oldSession = new InstrumentDialog(project, clip).ShowDialog(window);
            Layout();
            var reopened = Assert.Single(window.GetVisualDescendants().OfType<InstrumentDialog>());
            Assert.Same(clip, reopened.SourceClip);
            Assert.False(reopened.HasPendingEdits);
            Click(window.FindControl<Button>("ViewTabPianoRoll")!);
            Layout();
            Assert.Same(reopened, Assert.Single(window.GetVisualDescendants().OfType<InstrumentDialog>()));
            Doc.StartUndoGroup("Move MIDI");
            Doc.ExecuteCmd(new MovePartCommand(project, clip, 1920, 0));
            Doc.EndUndoGroup();
            Click(reopened.FindControl<Button>("ApplyLive")!);
            Layout();
            Assert.False(reopened.IsClosed);
            Assert.Same(clip, Assert.Single(project.parts));
            Assert.Equal(1920, clip.position);
            Assert.Equal(ThemeManager.GetString("instrument.changed"), reopened.FindControl<TextBlock>("Status")!.Text);
            Doc.Undo();
            Click(reopened.FindControl<Button>("CancelButton")!);
            await oldSession.WaitAsync(TimeSpan.FromSeconds(5));
            Layout();
            Doc.Undo();
            Assert.Empty(project.parts);
        } finally {
            CloseTestShell(window);
            await PlaybackManager.Inst.ReleaseInstrumentsAsync();
        }
    }

    [AvaloniaFact]
    public void EightyTracksDensityRetainsSelectionAndRespectsNarrowHeaderWidth() {
        Preferences.Default.PanelLayout.TrackHeaderWidth = 200;
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1280, Height = 800 };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        var tracks = window.ViewModel.TracksViewModel;
        try {
            window.Show();
            Layout();
            var project = new UProject { Saved = true };
            while (project.tracks.Count < 80)
                project.tracks.Add(new UTrack("Vocals") { TrackNo = project.tracks.Count });
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Doc.ExecuteCmd(new LoadProjectNotification(project));
            Layout();
            log.WriteLine($"Load and arrange 80 tracks: {watch.Elapsed.TotalMilliseconds:F1} ms");
            var selected = project.tracks[52];
            tracks.SelectTrack(selected);
            var chooser = window.FindControl<Button>("TrackDensity")!;
            var panel = window.FindControl<Border>("TracksPanelHost")!;
            Assert.Equal(200, panel.Bounds.Width);
            Assert.True(chooser.IsEffectivelyVisible);
            var menu = Assert.IsType<MenuFlyout>(chooser.Flyout);
            Assert.Equal(3, menu.Items.Count);
            TrackHeader[] Headers() => panel.GetVisualDescendants().OfType<TrackHeader>().ToArray();
            Assert.Equal(84, tracks.TrackHeight);
            Assert.Equal(80, tracks.Tracks.Count);
            Assert.InRange(Headers().Length, 3, 24);
            var revision = Doc.Revision;
            foreach (var height in new[] { 42, 126, 84, 42 }) {
                var option = menu.Items.OfType<MenuItem>().Single(m => m.Tag!.ToString() == height.ToString());
                watch.Restart();
                option.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Layout();
                log.WriteLine($"Arrange 80 tracks at {height}: {watch.Elapsed.TotalMilliseconds:F1} ms");
                Assert.Equal(height, tracks.TrackHeight);
                Assert.Equal(height, Preferences.Default.PanelLayout.TrackHeightPreset);
                var current = Headers();
                Assert.InRange(current.Length, 3, 26);
                var header = current.Single(h => h.ViewModel!.TrackNo == 53);
                Assert.Equal(height, header.Bounds.Height);
                Assert.True(header.ViewModel!.IsSelected);
                Assert.InRange((double)selected.TrackNo, tracks.TrackOffset - .01, tracks.TrackOffset + tracks.ViewportTracks - .99);
                Assert.Equal((selected.TrackNo - tracks.TrackOffset) * height, Canvas.GetTop(header), 4);
                Assert.Equal(revision, Doc.Revision);
            }
            var scrollSamples = new System.Collections.Generic.List<double>();
            foreach (int first in new[] { 0, 10, 22, 51, 80, 17, 5, 72, 33, 0 }) {
                watch.Restart();
                tracks.TrackOffset = Math.Min(tracks.VScrollBarMax, first + .42);
                Layout();
                scrollSamples.Add(watch.Elapsed.TotalMilliseconds);
                var current = Headers();
                Assert.InRange(current.Length, 3, 26);
                var visible = Enumerable.Range(0, 80).Where(n =>
                    n + 1 > tracks.TrackOffset && n < tracks.TrackOffset + tracks.ViewportTracks);
                foreach (int i in visible) {
                    var row = current.Single(h => h.ViewModel!.TrackNo == i + 1);
                    Assert.Equal((i - tracks.TrackOffset) * 42, Canvas.GetTop(row), 4);
                    Assert.Equal(i == 52, row.ViewModel!.IsSelected);
                }
                var add = panel.GetVisualDescendants().OfType<TrackAdder>().Single();
                Assert.Equal(80, add.TrackNo);
                Assert.Equal((80 - tracks.TrackOffset) * 42, Canvas.GetTop(add), 4);
            }
            log.WriteLine($"80 tracks viewport jumps: {string.Join(", ", scrollSamples.Select(v => v.ToString("F1")))} ms");
            scrollSamples.Clear();
            for (int i = 0; i < 60; ++i) {
                watch.Restart();
                tracks.TrackOffset = i + .35;
                Layout();
                scrollSamples.Add(watch.Elapsed.TotalMilliseconds);
            }
            scrollSamples.Sort();
            log.WriteLine($"Track scroll, 60 steps: p50={scrollSamples[29]:F1}ms p95={scrollSamples[56]:F1}ms max={scrollSamples[^1]:F1}ms");
            tracks.TrackOffset = 0;
            Layout();
            var topRows = Headers().ToDictionary(row => row, row => row.ViewModel!);
            tracks.TrackOffset = 40;
            Layout();
            var reused = Headers().First(row => topRows.ContainsKey(row));
            var stale = topRows[reused];
            var currentTrack = project.tracks[reused.ViewModel!.TrackNo - 1];
            Assert.NotSame(stale, reused.ViewModel);
            Assert.NotEqual(stale.TrackNo, reused.ViewModel.TrackNo);
            Assert.Equal(revision, Doc.Revision);
            stale.ToggleMute();
            Assert.DoesNotContain(project.tracks, t => t.Mute);
            reused.MuteButton.Command!.Execute(reused.MuteButton.CommandParameter);
            Layout();
            Assert.Same(currentTrack, Assert.Single(project.tracks.Where(t => t.Mute)));
            Doc.Undo();
            Layout();
            Assert.DoesNotContain(project.tracks, t => t.Mute);
            reused.VolumeSlider.Value = -8;
            Layout();
            Assert.Same(currentTrack, Assert.Single(project.tracks.Where(t => t.Volume == -8)));
            Doc.Undo();
            Layout();
            Assert.Equal(0, currentTrack.Volume);
            tracks.SetTrackHeight(115);
            Assert.Equal(42, Preferences.Default.PanelLayout.TrackHeightPreset);
            using var reopened = new MainWindowViewModel();
            Assert.Equal(42, reopened.TracksViewModel.TrackHeight);
            Assert.True(Doc.ChangesSaved);
        } finally { CloseTestShell(window); }
    }

    [AvaloniaFact]
    public async Task SplitEditorAndMixerKeepOneTimelineOneClipAndOneSelection() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1440, Height = 900 };
        T Get<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Layout() {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
        Rect Box(Control c) => new(c.TranslatePoint(default, window)!.Value, c.Bounds.Size);
        try {
            window.ShowStudioHome(initial: true);
            window.Show();
            await window.WriteFromResourceAsync(null);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Layout();
            var timeline = Get<Grid>("ArrangementArea");
            var dock = Get<Border>("StudioDockSurface");
            var split = Get<PanelSplitter>("StudioDockSplitter");
            var piano = Assert.Single(window.GetVisualDescendants().OfType<PianoRoll>());
            var notes = piano.ViewModel.NotesViewModel;
            var part = Assert.IsType<UVoicePart>(Assert.Single(Doc.Project.parts));
            var note = Doc.Project.CreateNote(60, 0, 480);
            part.notes.Add(note);
            notes.SelectNote(note);
            var view = window.ViewModel.ViewSwitcher;
            var revision = Doc.Revision;
            Assert.True(piano.IsEffectivelyVisible);
            Assert.True(timeline.IsEffectivelyVisible);
            Assert.True(Box(timeline).Bottom <= Box(dock).Top);
            Assert.True(split.IsEffectivelyVisible);
            Assert.InRange(dock.Bounds.Height, 300, 520);
            double originalHeight = dock.Bounds.Height;
            split.ApplyDragDelta(-30);
            Layout();
            Assert.InRange(dock.Bounds.Height, originalHeight + 29, originalHeight + 31);
            split.ResetToDefault();
            Layout();
            Assert.InRange(dock.Bounds.Height, originalHeight - 1, originalHeight + 1);
            var focus = Get<Button>("StudioFocusButton");
            Click(focus);
            Layout();
            Assert.False(timeline.IsEffectivelyVisible);
            Assert.True(dock.Bounds.Height > originalHeight + 80);
            Click(focus);
            Layout();
            Assert.True(timeline.IsEffectivelyVisible);
            Assert.Contains(part.DisplayName, Get<TextBlock>("StudioDockText").Text);
            int Subscribers() => ((System.Collections.Generic.IEnumerable<ICmdSubscriber>)typeof(DocManager)
                .GetField("subscribers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Doc)!).Count();
            var viewport = Box(timeline);
            var elapsed = new double[50];
            var dispatch = new double[elapsed.Length];
            int warmSubscribers = 0;
            var timer = new System.Diagnostics.Stopwatch();
            for (int i = 0; i < 25; ++i) {
                timer.Restart();
                window.OnMenuMixer(window, new RoutedEventArgs());
                dispatch[2 * i] = timer.Elapsed.TotalMilliseconds;
                Layout();
                elapsed[2 * i] = timer.Elapsed.TotalMilliseconds;
                Assert.True(view.ShowMixer);
                Assert.True(timeline.IsEffectivelyVisible);
                Assert.Equal(viewport, Box(timeline));
                Assert.True(Get<ContentControl>("MixerContainer").IsEffectivelyVisible);
                Assert.False(piano.IsEffectivelyVisible);
                Assert.True(Box(timeline).Bottom <= Box(dock).Top);
                timer.Restart();
                window.OnMenuMixer(window, new RoutedEventArgs());
                dispatch[2 * i + 1] = timer.Elapsed.TotalMilliseconds;
                Layout();
                elapsed[2 * i + 1] = timer.Elapsed.TotalMilliseconds;
                if (i == 0) warmSubscribers = Subscribers();
                Assert.Equal(viewport, Box(timeline));
                Assert.True(view.ShowPianoRoll);
                Assert.Same(part, notes.Part);
                Assert.True(notes.Selection.Contains(note));
                Assert.Same(piano, Get<ContentControl>("PianoRollContainer").Content);
            }
            Assert.Equal(warmSubscribers, Subscribers());
            Array.Sort(dispatch);
            log.WriteLine($"50 switch handlers: p50={dispatch[24]:F2}ms p95={dispatch[47]:F2}ms max={dispatch[^1]:F2}ms");
            Array.Sort(elapsed);
            log.WriteLine($"50 dock switches including layout, headless 1440x900: p50={elapsed[24]:F2}ms p95={elapsed[47]:F2}ms max={elapsed[^1]:F2}ms subscribers={warmSubscribers}");
            var settings = new TrackSettingsDialog(Doc.Project.tracks[0]);
            window.PresentTool(settings);
            Layout();
            Assert.True(view.ShowContext);
            Assert.True(timeline.IsEffectivelyVisible);
            Assert.False(piano.IsEffectivelyVisible);
            Assert.True(settings.IsEffectivelyVisible);
            Click(Get<Button>("ContextToolTab"));
            Layout();
            Assert.True(piano.IsEffectivelyVisible);
            Assert.False(settings.IsEffectivelyVisible);
            settings.Close();
            window.Width = 800;
            window.Height = 480;
            Layout();
            Assert.True(piano.IsEffectivelyVisible);
            Assert.False(timeline.IsEffectivelyVisible);
            Assert.False(split.IsEffectivelyVisible);
            Assert.True(Get<Button>("ViewTabWorkspace").IsEffectivelyVisible);
            window.Width = 1200;
            window.Height = 800;
            Layout();
            Assert.True(timeline.IsEffectivelyVisible);
            Click(Get<Button>("ViewTabWorkspace"));
            Layout();
            Assert.True(view.ShowWorkspace);
            Assert.Equal(35, dock.Bounds.Height);
            Click(Get<Button>("ViewTabPianoRoll"));
            Layout();
            Assert.True(piano.IsEffectivelyVisible);
            Assert.Same(part, notes.Part);
            Assert.True(notes.Selection.Contains(note));
            Assert.Equal(revision, Doc.Revision);
        } finally { CloseTestShell(window); }
    }

    [AvaloniaFact]
    public async Task SharedInspectorStaysWithVocalEditorWhenResizingDetachingAndMixing() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1366, Height = 768 };
        T Get<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Layout() {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
        Rect Box(Control c) => new(c.TranslatePoint(default, window)!.Value, c.Bounds.Size);
        int Subscribers() => ((System.Collections.Generic.IEnumerable<ICmdSubscriber>)typeof(DocManager)
            .GetField("subscribers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Doc)!).Count();
        NotePropertiesViewModel? inspectorModel = null;
        try {
            window.ShowStudioHome(initial: true);
            window.Show();
            await window.WriteFromResourceAsync(null);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var piano = Assert.Single(window.GetVisualDescendants().OfType<PianoRoll>());
            var notes = piano.ViewModel.NotesViewModel;
            var part = Assert.IsType<UVoicePart>(Assert.Single(Doc.Project.parts));
            var note = Doc.Project.CreateNote(60, 0, 480);
            part.notes.Add(note);
            notes.ShowNoteParams = true;
            notes.SelectNote(note);
            var view = window.ViewModel.ViewSwitcher;
            var host = Get<ContentControl>("RightInspectorHost");
            var library = Get<Border>("LibraryPanelHost");
            var right = Get<Border>("RightInspector");
            Layout();
            var inspector = Assert.IsType<NotePropertiesControl>(host.Content);
            inspectorModel = Assert.IsType<NotePropertiesViewModel>(inspector.DataContext);
            var scroll = inspector.FindControl<ScrollViewer>("InspectorScroll")!;
            var revision = Doc.Revision;
            foreach (var size in new[] { (1366, 768), (800, 480), (910, 760), (1440, 900) }) {
                (window.Width, window.Height) = size;
                Layout();
                Assert.True(view.ShowInspector && right.IsEffectivelyVisible && inspector.IsEffectivelyVisible);
                Assert.False(view.ShowLibrary || library.IsEffectivelyVisible);
                log.WriteLine($"{size}: editor={Box(piano)}, right={Box(right)}, inspector={Box(inspector)}");
                Assert.True(Box(right).Left >= Box(piano).Right - 1);
                Assert.True(Box(right).Height > Box(piano).Height);
                Assert.True(Box(right).Width >= 220);
                Assert.InRange(inspector.Bounds.Width, 264, Box(right).Width - 5);
                Assert.True(Box(inspector.FindControl<Button>("InspectorLibrary")!).Right <= Box(right).Right);
                var tuning = inspector.GetVisualDescendants().OfType<Slider>().First(x => x.Tag as string == "Tuning");
                Assert.True(Box(tuning).Width >= 32 && Box(tuning).Right <= Box(right).Right, $"tuning={Box(tuning)}");
                Assert.Same(inspector, Assert.Single(window.GetVisualDescendants().OfType<NotePropertiesControl>()));
                Assert.True(notes.Selection.Contains(note));
                Click(inspector.FindControl<Button>("InspectorLibrary")!);
                Layout();
                Assert.True(library.IsEffectivelyVisible && view.ShowLibrary && !view.ShowInspector);
                Click(Get<Button>("LibraryProperties"));
                Layout();
                Assert.Same(inspector, host.Content);
                Assert.True(inspector.IsEffectivelyVisible);
            }
            var slot = window.ViewModel.LibraryPanel;
            foreach (double width in new double[] { 220, 272, 320, 480, 272 }) {
                slot.Width = width;
                Layout();
                Assert.InRange(inspector.Bounds.Width, Math.Max(264, width - 7), Math.Max(264, width - 5));
                var viewport = Get<ScrollViewer>("InspectorViewport");
                Assert.Equal(width < 270, viewport.Extent.Width > viewport.Viewport.Width + 1);
            }
            scroll.Offset = new Vector(0, 88);
            Layout();
            double offset = scroll.Offset.Y;
            Assert.True(offset > 0);
            window.OnMenuMixer(window, new RoutedEventArgs());
            Layout();
            Assert.True(view.ShowMixer && library.IsEffectivelyVisible);
            Assert.False(inspector.IsEffectivelyVisible);
            window.OnMenuMixer(window, new RoutedEventArgs());
            Layout();
            Assert.True(view.ShowInspector && inspector.IsEffectivelyVisible);
            Assert.Equal(offset, scroll.Offset.Y, 1);
            int count = Subscribers();
            for (int i = 0; i < 3; i++) {
                Preferences.Default.DetachPianoRoll = true;
                window.SetPianoRollAttachment();
                Layout();
                var detached = Assert.IsType<PianoRollDetachedWindow>(TopLevel.GetTopLevel(piano));
                detached.UpdateLayout();
                Assert.Null(host.Content);
                Assert.Same(detached, TopLevel.GetTopLevel(inspector));
                Assert.Same(inspector, Assert.Single(detached.GetVisualDescendants().OfType<NotePropertiesControl>()));
                Assert.False(view.ShowInspector);
                Preferences.Default.DetachPianoRoll = false;
                window.SetPianoRollAttachment();
                Layout();
                Assert.Same(inspector, host.Content);
                Assert.Same(window, TopLevel.GetTopLevel(inspector));
                Assert.True(view.ShowInspector && notes.Selection.Contains(note));
                Assert.Equal(count, Subscribers());
                Assert.Equal(offset, scroll.Offset.Y, 1);
            }
            Assert.Equal(revision, Doc.Revision);
        } finally { CloseTestShell(window); }
        Assert.True(inspectorModel!.IsDisposed);
    }

    [AvaloniaFact]
    public async Task DockPianoRollKeepsTheSelectionAndPluginHelpUsesTheSameWorkspace() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 910, Height = 610 };
        try {
            window.ShowStudioHome(initial: true);
            window.Show();
            await window.WriteFromResourceAsync(null);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var piano = Assert.Single(window.GetVisualDescendants().OfType<PianoRoll>());
            var notes = piano.ViewModel.NotesViewModel;
            var part = Assert.IsType<UVoicePart>(Assert.Single(Doc.Project.parts));
            var note = Doc.Project.CreateNote(60, 0, 480);
            part.notes.Add(note);
            notes.SelectNote(note);
            Preferences.Default.DetachPianoRoll = true;
            window.SetPianoRollAttachment();
            Dispatcher.UIThread.RunJobs();
            var detached = Assert.IsType<PianoRollDetachedWindow>(TopLevel.GetTopLevel(piano));
            Assert.Same(window, detached.WorkspaceOwner);
            var frame = detached.FindControl<WorkspaceChildFrame>("ChildFrame")!;
            Assert.Same(piano, Assert.IsType<ContentControl>(frame.Body).Content);
            var title = frame.FindControl<TextBlock>("EditorTitle")!;
            Assert.NotEmpty(title.Text ?? "");
            Assert.Equal(detached.Title, title.Text);
            Click(frame.FindControl<Button>("DockEditor")!);
            Dispatcher.UIThread.RunJobs();
            Assert.False(Preferences.Default.DetachPianoRoll);
            Assert.Same(window, TopLevel.GetTopLevel(piano));
            Assert.True(piano.IsEffectivelyVisible);
            Assert.Same(part, notes.Part);
            Assert.True(notes.Selection.Contains(note));

            var info = new VstEditorWindow();
            info.Show(window);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(window, TopLevel.GetTopLevel(info));
            Assert.False(info.FindControl<Button>("OpenEditorBtn")!.IsEffectivelyEnabled);
            Assert.Equal(ThemeManager.GetString("vsteditor.noplugin"),
                info.FindControl<SelectableTextBlock>("NativeStatus")!.Text);
            Click(info.FindControl<Button>("CloseButton")!);
            Assert.True(info.IsClosed);
            Assert.True(notes.Selection.Contains(note));
        } finally {
            CloseTestShell(window);
        }
    }

    [AvaloniaFact]
    public void StudioOnlyLoadsATemplateForAnExplicitNewProjectAndProtectsItsMetadata() {
        var template = OpenUtau.Core.Format.Ustx.Create();
        template.name = "Template Track";
        template.tracks[0].TrackName = "Configured";
        Directory.CreateDirectory(PathManager.Inst.TemplatesPath);
        var path = Path.Combine(PathManager.Inst.TemplatesPath, "default.utv");
        OpenUtau.Core.Format.UtvProject.SaveTemplate(path, template);
        Assert.Equal(path, NextStartup.StartupFile(["UTvTU.exe", "--next-editor", path]));
        Assert.Equal(path, NextStartup.StartupFile(["UTvTU.exe", path]));
        Assert.Null(NextStartup.StartupFile(["UTvTU.exe", "--next-editor"]));
        Assert.Null(NextStartup.StartupFile(["UTvTU.exe", Path.Combine(folder.FullName, "missing.utv")]));
        Preferences.Default.RecentFiles.Clear();
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false);
        try {
            window.ShowStudioHome(initial: true);
            window.Show();
            Assert.Empty(window.GetVisualDescendants().OfType<WelcomeView>());
            Assert.Empty(window.ViewModel.RecentFiles);
            Assert.NotEqual("Configured", Assert.Single(Doc.Project.tracks).TrackName);
            Assert.True(Doc.ChangesSaved);
            window.ViewModel.NewProject(("Draft", new ProjectAlbum { author = "Singer" }));
            Assert.Equal("Configured", Assert.Single(Doc.Project.tracks).TrackName);
            Assert.Equal("Draft", Doc.Project.name);
            Assert.Equal("Singer", Doc.Project.album!.author);
            Assert.False(Doc.ChangesSaved);
            Assert.True(string.IsNullOrEmpty(Doc.Project.FilePath));
            Assert.DoesNotContain(path, Preferences.Default.RecentFiles);
            window.ViewModel.OpenTemplate(path);
            Assert.Equal("default", Doc.Project.name);
            Assert.True(string.IsNullOrEmpty(Doc.Project.FilePath));
            Assert.DoesNotContain(path, Preferences.Default.RecentFiles);
        } finally {
            CloseTestShell(window);
        }
    }

    [AvaloniaFact]
    public void ClosingInitialHomeLeavesUnopenedRecoveryDiscoverable() {
        string previous = Path.Combine(folder.FullName, "previous-autosave.utv");
        OpenUtau.Core.Format.UtvProject.SaveTemplate(previous, OpenUtau.Core.Format.Ustx.Create());
        Preferences.Default.RecoveryPath = previous;
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false);
        window.ShowStudioHome(initial: true);
        window.Show();
        window.Close();
        Assert.Equal(previous, Preferences.Default.RecoveryPath);
        Assert.True(File.Exists(previous));
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecoveredEmptyTrackNeedsSaveAsAndNeverOverwritesItsSource(bool incremental) {
        using var vm = new MainWindowViewModel();
        var project = OpenUtau.Core.Format.Ustx.Create();
        Doc.ExecuteCmd(new LoadProjectNotification(project));
        string backup;
        if (incremental) {
            Doc.EnableUtvRecovery = true;
            Doc.StartUndoGroup();
            Doc.ExecuteCmd(TrackMixCommands.Volume(project.tracks[0], -7));
            Doc.EndUndoGroup();
            backup = Path.Combine(folder.FullName, ".recovery-test.utv");
            File.Copy(Preferences.Default.RecoveryPath, backup);
            OpenUtau.Core.Format.UtvProject.CloseRecovery(project);
            Preferences.Default.RecoveryPath = backup;
        } else {
            project.tracks[0].Volume = -7;
            Assert.True(OpenUtau.Core.Format.UtvProject.TryCheckpoint(project));
            backup = Path.Combine(folder.FullName, "previous-autosave.utv");
            File.Copy(Preferences.Default.RecoveryPath, backup);
            OpenUtau.Core.Format.UtvProject.CloseRecovery(project);
            Preferences.Default.RecoveryPath = backup;
        }
        var data = File.ReadAllBytes(backup);
        Doc.EnableUtvRecovery = false;
        vm.OpenProject([backup]);
        Assert.True(Doc.Recovered);
        Assert.False(Doc.ChangesSaved);
        Assert.False(vm.ProjectSaved);
        Assert.True(string.IsNullOrEmpty(Doc.Project.FilePath));
        Assert.DoesNotContain(backup, Preferences.Default.RecentFiles);
        Assert.Equal(-7, Assert.Single(Doc.Project.tracks).Volume);
        if (incremental) {
            Doc.Undo();
            Assert.Equal(0, Doc.Project.tracks[0].Volume);
            Doc.Redo();
            Assert.Equal(-7, Doc.Project.tracks[0].Volume);
        }
        Assert.True(vm.SaveProject(Path.Combine(folder.FullName, "kept.utv")));
        Assert.True(Doc.ChangesSaved);
        Assert.False(Doc.Recovered);
        Assert.Equal(data, File.ReadAllBytes(backup));
    }

    [AvaloniaFact]
    public void AnExplicitChangeToAnEmptyTrackCannotBeDismissedAsAnUnchangedBlankProject() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        Assert.True(Doc.ChangesSaved);
        Doc.MarkProjectModified();
        Assert.False(Doc.ChangesSaved);
        Assert.True(vm.SaveProject(Path.Combine(folder.FullName, "changed.utv")));
        Assert.True(Doc.ChangesSaved);
    }

    [AvaloniaFact]
    public async Task HomeImportsAudioOnTheFirstTrackAsOneUndoAndSelectsTheNewClips() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false);
        try {
            window.ShowStudioHome(initial: true);
            window.Show();
            var project = Doc.Project;
            string a = AudioFile("a.wav");
            string b = AudioFile("b.wav");
            await window.OpenDroppedFiles([a, b], true);
            var clips = project.parts.Cast<UWavePart>().ToArray();
            Assert.Equal(2, clips.Length);
            Assert.Equal(2, project.tracks.Count);
            Assert.Equal(0, clips[0].trackNo);
            Assert.Equal(1, clips[1].trackNo);
            Assert.Null(window.Home);
            Assert.Equal(2, window.ViewModel.TracksViewModel.SelectedParts.Count);
            foreach (var clip in clips) await clip.Peaks;
            Doc.Undo();
            Assert.Empty(project.parts);
            Assert.Single(project.tracks);
            Doc.Redo();
            Assert.Equal(2, project.parts.Count);
        } finally {
            CloseTestShell(window);
        }
    }

    string AudioFile(string name) {
        string path = Path.Combine(folder.FullName, name);
        using var writer = new NAudio.Wave.WaveFileWriter(path, new NAudio.Wave.WaveFormat(44100, 16, 1));
        writer.Write(new byte[88200], 0, 88200);
        return path;
    }

    [AvaloniaTheory]
    [InlineData(42, 192)]
    [InlineData(63, 240)]
    [InlineData(84, 192)]
    [InlineData(105, 240)]
    public async Task TrackHeaderAdaptsToSourceAndFollowsUndo(int height, int width) {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var project = Doc.Project;
        var track = project.tracks[0];
        vm.ImportAudioFiles([AudioFile("one.wav")], destination: track, tick: 240);
        var original = Assert.IsType<UWavePart>(Assert.Single(project.parts));
        await original.Peaks;
        Assert.Single(project.tracks);
        Assert.Equal(240, original.position);
        var (win, _, header, items) = TrackHeaderLayoutTests.Setup(height, width, track);
        try {
            void Layout() { Dispatcher.UIThread.RunJobs(); win.UpdateLayout(); }
            var model = header.ViewModel!;
            Assert.True(model.IsAudioTrack);
            Assert.Equal("one.wav", model.SourceLabel);
            Assert.Equal(height >= 63, header.ClipSourceButton.IsEffectivelyVisible);
            Assert.False(header.RendererButton.IsEffectivelyVisible);
            Assert.True(header.OverflowButton.IsEffectivelyVisible);
            var synth = new UWavePart { FilePath = original.FilePath, position = 1920,
                instrument = new UInstrumentClip { PluginName = "Wavetable", PluginUid = "vst3:test" } };
            synth.Load(project);
            await synth.Peaks;
            Doc.StartUndoGroup();
            Doc.ExecuteCmd(new AddPartCommand(project, synth));
            Doc.EndUndoGroup();
            Layout();
            Assert.True(model.IsMixedTrack);
            Assert.Equal(2, model.ClipCount);
            Assert.False(model.HasVocalControls);
            Assert.Contains("2", model.SourceLabel);
            if (height >= 63) Assert.True(header.ClipSourceButton.Bounds.Width > 0);
            Doc.StartUndoGroup();
            Doc.ExecuteCmd(new AddPartCommand(project, new UVoicePart { position = 0, Duration = 1920 }));
            Doc.EndUndoGroup();
            Layout();
            Assert.True(model.IsMixedTrack && model.HasVocalControls);
            Assert.Equal(3, model.ClipCount);
            Assert.Equal(height > 84, header.RendererButton.IsEffectivelyVisible);
            Assert.False(header.AddSourcePart.IsEffectivelyVisible);
            var parts = TrackHeader.Sources(project, track);
            Assert.Equal(3, parts.Length);
            Assert.IsType<UVoicePart>(parts[0].Part);
            Assert.Same(original, parts[1].Part);
            Assert.Same(synth, parts[2].Part);
            Assert.Contains("Wavetable", parts[2].Label);
            Doc.Undo();
            Layout();
            Assert.True(model.IsMixedTrack && !model.HasVocalControls);
            Doc.Undo();
            Layout();
            Assert.True(model.IsAudioTrack);
            Doc.Redo();
            Layout();
            Assert.True(model.IsMixedTrack);
        } finally {
            items.Clear();
            Dispatcher.UIThread.RunJobs();
            win.Close();
        }
    }

    string MidiFile(UProject project) {
        var path = Path.Combine(folder.FullName, "source.MID");
        new UInstrumentClip {
            Notes = [
                new UInstrumentNote { Tick = 60, Length = 180, Key = 72, Channel = 5, Velocity = 82 },
                new UInstrumentNote { Tick = 60, Length = 120, Key = 32, Channel = 10, Velocity = 98 },
            ],
        }.ExportMidi(path, project, 0);
        return path;
    }

    [AvaloniaFact]
    public async Task MelodyCopiesBetweenAClippedOfflineInstrumentAndThePianoWithoutReplacingTheSource() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false);
        window.Show();
        try {
            var project = Doc.Project;
            var original = new UInstrumentClip {
                PluginUid = "test:offline", PluginName = "Pads",
                Notes = [
                    new() { Key = 48, Tick = 0, Length = 540, Velocity = 82, Channel = 3 },
                    new() { Key = 67, Tick = 240, Length = 120 },
                    new() { Key = 67, Tick = 360, Length = 60 },
                    new() { Key = 64, Tick = 600, Length = 300 },
                    new() { Key = 59, Tick = 890, Length = 60 },
                ],
            };
            var wave = InstrumentDialog.Publish(project, null, original, AudioFile("top.wav"), 960);
            await wave.Peaks;
            Doc.StartUndoGroup();
            Doc.ExecuteCmd(new ResizeWavePartCommand(project, wave, -120, true));
            Doc.ExecuteCmd(new ResizeWavePartCommand(project, wave, -120, false));
            Doc.EndUndoGroup();
            Assert.Equal((1080, 720), (wave.position, wave.Duration));
            var before = Doc.GetUtvCopyCounts();
            await window.CopyMelodyAsync(wave);
            var voice = Assert.Single(project.parts.OfType<UVoicePart>());
            Assert.Equal(wave.position, voice.position);
            Assert.Equal(new[] { (0, 120, 48), (120, 120, 67), (240, 60, 67), (300, 120, 48), (480, 240, 64) },
                voice.notes.Select(n => (n.position, n.duration, n.tone)));
            Assert.All(voice.notes, n => Assert.False(n.OverlapError));
            Assert.Equal(5, wave.instrument!.Notes.Count);
            Assert.Equal((82, 3), (wave.instrument.Notes[0].Velocity, wave.instrument.Notes[0].Channel));
            Assert.Equal((before.Item1 + 1, 0, 0), Doc.GetUtvCopyCounts());
            var counts = Doc.GetUtvCopyCounts();
            var operation = window.CopyMelodyAsync(voice);
            Dispatcher.UIThread.RunJobs();
            var editor = Assert.Single(window.GetVisualDescendants().OfType<TrackSoundDialog>());
            Assert.True(editor.Confirm.IsEnabled);
            Click(editor.CancelButton);
            await operation.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(counts, Doc.GetUtvCopyCounts());
            Assert.Same(wave, Assert.Single(project.parts.OfType<UWavePart>()));
            string path = OpenUtau.Core.Format.UtvProject.CreateCopy(Path.Combine(folder.FullName, "top"), project);
            OpenUtau.Core.Format.Formats.LoadProject([path]);
            Assert.Equal(counts, Doc.GetUtvCopyCounts());
            var reopened = Assert.Single(Doc.Project.parts.OfType<UWavePart>());
            await reopened.Peaks;
            Doc.Undo();
            Assert.Same(reopened, Assert.Single(Doc.Project.parts));
            await window.CopyMelodyAsync(voice); // stale selection from a previous session
            Assert.Same(reopened, Assert.Single(Doc.Project.parts));
            Doc.Redo();
            Assert.Equal(5, Assert.Single(Doc.Project.parts.OfType<UVoicePart>()).notes.Count);
        } finally {
            CloseTestShell(window);
        }
    }

    [AvaloniaFact]
    public async Task DropMidiKeepsIndependentInstrumentNotesOffTheTimelineUntilConfirmed() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false);
        window.Show();
        try {
            var project = Doc.Project;
            var path = MidiFile(project);
            Assert.True(MainWindow.IsSingleMidi([path]));
            Assert.False(MainWindow.IsSingleMidi([path, path]));
            var open = window.OpenDroppedFiles([path], false);
            Dispatcher.UIThread.RunJobs();
            var chooser = Assert.Single(window.GetVisualDescendants().OfType<MidiDestinationDialog>());
            Assert.True(chooser.FindControl<Button>("AsVoice")!.IsVisible);
            Assert.True(chooser.FindControl<Button>("AsProject")!.IsVisible);
            Click(chooser.FindControl<Button>("AsInstrument")!);
            async Task<TrackSoundDialog> WaitForSounds() {
                for (int i = 0; i < 200 && !window.GetVisualDescendants().OfType<TrackSoundDialog>().Any(); i++) {
                    await Task.Delay(15);
                }
                return Assert.Single(window.GetVisualDescendants().OfType<TrackSoundDialog>());
            }
            Click((await WaitForSounds()).CancelButton);
            await open.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(project, Doc.Project);
            Assert.Empty(project.parts);
            Assert.Single(project.tracks);
            Assert.True(Doc.ChangesSaved);
            Assert.False(Doc.GetUndoState(out _));

            var retry = window.OpenMidiAsync(path, MidiEntry.Drop);
            Dispatcher.UIThread.RunJobs();
            Click(Assert.Single(window.GetVisualDescendants().OfType<MidiDestinationDialog>()).FindControl<Button>("AsInstrument")!);
            Click((await WaitForSounds()).Confirm);
            await retry.WaitAsync(TimeSpan.FromSeconds(5));
            var part = Assert.IsType<UVoicePart>(Assert.Single(project.parts));
            Assert.True(project.tracks[part.trackNo].IsInstrument);
            Assert.True(window.ViewModel.ViewSwitcher.ShowPianoRoll);
            var notes = part.notes.Select(InstrumentScore.ToMidi).OrderBy(n => n.Key).ToArray();
            Assert.Equal(2, notes.Length);
            Assert.Equal((60, 120, 32, 10, 98), (notes[0].Tick, notes[0].Length, notes[0].Key, notes[0].Channel, notes[0].Velocity));
            Assert.Equal((60, 180, 72, 5, 82), (notes[1].Tick, notes[1].Length, notes[1].Key, notes[1].Channel, notes[1].Velocity));
            Assert.All(part.notes, note => Assert.Equal("a", note.lyric));
            Doc.Undo();
            Assert.Empty(project.parts);
            Assert.Single(project.tracks);
        } finally {
            CloseTestShell(window);
            await PlaybackManager.Inst.ReleaseInstrumentsAsync();
        }
    }

    [AvaloniaFact]
    public async Task MidiOpenAndImportMakeReplacementExplicitAndCanCancelOnHome() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false);
        window.Show();
        try {
            var project = Doc.Project;
            var path = MidiFile(project);
            var import = window.OpenMidiAsync(path, MidiEntry.Import);
            Dispatcher.UIThread.RunJobs();
            var first = Assert.Single(window.GetVisualDescendants().OfType<MidiDestinationDialog>());
            Assert.True(first.FindControl<Button>("AsVoice")!.IsVisible);
            Assert.False(first.FindControl<Button>("AsProject")!.IsVisible);
            Click(first.FindControl<Button>("CancelButton")!);
            await import.WaitAsync(TimeSpan.FromSeconds(5));
            var open = window.OpenStartupFile(path);
            Dispatcher.UIThread.RunJobs();
            var second = Assert.Single(window.GetVisualDescendants().OfType<MidiDestinationDialog>());
            Assert.False(second.FindControl<Button>("AsVoice")!.IsVisible);
            Assert.True(second.FindControl<Button>("AsProject")!.IsVisible);
            Click(second.FindControl<Button>("CancelButton")!);
            await open.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(window.Home);
            Assert.Same(project, Doc.Project);
            Assert.Empty(project.parts);
            Assert.False(Doc.GetUndoState(out _));
        } finally {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task PlusMenuCanWriteMelodyWithoutAssigningASinger() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1200, Height = 740 };
        window.Show();
        try {
            var project = Doc.Project;
            var add = window.FindControl<Button>("AddTrackButton")!;
            Click(add);
            Dispatcher.UIThread.RunJobs();
            var panel = Assert.Single(window.GetVisualDescendants().OfType<TrackSoundDialog>());
            Click(panel.KindSinger);
            Dispatcher.UIThread.RunJobs();
            var picker = panel.Voices;
            Assert.Empty(project.parts);
            var melody = picker.FindControl<Button>("WriteMelody")!;
            Assert.True(melody.IsVisible);
            Click(melody);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            for (int i = 0; i < 200 && !window.ViewModel.ViewSwitcher.ShowPianoRoll; i++) await Task.Delay(10);
            Assert.True(panel.IsClosed);
            var part = Assert.IsType<UVoicePart>(Assert.Single(project.parts));
            Assert.Null(project.tracks[part.trackNo].Singer);
            Assert.True(window.ViewModel.ViewSwitcher.ShowPianoRoll);
            Doc.Undo();
            Assert.Empty(project.parts);
            Assert.Single(project.tracks);
        } finally {
            CloseTestShell(window);
        }
    }

    [AvaloniaFact]
    public async Task CancellingTrackInstrumentCreationLeavesNoHiddenClipOrHistory() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false);
        window.Show();
        try {
            var project = Doc.Project;
            var pending = window.AddInstrumentOnTrackAsync(project.tracks[0], 240);
            Dispatcher.UIThread.RunJobs();
            var panel = Assert.Single(window.GetVisualDescendants().OfType<TrackSoundDialog>());
            Click(panel.FindControl<Button>("CancelButton")!);
            Dispatcher.UIThread.RunJobs();
            await pending.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Empty(project.parts);
            Assert.Single(project.tracks);
            Assert.True(Doc.ChangesSaved);
            Assert.False(Doc.GetUndoState(out _));
        } finally {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task MultitrackClipboardKeepsWavePositionsAndIndependentInstrumentState() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var project = Doc.Project;
        var clipboard = Doc.PartsClipboard;
        var parts = new System.Collections.Generic.List<UWavePart>();
        try {
            vm.ImportAudioFiles([AudioFile("pad.wav"), AudioFile("dry.wav")], initial: true, tick: 960);
            parts.AddRange(project.parts.OfType<UWavePart>());
            var original = parts[0];
            original.name = "Warm pad";
            original.comment = "intro";
            original.skip = 40;
            original.trim = 120;
            original.fadein = 80;
            original.fadeout = 60;
            original.Unknown = new UnknownYaml();
            original.Unknown.Add("future", new YamlDotNet.RepresentationModel.YamlScalarNode("value"));
            original.instrument = new UInstrumentClip {
                PluginUid = "vst3:test", PluginName = "Test", StateBase64 = "AQID",
                Notes = [new UInstrumentNote { Key = 63, Tick = 33, Length = 480, Velocity = 88, Channel = 4 }],
            };
            parts[1].position = 1440;
            vm.TracksViewModel.CopyParts();
            parts.AddRange(Doc.PartsClipboard.OfType<UWavePart>());
            vm.TracksViewModel.PasteParts();
            var pasted = vm.TracksViewModel.SelectedParts.OfType<UWavePart>().OrderBy(p => p.trackNo).ToArray();
            parts.AddRange(pasted);
            Assert.Equal(2, pasted.Length);
            Assert.Equal((2, 960, "Warm pad", "intro"), (pasted[0].trackNo, pasted[0].position, pasted[0].name, pasted[0].comment));
            Assert.Equal((3, 1440, "dry.wav"), (pasted[1].trackNo, pasted[1].position, pasted[1].name));
            Assert.Equal((40, 120, 80, 60), (pasted[0].skip, pasted[0].trim, pasted[0].fadein, pasted[0].fadeout));
            Assert.True(pasted[0].Unknown!.Entries.Remove("future"));
            Assert.True(original.Unknown.Entries.ContainsKey("future"));
            var copy = Assert.IsType<UInstrumentClip>(pasted[0].instrument);
            Assert.NotEqual(original.instrument.InstanceId, copy.InstanceId);
            Assert.Equal(("vst3:test", "Test", "AQID"), (copy.PluginUid, copy.PluginName, copy.StateBase64));
            var note = Assert.Single(copy.Notes);
            Assert.Equal((63, 33, 480, 88, 4), (note.Key, note.Tick, note.Length, note.Velocity, note.Channel));
            note.Velocity = 50;
            Assert.Equal(88, original.instrument.Notes[0].Velocity);
            Doc.Undo();
            Assert.Equal(2, project.parts.Count);
            Assert.Equal(2, project.tracks.Count);
            Doc.Redo();
            Assert.Equal(4, project.parts.Count);
            Assert.Equal(4, project.tracks.Count);
        } finally {
            Doc.PartsClipboard = clipboard;
            await Task.WhenAll(parts.Select(p => p.Peaks));
        }
    }

    [AvaloniaFact]
    public async Task AudioReplacementProtectsInstrumentAndRejectsBrokenFilesBeforeEditing() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var project = Doc.Project;
        string path = AudioFile("raw.wav");
        vm.ImportAudioFiles([path], initial: true, tick: 960);
        var wave = Assert.IsType<UWavePart>(Assert.Single(project.parts));
        await wave.Peaks;
        wave.name = "Live take";
        string file = OpenUtau.Core.Format.UtvProject.CreateCopy(Path.Combine(folder.FullName, "song"), project);
        var restored = Assert.IsType<UWavePart>(Assert.Single(OpenUtau.Core.Format.UtvProject.OpenCopy(file).parts));
        await restored.Peaks;
        Assert.Equal("Live take", restored.name);
        string broken = Path.Combine(folder.FullName, "no.wav");
        Assert.Throws<InvalidDataException>(() => MainWindowViewModel.PlaceAudio(project, wave, broken, false));
        Assert.Same(wave, Assert.Single(project.parts));
        Assert.Null(Doc.ActiveUndoGroup);
        wave.instrument = new UInstrumentClip();
        MainWindowViewModel.PlaceAudio(project, wave, path, false);
        Assert.Same(wave, Assert.Single(project.parts));
        MainWindowViewModel.PlaceAudio(project, wave, path, true);
        var appended = project.parts.OfType<UWavePart>().Single(p => p != wave);
        await appended.Peaks;
        Assert.Equal((wave.trackNo, wave.End), (appended.trackNo, appended.position));
        Doc.Undo();
        Assert.Same(wave, Assert.Single(project.parts));
    }

    [AvaloniaFact]
    public async Task InvalidAudioNeverCreatesPhantomClipsOrMutatesAnEditedFirstTrack() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var project = Doc.Project;
        string bad = Path.Combine(folder.FullName, "damaged.wav");
        File.WriteAllText(bad, "bad");
        Assert.Throws<InvalidDataException>(() => vm.ImportAudioFiles([bad], initial: true));
        Assert.True(Doc.ChangesSaved);
        Assert.Empty(project.parts);
        Assert.Single(project.tracks);
        Doc.StartUndoGroup();
        Doc.ExecuteCmd(TrackMixCommands.Volume(project.tracks[0], -6));
        Doc.EndUndoGroup();
        vm.ImportAudioFiles([AudioFile("audio.wav")], initial: true, tick: 240);
        var clip = Assert.IsType<UWavePart>(Assert.Single(project.parts));
        await clip.Peaks;
        Assert.Equal(1, clip.trackNo);
        Assert.Equal(240, clip.position);
        Assert.Equal(-6, project.tracks[0].Volume);
    }

    [AvaloniaFact]
    public void StartingVocalsUsesPlaceholderOnceAndUndoesAsOneEdit() {
        using var vm = new MainWindowViewModel();
        var project = OpenUtau.Core.Format.Ustx.Create();
        Doc.ExecuteCmd(new LoadProjectNotification(project));
        var first = vm.StartVocalPart(null, true, 0);
        Assert.Single(project.tracks);
        Assert.Same(first, Assert.Single(project.parts));
        Assert.Equal(project.timeAxis.BarBeatToTickPos(4, 0), first.Duration);
        var second = vm.StartVocalPart(null, false, 1920);
        Assert.Equal(2, project.tracks.Count);
        Assert.Equal(1, second.trackNo);
        Assert.Equal(1920, second.position);
        Assert.Same(second, Assert.Single(vm.TracksViewModel.SelectedParts));
        Doc.Undo();
        Assert.Single(project.tracks);
        Assert.Same(first, Assert.Single(project.parts));
        Doc.Redo();
        Assert.Equal(2, project.tracks.Count);
        Assert.Contains(second, project.parts);
    }

    [AvaloniaTheory]
    [InlineData(800, 480)]
    [InlineData(1366, 768)]
    [InlineData(1920, 1080)]
    public void HomeActionsAndPickerReflowWithoutLosingTheBrowser(int width, int height) {
        using var home = new StudioHome();
        var window = new Window { Width = width, Height = height, Content = home };
        try {
            window.Show();
            int resume = 0, voice = 0, instrument = 0, audio = 0;
            home.SetSession("* Song", "NEXT", Array.Empty<string>(), _ => { });
            home.ReturnToProject = () => resume++;
            home.StartInstrument = () => instrument++;
            home.StartVoice = singer => { Assert.Null(singer); voice++; };
            home.ImportAudio = () => audio++;
            home.ShowProjects(new StartPage(new[] { new RecentProject("demo", "demo.utv", "Today") },
                "NEXT", null, ThemeManager.GetString, () => { }, () => { }, _ => { }, () => { }, _ => { }, () => { }), true);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var browser = Assert.Single(home.GetVisualDescendants().OfType<ProjectBrowser>());
            var actions = new[] { "Resume", "Instrument", "Audio", "Vocal" }.Select(k => home.FindControl<Button>(k)!).ToArray();
            foreach (var button in actions) {
                Assert.True(button.IsEffectivelyVisible && button.Bounds.Width > 80 && button.Bounds.Height >= 34,
                    $"{button.Name} {button.Bounds}");
                var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                Assert.InRange(point.X, 0, width);
                Assert.InRange(point.Y, 0, height);
                Click(button);
            }
            Dispatcher.UIThread.RunJobs();
            Assert.True(home.FindControl<SingerPicker>("Picker")!.IsEffectivelyVisible);
            Click(home.FindControl<Button>("Unassigned")!);
            Assert.True(home.DismissTransient());
            Assert.False(home.DismissTransient());
            Assert.Same(browser, Assert.Single(home.GetVisualDescendants().OfType<ProjectBrowser>()));
            Assert.Equal((1,1,1,1), (resume, instrument, audio, voice));
        } finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void StartingWithASingerKeepsTheWholeHistoryAcrossSaveReopenAndUndo(bool initial) {
        var singer = UTVocalTests.CreateWorkspaceBank(folder.FullName);
        var catalogue = SingerManager.Inst.Singers;
        catalogue.TryGetValue(singer.Id, out var previousSinger);
        catalogue[singer.Id] = singer;
        try {
            using var vm = new MainWindowViewModel();
            var doc = Doc;
            vm.NewProject();
            if (!initial) {
                doc.StartUndoGroup();
                doc.ExecuteCmd(TrackMixCommands.Volume(doc.Project.tracks[0], -3));
                doc.EndUndoGroup();
            }
            vm.StartVocalPart(singer, initial, 0);
            Assert.Equal((initial ? 1 : 2, 0, 0), doc.GetUtvCopyCounts());
            var path = Path.Combine(folder.FullName, "song.utv");
            Assert.True(vm.SaveProject(path));
            vm.OpenProject([path]);
            Assert.True(doc.ChangesSaved);
            Assert.Same(singer, doc.Project.tracks.Last().Singer);
            Assert.Equal(USingerType.UTVocal, doc.Project.tracks.Last().RendererSettings.Renderer!.SingerType);
            Assert.Single(doc.Project.parts);
            doc.Undo();
            Assert.Empty(doc.Project.parts);
            Assert.Null(Assert.Single(doc.Project.tracks).Singer);
            if (!initial) {
                Assert.Equal(-3, doc.Project.tracks[0].Volume);
                doc.Undo();
                Assert.Equal(0, doc.Project.tracks[0].Volume);
                doc.Redo();
            }
            doc.Redo();
            Assert.Single(doc.Project.parts);
            Assert.Same(singer, doc.Project.tracks.Last().Singer);
            Assert.Equal(0, doc.GetUtvCopyCounts().Omitted);
        } finally {
            if (previousSinger == null) catalogue.Remove(singer.Id);
            else catalogue[singer.Id] = previousSinger;
        }
    }

    [AvaloniaFact]
    public async Task VocalProblemLocatesOnlyTheNoteThatMatchesTheActivePhraseSnapshot() {
        var singer = UTVocalTests.CreateWorkspaceBank(folder.FullName);
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 800, Height = 520 };
        try {
            window.ShowStudioHome(initial: true);
            window.Show();
            await window.WriteFromResourceAsync(singer);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var roll = Assert.Single(window.GetVisualDescendants().OfType<PianoRoll>().Where(p => p.IsEffectivelyVisible));
            var notes = roll.ViewModel.NotesViewModel;
            var part = notes.Part!;
            var project = Doc.Project;
            var note = project.CreateNote(60, 480 - part.position, 480);
            part.notes.Add(note);
            var phrase = UTVocalTests.OneNote(singer, ticks: 61 * 2 * 480);
            part.renderPhrases.Add(phrase);
            Doc.ExecuteCmd(new PhonemizedNotification());
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var button = roll.FindControl<Button>("VocalProblemButton")!;
            Assert.True(button.IsEffectivelyVisible);
            Assert.True(button.Bounds.Width > 32);
            Assert.Equal(ThemeManager.GetString("studio.voice.problem.duration"),
                roll.FindControl<TextBlock>("VocalProblemLabel")!.Text);
            var history = Doc.GetUtvCopyCounts();
            Click(button);
            Assert.Same(note, notes.Selection.Single());
            Assert.Equal(history, Doc.GetUtvCopyCounts());
            notes.DeselectNotes();
            part.notes.Remove(note);
            part.notes.Add(project.CreateNote(60, 960, 480));
            Click(button);
            Assert.True(notes.Selection.IsEmpty);
            part.renderPhrases.Clear();
            Doc.ExecuteCmd(new PhonemizedNotification());
            Dispatcher.UIThread.RunJobs();
            Assert.NotEqual(ThemeManager.GetString("studio.voice.problem.duration"),
                button.IsVisible ? roll.FindControl<TextBlock>("VocalProblemLabel")!.Text : null);
        } finally {
            CloseTestShell(window);
        }
    }

    [AvaloniaFact]
    public void TimingNoticeTracksUndoAndMissingPluginsDoNotReplaceAnyAudio() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 800, Height = 520 };
        try {
            window.Show();
            var project = Doc.Project;
            var wave = InstrumentDialog.Publish(project, null, new UInstrumentClip {
                PluginName = "Offline", PluginUid = "test:unavailable", StateBase64 = "AA==",
                Notes = { new UInstrumentNote() },
            }, AudioFile("offline.wav"), 0);
            Assert.Null(wave.WaitForSamples(default));
            wave.Peaks?.GetAwaiter().GetResult();
            Dispatcher.UIThread.RunJobs();
            var button = window.FindControl<Button>("FrozenTimingButton")!;
            var part = Assert.Single(window.GetVisualDescendants().OfType<PartControl>(), p => p.part == wave);
            Assert.False(button.IsVisible);
            Assert.Equal(wave.DisplayName, part.Text);
            Doc.StartUndoGroup();
            Doc.ExecuteCmd(new BpmCommand(project, 91));
            Doc.EndUndoGroup();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(button.IsEffectivelyVisible);
            Assert.InRange(button.Bounds.Height, 24, 32);
            Assert.Contains(ThemeManager.GetString("instrument.timing.short"), part.Text);
            Click(button);
            Dispatcher.UIThread.RunJobs();
            var dialog = Assert.Single(window.GetVisualDescendants().OfType<InstrumentRefreshDialog>());
            Assert.False(dialog.FindControl<Button>("UpdateButton")!.IsEnabled);
            Assert.False(Assert.Single(dialog.GetVisualDescendants().OfType<CheckBox>()).IsEnabled);
            Click(dialog.FindControl<Button>("CancelButton")!);
            Dispatcher.UIThread.RunJobs();
            Assert.True(dialog.IsClosed);
            Assert.Same(wave, Assert.Single(project.parts));
            Doc.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.False(button.IsVisible);
            Assert.Equal(wave.DisplayName, part.Text);
            Doc.Redo();
            Dispatcher.UIThread.RunJobs();
            Assert.True(button.IsVisible);
        } finally {
            CloseTestShell(window);
        }
    }

    [AvaloniaFact]
    public void TempoRefreshKeepsSelectionAndAcrossTracksIsOneSavedUndoStep() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var project = Doc.Project;
        string Wave(int seed) {
            string path = Path.Combine(folder.FullName, seed + ".wav");
            using var writer = new NAudio.Wave.WaveFileWriter(path, new NAudio.Wave.WaveFormat(44100, 16, 1));
            writer.Write(Enumerable.Repeat((byte)seed, 88200).ToArray(), 0, 88200);
            return path;
        }
        for (int i = 1; i <= 2; i++) {
            var clip = new UInstrumentClip {
                PluginName = "Synth" + i, PluginUid = "missing" + i, StateBase64 = i == 1 ? "AQ==" : "Ag==",
                Notes = { new UInstrumentNote { Key = 60 + i } },
            };
            InstrumentDialog.Publish(project, null, clip, Wave(i), i * 1440);
        }
        Assert.Empty(InstrumentTiming.StaleClips(project));
        var revision = Doc.Revision;
        Doc.StartUndoGroup();
        Doc.ExecuteCmd(new BpmCommand(project, 90));
        Doc.EndUndoGroup();
        var original = InstrumentTiming.StaleClips(project);
        Assert.Equal(2, original.Count);
        vm.TracksViewModel.SelectPart(original[1]);
        var batch = original.Select((p, i) => new InstrumentBatch.Item(p, p.instrument!.Copy(false), Wave(i + 3))).ToArray();
        Assert.Throws<InvalidOperationException>(() => InstrumentDialog.PublishRefresh(project, revision, batch));
        InstrumentDialog.PublishRefresh(project, Doc.Revision, batch);
        Assert.Empty(InstrumentTiming.StaleClips(project));
        var selected = Assert.IsType<UWavePart>(Assert.Single(vm.TracksViewModel.SelectedParts));
        Assert.NotSame(original[1], selected);
        Assert.Same(selected, project.parts[1]);
        Doc.Undo();
        Assert.Same(original[1], Assert.Single(vm.TracksViewModel.SelectedParts));
        Assert.Equal(2, InstrumentTiming.StaleClips(project).Count);
        Doc.Redo();
        Assert.Same(selected, Assert.Single(vm.TracksViewModel.SelectedParts));
        void ReadAudio() {
            foreach (var wave in Doc.Project.parts.Cast<UWavePart>()) {
                Assert.Null(wave.WaitForSamples(default));
                wave.Peaks?.GetAwaiter().GetResult();
            }
        }
        ReadAudio();
        foreach (var part in original) {
            Assert.Null(part.WaitForSamples(default));
            part.Peaks?.GetAwaiter().GetResult();
        }
        Assert.Equal(0, Doc.GetUtvCopyCounts().Omitted);
        string path = Path.Combine(folder.FullName, "two-synths.utv");
        Assert.True(vm.SaveProject(path));
        vm.OpenProject([path]);
        ReadAudio();
        Assert.Empty(InstrumentTiming.StaleClips(Doc.Project));
        Doc.Undo();
        ReadAudio();
        Assert.Equal(2, InstrumentTiming.StaleClips(Doc.Project).Count);
        Doc.Undo();
        Assert.Empty(InstrumentTiming.StaleClips(Doc.Project));
        Doc.Redo();
        Doc.Redo();
        ReadAudio();
        Assert.Empty(InstrumentTiming.StaleClips(Doc.Project));
        Assert.Equal(new[] { "AQ==", "Ag==" }, Doc.Project.parts.Cast<UWavePart>().Select(p => p.instrument!.StateBase64));
    }

    [AvaloniaFact]
    public async Task PianoCanGiveAMelodyAVoiceAndRejectAnOldPickerAfterSwitchingParts() {
        var singer = UTVocalTests.CreateWorkspaceBank(folder.FullName);
        var catalogue = SingerManager.Inst.Singers;
        catalogue.TryGetValue(singer.Id, out var previousSinger);
        catalogue[singer.Id] = singer;
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 900, Height = 600 };
        try {
            window.ShowStudioHome(initial: true);
            window.Show();
            await window.WriteFromResourceAsync(null);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var piano = Assert.Single(window.GetVisualDescendants().OfType<PianoRoll>().Where(p => p.IsEffectivelyVisible));
            var project = Doc.Project;
            var first = Assert.Single(project.tracks);
            var part = Assert.Single(project.parts);
            var button = piano.FindControl<Button>("VoicePickerButton")!;
            var name = piano.FindControl<TextBlock>("VoiceName")!;
            Assert.True(button.IsEffectivelyVisible);
            Assert.True(button.Bounds.Width > 40);
            Assert.Equal(ThemeManager.GetString("tracks.selectsinger"), name.Text);
            Flyout OpenPicker() {
                Click(button);
                Dispatcher.UIThread.RunJobs();
                return Assert.IsType<Flyout>(typeof(PianoRoll).GetField("voicePicker",
                    BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(piano));
            }
            var popup = OpenPicker();
            var picker = Assert.IsType<SingerPicker>(popup.Content);
            var pickerVm = Assert.IsType<SingerPickerViewModel>(picker.DataContext);
            pickerVm.Selected = pickerVm.Rows.First(item => item.Singer == singer);
            picker.FindControl<TextBox>("SearchBox")!.RaiseEvent(new KeyEventArgs {
                RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter,
            });
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.False(popup.IsOpen);
            Assert.Same(singer, first.Singer);
            Assert.Equal(USingerType.UTVocal, first.RendererSettings.Renderer!.SingerType);
            Assert.Equal(singer.LocalizedName, name.Text);
            Assert.Equal(singer.Id, Preferences.Default.RecentSingers[0]);
            Doc.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.Same(part, Assert.Single(project.parts));
            Assert.Null(first.Singer);
            Assert.Equal(ThemeManager.GetString("tracks.selectsinger"), name.Text);
            Doc.Redo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(singer.LocalizedName, name.Text);
            var previousPicker = OpenPicker();
            var clear = ((SingerPicker)previousPicker.Content!).FindControl<Button>("ClearSingerButton")!;
            Assert.True(clear.IsVisible);
            var next = window.ViewModel.StartVocalPart(null, false, 0);
            Doc.ExecuteCmd(new LoadPartNotification(next, project, 0));
            Dispatcher.UIThread.RunJobs();
            Assert.False(previousPicker.IsOpen);
            Click(clear);
            Assert.Same(singer, first.Singer);
            Assert.Null(project.tracks[next.trackNo].Singer);
            Assert.Equal(ThemeManager.GetString("tracks.selectsinger"), name.Text);
            Assert.Equal(0, Doc.GetUtvCopyCounts().Omitted);
        } finally {
            CloseTestShell(window);
            if (previousSinger == null) catalogue.Remove(singer.Id);
            else catalogue[singer.Id] = previousSinger;
        }
    }

    [AvaloniaFact]
    public async Task VoicebankCanStartAnUndoableVocalWithoutGoingThroughANewProjectDialog() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1200, Height = 740 };
        try {
            window.ShowStudioHome(initial: true);
            window.Show();
            var project = Doc.Project;
            var singer = UTVocalTests.CreateWorkspaceBank(folder.FullName);
            window.ShowResourceCenter(false);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var tools = Assert.Single(window.GetVisualDescendants().OfType<ToolWorkspaceView>());
            var bankPage = Assert.Single(tools.GetVisualDescendants().OfType<SingersDialog>());
            bankPage.OpenSinger(singer);
            Assert.True(bankPage.FindControl<Border>("VocalBankSurface")!.IsVisible);
            await window.WriteFromResourceAsync(singer);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Null(window.Home);
            Assert.False(tools.IsEffectivelyVisible);
            Assert.True(window.ViewModel.ViewSwitcher.ShowPianoRoll);
            Assert.Same(project, Doc.Project);
            var track = Assert.Single(project.tracks);
            Assert.Same(singer, track.Singer);
            Assert.Equal(USingerType.UTVocal, track.RendererSettings.Renderer!.SingerType);
            Assert.IsType<UVoicePart>(Assert.Single(project.parts));
            Doc.Undo();
            Assert.Empty(project.parts);
            Assert.Null(Assert.Single(project.tracks).Singer);
        } finally {
            CloseTestShell(window);
        }
    }

    [AvaloniaFact]
    public async Task HomeCanStartAMelodyWhileThePluginDirectoryIsStillBeingChecked() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 800, Height = 480 };
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try {
            window.ShowStudioHome(initial: true);
            window.Show();
            var browser = window.ViewModel.PluginBrowser;
            var pending = browser.RefreshAtStartupAsync(token => complete.Task.WaitAsync(token));
            var home = window.Home!;
            Assert.Equal(ThemeManager.GetString("studio.scanning"), home.FindControl<TextBlock>("PluginState")!.Text);
            Click(home.FindControl<Button>("PluginSettings")!);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var prefs = window.FindControl<PreferencesView>("PreferencesHost")!;
            Assert.False(prefs.FindControl<Button>("RefreshPlugins")!.IsEnabled);
            window.HidePreferences();
            await window.WriteFromResourceAsync(null);
            Assert.Null(window.Home);
            var part = Assert.IsType<UVoicePart>(Assert.Single(Doc.Project.parts));
            Assert.False(pending.IsCompleted);
            complete.SetResult();
            await pending;
            Assert.Same(part, Assert.Single(Doc.Project.parts));
            Assert.False(Doc.ChangesSaved);

            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            var prompt = Assert.Single(window.GetVisualDescendants().OfType<ExitConfirmDialog>());
            Assert.False(closed.Task.IsCompleted);
            Click(prompt.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, ThemeManager.GetString("button.no"))));
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            AssertShellDetached(window);
        } finally {
            complete.TrySetResult();
            if (window.IsVisible) CloseTestShell(window);
        }
    }

    [AvaloniaFact]
    public async Task StudioHomeStartupBindsAReadyCatalogBeforeShowingAndReturnsFromTheActualCover() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1180, Height = 700 };
        try {
            var recent = new RecentProject("Singer.utv", "D:/Singer.utv", "Today") { Summary = "98 BPM" };
            window.ShowStudioHome(initial: true, catalog: Task.FromResult(new[] { recent }));
            window.Show();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var initial = Assert.IsType<StudioHome>(window.Home);
            Assert.True(initial.IsEffectivelyVisible && initial.Open.IsVisible);
            Assert.Equal("Singer", initial.ActiveTitle.Text);
            Click(initial.Settings);
            Assert.True(window.FindControl<PreferencesView>("PreferencesHost")!.IsEffectivelyVisible);
            window.HidePreferences();
            Assert.Same(initial, window.Home);
            window.ExitStudioHome();
            var project = Doc.Project;
            var part = window.ViewModel.StartInstrumentPart(PianoSource, 0, project.tracks[0], notes: [new()])!;
            window.ShowStudioHome(catalog: Task.FromResult(new[] { recent }));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var current = Assert.IsType<StudioHome>(window.Home);
            Assert.True(current.Resume.IsVisible);
            Assert.Equal(window.ViewModel.ProjectTitle, current.ActiveTitle.Text);
            Assert.Contains("BPM", current.AlbumSummary.Text);
            Click(current.Albums.GetVisualDescendants().OfType<Button>().Single());
            Assert.Null(window.Home);
            Assert.Same(part, Assert.Single(project.parts));
            Doc.Undo();
            Assert.Empty(project.parts);
        } finally { CloseTestShell(window); }
    }

    [AvaloniaFact]
    public async Task HomeStatusLinksOpenTheRightSettingsAndReturnToTheSameSession() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 800, Height = 480 };
        try {
            window.ShowStudioHome(initial: true);
            window.Show();
            var home = window.Home!;
            var project = Doc.Project;
            foreach (string name in new[] { "EngineSettings", "PluginSettings" }) {
                Click(home.FindControl<Button>(name)!);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                var prefs = window.FindControl<PreferencesView>("PreferencesHost")!;
                Assert.True(prefs.IsEffectivelyVisible);
                Assert.False(home.IsEffectivelyVisible);
                Assert.Equal(name == "PluginSettings", prefs.FindControl<AdaptiveColumns>("PagePlugins")!.IsVisible);
                Assert.Equal(name == "EngineSettings", prefs.FindControl<AdaptiveColumns>("PageGeneral")!.IsVisible);
                window.HidePreferences();
                Assert.Same(home, window.Home);
                Assert.True(home.IsEffectivelyVisible);
                Assert.Same(project, Doc.Project);
            }
        } finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ActualShellReturnsToTheSameDirtySessionAndCancelsNew() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1200, Height = 740 };
        try {
            window.Show();
            var project = Doc.Project;
            var part = window.ViewModel.StartVocalPart(null, true, 0);
            Assert.False(Doc.ChangesSaved);
            window.ShowStudioHome();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var home = Assert.IsType<StudioHome>(window.Home);
            Assert.True(home.HasSession);
            Assert.False(window.FindControl<Grid>("EditorToolsLayout")!.IsVisible);
            Assert.True(window.FindControl<WorkspaceHeader>("WorkspaceHeader")!.HomeMode);
            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.N, KeyModifiers = KeyModifiers.Control });
            Dispatcher.UIThread.RunJobs();
            var dialog = Assert.Single(window.GetVisualDescendants().OfType<CreateProjectDialog>());
            dialog.Close();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Same(home, window.Home);
            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            Dispatcher.UIThread.RunJobs();
            Assert.Null(window.Home);
            Assert.True(window.FindControl<Grid>("EditorToolsLayout")!.IsVisible);
            Assert.Same(project, Doc.Project);
            Assert.Same(part, Assert.Single(project.parts));
            Doc.Undo();
            Assert.Empty(project.parts);
        } finally {
            CloseTestShell(window);
        }
    }
}
