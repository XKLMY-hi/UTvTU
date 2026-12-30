using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core.Util;
using UTvTU.Next;
using Xunit;

namespace OpenUtau.Test.App;

public sealed partial class StudioHomeTests {
    [AvaloniaFact]
    public async Task WorkspaceMotionKeepsHomeBehindSettingsAndCancelsObsoleteCleanup() {
        Preferences.Default.ReduceMotion = false;
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1200, Height = 760 };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        static async Task Settle(Control view) {
            for (int i = 0; i < 40 && view.RenderTransform != null; ++i) await Task.Delay(20);
            Assert.Null(view.RenderTransform);
            Assert.Equal(1, view.Opacity);
        }
        try {
            window.ShowStudioHome(initial: true, catalog: Task.FromResult(Array.Empty<RecentProject>()));
            window.Show();
            Layout();
            var home = Assert.IsType<StudioHome>(window.Home);
            var prefs = window.PreferencesHost;
            var button = home.Settings;
            var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Layout();
            var model = Assert.IsType<PreferencesViewModel>(prefs.DataContext);
            Assert.True(prefs.IsVisible && window.StudioHomeHost.IsVisible);
            Assert.False(window.StudioHomeHost.IsHitTestVisible);
            Assert.IsType<MatrixTransform>(prefs.RenderTransform);
            await Settle(prefs);
            Assert.False(window.StudioHomeHost.IsVisible);
            window.HidePreferences();
            Assert.True(window.StudioHomeHost.IsHitTestVisible);
            Assert.False(prefs.IsHitTestVisible);
            Assert.IsType<MatrixTransform>(prefs.RenderTransform);
            window.ShowPreferences();
            await Settle(prefs);
            Assert.True(prefs.IsVisible && prefs.IsHitTestVisible);
            Assert.Same(model, prefs.DataContext);
            Assert.False(model.IsDisposed);
            window.HidePreferences();
            await Settle(prefs);
            Assert.True(model.IsDisposed);
            Assert.Same(home, window.Home);
            Assert.False(prefs.IsVisible);
            Preferences.Default.ReduceMotion = true;
            window.ShowResourceCenter(false);
            Assert.Null(window.ToolWorkspaceHost.RenderTransform);
            window.HideToolWorkspace();
            Assert.False(window.ToolWorkspaceHost.IsVisible);
            window.ExitStudioHome();
            Assert.Null(window.Home);
            Assert.Null(window.StudioHomeHost.Content);
        } finally { CloseTestShell(window); }
    }

    [AvaloniaFact]
    public async Task WorkspaceMotionReopeningHomeAndVoicePickerProtectsTheNewSession() {
        Preferences.Default.ReduceMotion = false;
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false);
        var recents = Task.FromResult(Array.Empty<RecentProject>());
        try {
            window.Show();
            window.ShowStudioHome(catalog: recents);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var home = Assert.IsType<StudioHome>(window.Home);
            Click(home.Vocal);
            Assert.True(home.VoiceColumn.IsVisible);
            Assert.True(home.DismissTransient());
            Click(home.Vocal);
            var picker = home.Picker.DataContext;
            Assert.NotNull(picker);
            await Task.Delay(550);
            Assert.Same(picker, home.Picker.DataContext);
            Assert.True(home.VoiceColumn.IsHitTestVisible);
            Assert.True(home.DismissTransient());
            window.ExitStudioHome();
            Assert.Null(window.Home);
            window.ShowStudioHome(catalog: recents);
            var next = Assert.IsType<StudioHome>(window.Home);
            Assert.NotSame(home, next);
            Assert.Null(home.Picker.DataContext);
            await Task.Delay(550);
            Assert.Same(next, window.Home);
            Assert.True(window.StudioHomeHost.IsHitTestVisible);
        } finally { CloseTestShell(window); }
    }
}
