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
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using Serilog;
using UTvTU.Next;

namespace OpenUtau.App;

// The only bridge between the new launch surface and the existing application.
internal sealed class NextStartup {
    readonly IClassicDesktopStyleApplicationLifetime desktop;
    readonly LaunchWindow window = new();
    bool busy;

    public NextStartup(IClassicDesktopStyleApplicationLifetime desktop) {
        this.desktop = desktop;
        using var icon = AssetLoader.Open(new Uri("avares://OpenUtau/Assets/brand/utvtu.ico"));
        window.Icon = new WindowIcon(icon);
        window.Opened += Start;
        desktop.MainWindow = window;
    }

    internal static Task Initialize(Action<int>? stage = null) {
        var thread = Thread.CurrentThread;
        var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
        return Task.Run(() => {
            ToolsManager.Inst.Initialize();
            stage?.Invoke(1);
            SingerManager.Inst.Initialize();
            DocManager.Inst.Initialize(thread, scheduler, asyncPhraseBuilds: true);
            DocManager.Inst.PostOnUIThread = action => Dispatcher.UIThread.Post(action);
            stage?.Invoke(2);
            InitAudio();
        });
    }

    async void Start(object? sender, EventArgs args) {
        window.Opened -= Start;
        try {
            void Stage(int index) => window.SetStage(index, ThemeManager.GetString("next.loading" + index));
            Stage(0);
            await Initialize(index => Dispatcher.UIThread.Post(() => Stage(index)));
            if (!window.IsVisible) return;
            var arguments = Environment.GetCommandLineArgs();
            if (arguments.Length == 2 && File.Exists(arguments[1])) {
                Enter(new[] { arguments[1] });
                return;
            }
            var prefs = Preferences.Default;
            var recent = await Task.Run(() => AvailableProjects(prefs.RecentFiles)
                .Select(path => new ViewModels.RecentFileInfo(path)).ToArray());
            if (!window.IsVisible) return;
            string DisplayDate(DateTime date) {
                int days = (DateTime.Today - date.Date).Days;
                if (date.Year < 1900) return "—";
                return days is 0 or 1
                    ? ThemeManager.GetString(days == 0 ? "next.today" : "next.yesterday") + date.ToString(" HH:mm")
                    : date.ToString("yyyy-MM-dd");
            }
            window.Present(new StartPage(recent.Select(i => new RecentProject(i.Name, i.PathName,
                DisplayDate(i.LastWriteTime))).ToArray(), PlusInfo.VersionString,
                File.Exists(prefs.RecoveryPath) ? prefs.RecoveryPath : null,
                ThemeManager.GetString, () => Enter(), Pick, path => Enter(new[] { path }),
                () => Enter(legacyWelcome: true), paths => Enter(paths, drop: true),
                () => Enter(demo: true)), prefs.ReduceMotion);
        } catch (Exception error) {
            Log.Error(error, "NEXT startup failed");
            if (window.IsVisible) {
                await MessageBox.ShowError(window, error, "Failed to start UTvTU");
                window.Close();
            }
        }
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

    async void Enter(string[]? paths = null, bool legacyWelcome = false, bool drop = false, bool demo = false) {
        if (busy || !window.IsVisible) return;
        busy = true;
        try {
            if (paths?.FirstOrDefault(path => !File.Exists(path)) is { } missing)
                throw new FileNotFoundException(ThemeManager.GetString("next.missing"), missing);
            var editor = new MainWindow(skipWelcome: !legacyWelcome);
            editor.Show();
            desktop.MainWindow = editor;
            LoadingWindow.InitializeLoadingWindow();
            window.Close();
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
