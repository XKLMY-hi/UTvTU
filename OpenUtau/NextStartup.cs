using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Threading;
using OpenUtau.App.Views;
using OpenUtau.App.Controls;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using OpenUtau.Core.Vst;
using Serilog;
using UTvTU.Next;

namespace OpenUtau.App;

internal sealed class WorkspaceLaunchWindow : LaunchWindow, IWorkspaceToolHost {
    readonly WorkspaceDialogHost dialogs = new();

    public WorkspaceLaunchWindow() {
        MountDialogs(dialogs);
        dialogs.BackgroundSurface = StartSurface;
        OpenUtau.Theming.WorkspaceTheme.Attach(this, dialogs);
        Closing += (_, e) => {
            if (!dialogs.HasDialogs) return;
            e.Cancel = true;
            dialogs.CloseTop();
        };
        Closed += (_, _) => dialogs.Shutdown();
    }

    void IWorkspaceToolHost.PresentTool(WorkspaceToolView tool) => dialogs.Push(tool);
}

// The only bridge between the new launch surface and the existing application.
internal sealed class NextStartup {
    readonly IClassicDesktopStyleApplicationLifetime desktop;
    LaunchWindow window = new();
    readonly CancellationTokenSource startup = new();
    bool busy;

    public NextStartup(IClassicDesktopStyleApplicationLifetime desktop) {
        this.desktop = desktop;
        using var icon = AssetLoader.Open(new Uri("avares://OpenUtau/Assets/brand/utvtu.ico"));
        window.Icon = new WindowIcon(icon);
        window.Opened += Start;
        window.Closed += (_, _) => startup.Cancel();
        desktop.MainWindow = window;
    }

    // Hold each visible stage only for the portion its work has not already consumed.
    internal static async Task Initialize(Action<int>? stage = null, CancellationToken token = default) {
        var thread = Thread.CurrentThread;
        var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
        async Task Run(int index, int minimumMs, Func<Task> work) {
            token.ThrowIfCancellationRequested();
            stage?.Invoke(index);
            var minimum = stage == null ? Task.CompletedTask : Task.Delay(minimumMs, token);
            await Task.WhenAll(work(), minimum);
        }

        await Run(0, 450, () => Task.Run(() => ToolsManager.Inst.Initialize(), token));
        await Run(1, 450, () => Task.Run(() => {
            SingerManager.Inst.Initialize();
            DocManager.Inst.Initialize(thread, scheduler, asyncPhraseBuilds: true);
            DocManager.Inst.PostOnUIThread = action => Dispatcher.UIThread.Post(action);
            InitAudio();
        }, token));
        await Run(2, 550, async () => {
            try {
                await VstPluginRegistry.Inst.RefreshAtStartupAsync(token);
            } catch (Exception e) when (e is not OperationCanceledException) {
                Log.Warning(e, "VST startup check failed; continuing with cached plugins.");
            }
        });
        await Run(3, 300, () => Task.CompletedTask);
    }

    // Keep the last token frame behind the destination until its first render has completed.
    internal static void RetireAfterFirstFrame(Window token, Window destination) {
        void Retire(object? sender, EventArgs args) {
            destination.Closed -= Retire;
            if (token.IsVisible) token.Close();
        }
        destination.Closed += Retire;
        destination.RequestAnimationFrame(_ => {
            if (destination.IsVisible) destination.RequestAnimationFrame(_ => Retire(null, EventArgs.Empty));
            else Retire(null, EventArgs.Empty);
        });
    }

    async void Start(object? sender, EventArgs args) {
        window.Opened -= Start;
        try {
            await Initialize(index => window.SetStage(index, ThemeManager.GetString("next.loading" + index)), startup.Token);
            if (!window.IsVisible) return;
            var arguments = Environment.GetCommandLineArgs().Where(arg => arg != "--next-editor").ToArray();
            var file = arguments.Length == 2 && File.Exists(arguments[1]) ? arguments[1] : null;
            // The optional experimental editor has no production timeline. Keep it opt-in only.
            if (!Environment.GetCommandLineArgs().Contains("--next-editor")) {
                var main = new MainWindow(skipWelcome: true);
                desktop.MainWindow = main;
                if (file == null) main.ShowStudioHome(initial: true);
                main.Show();
                LoadingWindow.InitializeLoadingWindow();
                RetireAfterFirstFrame(window, main);
                if (file != null) await main.OpenStartupFile(file);
                return;
            }
            if (file != null) {
                Enter(new[] { file }, fromToken: true);
                return;
            }
            var prefs = Preferences.Default;
            var recent = await ReadRecentAsync(prefs.RecentFiles.ToArray());
            if (!window.IsVisible) return;
            var token = window;
            var welcome = new WorkspaceLaunchWindow { Icon = token.Icon };
            welcome.Present(new StartPage(recent, PlusInfo.VersionString,
                File.Exists(prefs.RecoveryPath) ? prefs.RecoveryPath : null,
                ThemeManager.GetString, Create, Pick, path => Enter(new[] { path }),
                () => Enter(legacyWelcome: true), paths => Enter(paths, drop: true),
                () => Enter(demo: true)), prefs.ReduceMotion, token);
            welcome.Show();
            desktop.MainWindow = window = welcome;
            RetireAfterFirstFrame(token, welcome);
        } catch (OperationCanceledException) when (startup.IsCancellationRequested) {
            return;
        } catch (Exception error) {
            Log.Error(error, "NEXT startup failed");
            if (window.IsVisible) {
                await MessageBox.ShowError(window, error, "Failed to start UTvTU");
                window.Close();
            }
        }
    }

    internal static async Task<RecentProject[]> ReadRecentAsync(string[] files) {
        var rows = await Task.Run(() => AvailableProjects(files).Select((path, index) => {
            var info = new ViewModels.RecentFileInfo(path);
            return (Info: info, Album: index < 5 ? Core.Format.UtvProject.ReadAlbum(path) : null);
        }).ToArray());
        string DisplayDate(DateTime date) {
            int days = (DateTime.Today - date.Date).Days;
            if (date.Year < 1900) return "—";
            return days is 0 or 1
                ? ThemeManager.GetString(days == 0 ? "next.today" : "next.yesterday") + date.ToString(" HH:mm")
                : date.ToString("yyyy-MM-dd");
        }
        return rows.Select(row => new RecentProject(row.Info.Name, row.Info.PathName,
            DisplayDate(row.Info.LastWriteTime)) { Album = row.Album }).ToArray();
    }

    // Preferences stores most recently opened first, independently of file modification time.
    internal static string[] AvailableProjects(System.Collections.Generic.IEnumerable<string> recent) =>
        recent.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    // Create a fresh, unsaved copy per click. No synthetic paths enter the recent list.
    internal static Core.Ustx.UProject CreateDemo() {
        var project = Core.Format.Ustx.Create();
        project.name = "UTvTU";
        project.tracks[0].TrackName = "UTvTU";
        var part = new Core.Ustx.UVoicePart { name = "NEXT", trackNo = 0 };
        int[] melody = { 60, 64, 67, 69, 67, 64, 62, 64, 65, 69, 72, 71, 67, 64, 62, 60 };
        for (int i = 0; i < melody.Length; i++) {
            var note = project.CreateNote(melody[i], i * 480, i % 4 == 3 ? 480 : 420);
            note.lyric = "la";
            part.notes.Add(note);
        }
        // Match UVoicePart.AfterLoad even when the final note ends on a beat.
        part.Duration = part.GetMinDurTick(project);
        project.parts.Add(part);
        return project;
    }

    async void Create() {
        if (busy) return;
        busy = true;
        var dialog = new CreateProjectDialog();
        try {
            await dialog.ShowDialog(window);
        } finally { busy = false; }
        if (dialog.Result is { } creation) Enter(creation: creation);
    }

    async void Pick() {
        if (busy) return;
        busy = true;
        string[]? paths;
        try {
            paths = await FilePicker.OpenFilesAboutProject(window, "menu.file.open",
                FilePicker.ProjectFiles, FilePicker.UTV, FilePicker.USTXP, FilePicker.USTX,
                FilePicker.VSQX, FilePicker.UST, FilePicker.MIDI, FilePicker.UFDATA,
                FilePicker.MUSICXML, FilePicker.SVP);
        } catch (Exception e) {
            if (window.IsVisible) await MessageBox.ShowError(window, e);
            return;
        } finally { busy = false; }
        if (paths is { Length: > 0 }) Enter(paths);
    }

    async void Enter(string[]? paths = null, bool legacyWelcome = false, bool drop = false, bool demo = false, bool fromToken = false,
        (string Name, Core.Ustx.ProjectAlbum Album)? creation = null) {
        if (busy || !window.IsVisible) return;
        busy = true;
        try {
            if (paths?.FirstOrDefault(path => !File.Exists(path)) is { } missing)
                throw new FileNotFoundException(ThemeManager.GetString("next.missing"), missing);
            if (!legacyWelcome && Environment.GetCommandLineArgs().Contains("--next-editor")) {
                var next = new NextEditorHost(paths, demo);
                next.Window.Icon = window.Icon;
                next.Window.Show();
                desktop.MainWindow = next.Window;
                RetireAfterFirstFrame(window, next.Window);
                return;
            }
            var editor = new MainWindow(skipWelcome: !legacyWelcome, creation: creation);
            editor.Show();
            desktop.MainWindow = editor;
            LoadingWindow.InitializeLoadingWindow();
            if (fromToken) RetireAfterFirstFrame(window, editor);
            else window.Close();
            if (demo) {
                var project = CreateDemo();
                project.ValidateFull();
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
                DocManager.Inst.Recovered = false;
            } else if (paths != null) {
                if (drop) await editor.OpenDroppedFiles(paths, fromWelcome: true);
                else editor.OpenProjectFiles(paths);
            }
        } catch (Exception e) {
            Log.Error(e, "Failed to enter editor");
            if (desktop.MainWindow is { IsVisible: true } parent)
                await MessageBox.ShowError(parent, e);
        } finally { busy = false; }
    }

    private static void InitAudio() {
        Log.Information("Initializing audio.");
        if (!OS.IsWindows() || Core.Util.Preferences.Default.PreferPortAudio) {
            try {
                PlaybackManager.Inst.AudioOutput = new Audio.MiniAudioOutput();
            } catch (Exception e1) {
                Log.Error(e1, "Failed to init MiniAudio");
            }
        } else {
            try {
                PlaybackManager.Inst.AudioOutput = new NAudioOutput();
            } catch (Exception e2) {
                Log.Error(e2, "Failed to init NAudio");
            }
        }
        Log.Information("Initialized audio.");
    }
}
