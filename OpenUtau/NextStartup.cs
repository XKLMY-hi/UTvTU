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
        MotionOrigin.Track(this);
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
    readonly WorkspaceLaunchWindow window = new();
    readonly CancellationTokenSource startup = new();

    public NextStartup(IClassicDesktopStyleApplicationLifetime desktop) {
        this.desktop = desktop;
        using var icon = AssetLoader.Open(new Uri("avares://OpenUtau/Assets/brand/utvtu.ico"));
        window.Icon = new WindowIcon(icon);
        window.Opened += Start;
        window.Closed += (_, _) => startup.Cancel();
        desktop.MainWindow = window;
    }

    // Only real initialization work keeps the loading token on screen.
    internal static async Task Initialize(Action<int>? stage = null, CancellationToken token = default) {
        var thread = Thread.CurrentThread;
        var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
        async Task Run(int index, Func<Task> work) {
            token.ThrowIfCancellationRequested();
            stage?.Invoke(index);
            await work();
            token.ThrowIfCancellationRequested();
        }

        await Run(0, () => Task.Run(() => ToolsManager.Inst.Initialize(), token));
        await Run(1, () => Task.Run(() => {
            SingerManager.Inst.Initialize();
            DocManager.Inst.Initialize(thread, scheduler, asyncPhraseBuilds: true);
            DocManager.Inst.BackgroundUtvRecovery = true;
            DocManager.Inst.PostOnUIThread = action => Dispatcher.UIThread.Post(action);
            InitAudio();
        }, token));
        // The cache is enough to open the editor. A slow third-party probe must not
        // hold the loading window or outlive the main window which owns the scan.
        await Run(2, () => Task.Run(() => VstPluginRegistry.Inst, token));
        stage?.Invoke(3);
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
            var file = StartupFile(Environment.GetCommandLineArgs());
            var catalog = file == null ? ReadRecentAsync(Preferences.Default.RecentFiles.ToArray()) : null;
            // Let the last token frame render before constructing the editor on the UI thread.
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            if (!window.IsVisible) return;
            var main = new MainWindow(skipWelcome: true);
            desktop.MainWindow = main;
            if (file == null) main.ShowStudioHome(initial: true, catalog: catalog);
            main.Show();
            _ = main.ViewModel.PluginBrowser.RefreshAtStartupAsync();
            LoadingWindow.InitializeLoadingWindow();
            RetireAfterFirstFrame(window, main);
            if (file != null) await main.OpenStartupFile(file);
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
            Core.Format.UtvProject.AlbumStats? stats = null;
            var album = index == 0 ? Core.Format.UtvProject.ReadAlbum(path, out stats) : null;
            return (Info: info, Album: album, Stats: stats);
        }).ToArray());
        string DisplayDate(DateTime date) {
            int days = (DateTime.Today - date.Date).Days;
            if (date.Year < 1900) return "—";
            return days is 0 or 1
                ? ThemeManager.GetString(days == 0 ? "next.today" : "next.yesterday") + date.ToString(" HH:mm")
                : date.ToString("yyyy-MM-dd");
        }
        return rows.Select(row => new RecentProject(row.Info.Name, row.Info.PathName,
            DisplayDate(row.Info.LastWriteTime)) {
                Album = row.Album,
                Summary = row.Stats is { } score ? AlbumSummary(score) : null,
            }).ToArray();
    }

    internal static string AlbumSummary(Core.Format.UtvProject.AlbumStats score) =>
        string.Format(ThemeManager.GetString("studio.album.summary"), score.Tracks, score.Bpm, score.Beats, score.Unit);

    // Preferences stores most recently opened first, independently of file modification time.
    internal static string[] AvailableProjects(System.Collections.Generic.IEnumerable<string> recent) =>
        recent.Where(file => !Core.Format.UstxCompatibility.IsUstxpFile(file) && File.Exists(file)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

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

    // Keep old launch shortcuts usable without sending projects to the experimental timeline.
    internal static string? StartupFile(string[] arguments) {
        var paths = arguments.Skip(1).Where(arg => arg != "--next-editor").ToArray();
        return paths.Length == 1 && File.Exists(paths[0]) ? paths[0] : null;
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
