using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using OpenUtau.App.Controls;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using OpenUtau.Core.UTVocal;
using OpenUtau.Core.Ustx;
using Serilog;
using UTvTU.Next;

namespace OpenUtau.App.Views;

public partial class MainWindow {
    // Visiting home does not replace the document, undo history, scroll position or editing surface.
    internal StudioHome? Home => homePage?.Motion.Leaving == true ? null : StudioHomeHost.Content as StudioHome;
    bool homeBusy;

    internal void ShowStudioHome(bool initial = false, Task<RecentProject[]>? catalog = null) {
        if (shellDisposed || homeBusy || ToolDialogHost.IsBlocking || overlayPage.Active ||
                renderTool?.IsRendering == true || Home != null) return;
        var origin = MotionOrigin.Capture(this, new MotionOrigin(.04, .03));
        if (homePage.Motion.Leaving) homePage.Motion.Finish();
        if (preferencesPage.Active && !PreferencesHost.TryLeavePage()) return;
        if (toolsPage.Active) HideToolWorkspace();
        PauseClipInput();
        FinishPartEdit();
        pianoRoll?.CancelActiveInput();
        ++pianoRollOpenGeneration;
        if (viewModel.PlaybackViewModel.IsPlaying) PlaybackManager.Inst.PausePlayback();
        var home = new StudioHome {
            ReturnToProject = () => ExitStudioHome(),
            StartVoice = singer => RunHome(() => WriteVocalAsync(singer)),
            StartInstrument = () => RunHome(StartInstrumentAsync),
            ImportAudio = () => RunHome(ImportHomeAudioAsync),
            OpenProject = () => RunHome(PickHomeProject),
            ManageSettings = ShowPreferences,
            ManageVoices = () => ShowResourceCenter(false),
            ManageEngines = ShowEngineSettings,
            ManagePlugins = ShowPluginSettings,
            OpenDemo = () => RunHome(OpenDemoAsync),
        };
        StudioHomeHost.Content = home;
        homePage.Show(origin);
        home.SetSession(initial ? null : viewModel.ProjectTitle, viewModel.AppVersion,
            viewModel.TemplateFiles.Select(t => t.PathName), path => RunHome(() => OpenHomeFiles([path], template: true)),
            initial ? null : DocManager.Inst.Project);
        SetChromeForView(viewModel.ViewSwitcher.Chrome);
        StudioHomeHost.Focus();
        _ = FillHomeAsync(home, catalog);
    }

    async Task FillHomeAsync(StudioHome home, Task<RecentProject[]>? catalog) {
        var prefs = Preferences.Default;
        // A live project's current incremental log is not an abandoned session.
        string? recovery = !home.HasSession && File.Exists(prefs.RecoveryPath) ? prefs.RecoveryPath : null;
        RecentProject[] recent;
        try {
            recent = await (catalog ?? NextStartup.ReadRecentAsync(prefs.RecentFiles.ToArray()));
        } catch (Exception error) {
            Log.Warning(error, "Recent projects could not be read");
            recent = Array.Empty<RecentProject>();
        }
        if (shellDisposed || Home != home) return;
        home.ShowProjects(new StartPage(recent, viewModel.AppVersion, recovery, ThemeManager.GetString,
            () => RunHome(CreateProjectAsync), () => RunHome(PickHomeProject),
            path => RunHome(() => OpenHomeFiles([path])), () => ShowResourceCenter(false),
            paths => RunHome(() => OpenDroppedFiles(paths, true)), () => RunHome(OpenDemoAsync)), prefs.ReduceMotion);
        RefreshHomeSources();
    }

    void OnHomePluginCountChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) {
        if (e.PropertyName == nameof(viewModel.PluginBrowser.IsScanning))
            renderTool?.CheckPluginAvailability(viewModel.PluginBrowser.IsScanning);
        if (e.PropertyName is nameof(viewModel.PluginBrowser.InstrumentCount) or nameof(viewModel.PluginBrowser.IsScanning))
            RefreshHomeSources();
    }

    void RefreshHomeSources() {
        if (Home is not { } home) return;
        var engine = UTVEngines.Default;
        var state = UTVEngines.Inspect();
        var count = SingerManager.Inst.Singers.Values.Count(s => s.Found && s.SingerType == USingerType.UTVocal);
        string available = state.CanRender ? string.Format(ThemeManager.GetString("studio.voices"), count)
            : ThemeManager.GetString("studio.noengine");
        home.EngineState.Text = $"{engine.DisplayName} · {available}";
        home.PluginState.Text = viewModel.PluginBrowser.IsScanning
            ? ThemeManager.GetString("studio.scanning")
            : string.Format(ThemeManager.GetString("studio.synths"), viewModel.PluginBrowser.InstrumentCount);
        ToolTip.SetTip(home.EngineSettings, state.RenderProblem ?? ThemeManager.GetString("prefs.next.general"));
        ToolTip.SetTip(home.PluginSettings, ThemeManager.GetString("prefs.next.plugins"));
    }

    internal void ExitStudioHome(bool resetView = false) {
        if (Home is not { } home) return;
        homePage.Hide(() => {
            StudioHomeHost.Content = null;
            home.Dispose();
        });
        if (resetView) viewModel.ViewSwitcher.SwitchToWorkspace();
        SetChromeForView(viewModel.ViewSwitcher.Chrome);
        if (viewModel.ViewSwitcher.ShowPianoRoll && pianoRollWindow == null) pianoRoll?.Focus();
        else Focus();
    }

    async void RunHome(Func<Task> action) {
        if (homeBusy || Home is not { } home || shellDisposed || !StudioHomeHost.IsVisible ||
            ToolDialogHost.HasDialogs || overlayPage.Active) return;
        homeBusy = true;
        try {
            await action();
        } catch (Exception error) {
            Log.Error(error, "Home action failed");
            if (!shellDisposed) await MessageBox.ShowError(this, error);
        } finally {
            homeBusy = false;
            if (Home == home && !shellDisposed) RefreshHomeSources();
        }
    }

    void HandleHomeKey(KeyEventArgs e) {
        if (Home is not { } home || homeBusy) return;
        if (e.KeyModifiers == cmdKey && e.Key == Key.N) RunHome(CreateProjectAsync);
        else if (e.KeyModifiers == cmdKey && e.Key == Key.O) RunHome(PickHomeProject);
        else if (e.KeyModifiers == cmdKey && e.Key == Key.F) home.Search();
        else if (e.KeyModifiers == KeyModifiers.None && e.Key == Key.Escape) {
            if (!home.DismissTransient() && home.HasSession) ExitStudioHome();
        } else return;
        e.Handled = true;
    }

    internal void ShowEngineSettings() {
        ShowPreferences();
        if (preferencesPage.Active) PreferencesHost.ShowEngines();
    }

    internal async Task WriteFromResourceAsync(USinger? singer) {
        if (shellDisposed || singer?.Found == false || ToolDialogHost.IsBlocking || renderTool?.IsRendering == true) return;
        try {
            HideToolWorkspace();
            if (WelcomeHost.IsVisible) HideWelcome();
            await WriteVocalAsync(singer);
        } catch (Exception error) {
            Log.Error(error, "Starting a vocal part failed");
            if (!shellDisposed) await MessageBox.ShowError(this, error);
        }
    }

    async Task WriteVocalAsync(USinger? singer) {
        var part = viewModel.StartVocalPart(singer, initial: Home?.HasSession == false, DocManager.Inst.playPosTick);
        ExitStudioHome(resetView: true);
        await OpenPianoRollPartAsync(part, part.position);
    }

    Task StartInstrumentAsync() => EditInstrumentAsync(null);

    async Task ImportHomeAudioAsync() {
        var paths = await FilePicker.OpenFilesAboutProject(this, "menu.file.importaudio", FilePicker.AudioFiles);
        if (shellDisposed || paths is not { Length: > 0 }) return;
        await ImportAudioFilesAsync(paths);
    }

    async Task OpenDemoAsync() {
        if (!await CanReplaceSession()) return;
        var demo = NextStartup.CreateDemo();
        demo.ValidateFull();
        DocManager.Inst.ExecuteCmd(new LoadProjectNotification(demo));
        DocManager.Inst.Recovered = false;
        await OpenPianoRollPartAsync((UVoicePart)demo.parts[0], 0);
    }

    async Task PickHomeProject() {
        var files = await PickProjects();
        if (files is { Length: > 0 } && !shellDisposed) await OpenHomeFiles(files);
    }

    async Task<bool> CanReplaceSession() {
        if (shellDisposed || !await ResolveDraft(DraftPurpose.Replace)) return false;
        var manager = DocManager.Inst;
        var project = manager.Project;
        if (Home is not { HasSession: false } && !manager.ChangesSaved && !await AskIfSaveAndContinue()) return false;
        return !shellDisposed && manager.Project == project;
    }

    async Task OpenHomeFiles(string[] files, bool template = false) {
        if (files.Length == 1 && Core.Format.UstxCompatibility.IsUstxpFile(files[0])) {
            await MigrateUstxp(files[0]);
            return;
        }
        if (files.Length == 1 && !template && Home?.HasSession == true &&
            string.Equals(files[0], DocManager.Inst.Project.FilePath, StringComparison.OrdinalIgnoreCase)) {
            ExitStudioHome();
            return;
        }
        if (files.FirstOrDefault(f => !File.Exists(f)) is { } missing)
            throw new FileNotFoundException(ThemeManager.GetString("next.missing"), missing);
        if (!template && IsSingleMidi(files)) {
            await OpenMidiAsync(files[0], MidiEntry.Open);
            return;
        }
        if (!await CanReplaceSession()) return;
        if (template) viewModel.OpenTemplate(files[0]);
        else viewModel.OpenProject(files);
    }

    internal async Task OpenStartupFile(string path) {
        try {
            if (Core.Format.UstxCompatibility.IsUstxpFile(path)) {
                ShowStudioHome(initial: true);
                await MigrateUstxp(path);
                return;
            }
            if (IsSingleMidi([path])) {
                ShowStudioHome(initial: true);
                await OpenMidiAsync(path, MidiEntry.Open);
                return;
            }
            if (UTVBankInstaller.IsPackage(path)) {
                ShowStudioHome(initial: true);
                if (await MessageBox.Show(this, string.Format(ThemeManager.GetString("studio.install.voice"), Path.GetFileName(path)),
                        ThemeManager.GetString("workspace.singers.install"), MessageBox.MessageBoxButtons.YesNo) == MessageBox.MessageBoxResult.Yes)
                    await InstallVocalBankAsync(path);
                return;
            }
            viewModel.OpenProject([path]);
        } catch (Exception error) {
            Log.Error(error, "Opening the requested project failed");
            ShowStudioHome(initial: true);
            await MessageBox.ShowError(this, error);
        }
    }
}
