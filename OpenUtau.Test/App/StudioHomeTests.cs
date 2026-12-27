using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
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
using OpenUtau.Core.Util;
using OpenUtau.Test.TestSupport;
using UTvTU.Next;
using Xunit;

namespace OpenUtau.Test.App;

[Collection("WorkspaceSession")]
public sealed class StudioHomeTests : IDisposable {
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

    public StudioHomeTests() {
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

    static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [AvaloniaFact]
    public void ClosingInitialHomeLeavesUnopenedRecoveryDiscoverable() {
        string previous = Path.Combine(folder.FullName, "previous-autosave.ustxp");
        Assert.True(OpenUtau.Core.Format.Ustxp.TryAutoSave(previous, OpenUtau.Core.Format.Ustx.Create()));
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
            backup = Path.Combine(folder.FullName, "previous-autosave.ustxp");
            Assert.True(OpenUtau.Core.Format.Ustxp.TryAutoSave(backup, project));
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
            Doc.ExecuteCmd(new LoadProjectNotification(new UProject { Saved = true }));
            window.Close();
        }
    }

    string AudioFile(string name) {
        string path = Path.Combine(folder.FullName, name);
        using var writer = new NAudio.Wave.WaveFileWriter(path, new NAudio.Wave.WaveFormat(44100, 16, 1));
        writer.Write(new byte[88200], 0, 88200);
        return path;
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
            Doc.ExecuteCmd(new LoadProjectNotification(new UProject { Saved = true }));
            window.Close();
        }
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
            Doc.ExecuteCmd(new LoadProjectNotification(new UProject { Saved = true }));
            window.Close();
        }
    }
}
