using System;
using System.Linq;
using System.IO;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Headless;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using UTvTU.Next;
using OpenUtau.App;
using Xunit;

namespace OpenUtau.Test.App;

[Collection("Theme")]
public class NextLaunchTests {
    [AvaloniaFact]
    public void CreateProjectKeepsCreditsOptionalAndRejectsEmptyNames() {
        var dialog = new OpenUtau.App.Views.CreateProjectDialog();
        var host = new Window { Content = dialog, Width = 760, Height = 680 };
        try {
            host.Show();
            var confirm = dialog.FindControl<Button>("Confirm")!;
            Assert.False(confirm.IsEnabled);
            dialog.FindControl<TextBox>("ProjectName")!.Text = "  雨后的房间  ";
            dialog.FindControl<TextBox>("Author")!.Text = " 作 者 ";
            dialog.FindControl<CheckBox>("ByRole")!.IsChecked = true;
            dialog.FindControl<TextBox>("Composer")!.Text = "Composer";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("雨", dialog.FindControl<TextBlock>("Initial")!.Text);
            Assert.True(confirm.IsEnabled);
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("雨后的房间", dialog.Result!.Value.Name);
            Assert.Equal("作 者", dialog.Result.Value.Album.author);
            Assert.Equal("Composer", dialog.Result.Value.Album.composer);
        } finally { host.Close(); }
    }

    [AvaloniaFact]
    public async System.Threading.Tasks.Task DismissCreationLeavesLaunchWindowOpen() {
        var launch = new WorkspaceLaunchWindow();
        var dialog = new OpenUtau.App.Views.CreateProjectDialog();
        try {
            launch.Show();
            var task = dialog.ShowDialog(launch);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(launch, dialog.WindowHost);
            Assert.True(dialog.IsAttachedToVisualTree());
            Assert.False(launch.Welcome.IsEnabled);
            dialog.Close();
            await task;
            Assert.Null(dialog.Result);
            Assert.True(launch.IsVisible);
        } finally { dialog.Close(); launch.Close(); }
    }

    [AvaloniaFact]
    public void SleeveCaptionUsesTemplateContrastAndDamagedImageFallsBackToInitial() {
        foreach (int template in new[] { 0, 1 }) {
            var card = new AlbumSleeve("file.utv", () => { }, true, ("Music", template, "invalid"));
            var host = new Window { Content = card };
            try {
                host.Show();
                var labels = card.GetVisualDescendants().OfType<TextBlock>().ToArray();
                Assert.Contains(labels, t => t.IsVisible && t.Text == "M" && t.FontSize == 150);
                Assert.Equal(AlbumColors.Ink(template), labels.Single(t => t.Text == "Music").Foreground);
            } finally { host.Close(); }
        }
    }

    [Fact]
    public void UploadedCoverIsAnIndependentSquareJpeg() {
        var source = Path.GetTempFileName();
        byte[] cover;
        try {
            using var bitmap = new SkiaSharp.SKBitmap(300, 120);
            bitmap.Erase(SkiaSharp.SKColors.Green);
            using var data = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(source, data.ToArray());
            cover = OpenUtau.App.Views.CreateProjectDialog.MakeCover(source);
        } finally { File.Delete(source); }
        using var image = SkiaSharp.SKBitmap.Decode(cover);
        Assert.Equal(512, image.Width);
        Assert.Equal(512, image.Height);
        Assert.True(image.GetPixel(32, 32).Green > 100);
    }

    [AvaloniaFact]
    public async System.Threading.Tasks.Task TokenStaysAtItsOwnSizeUntilWelcomeHasRendered() {
        var token = new LaunchWindow();
        var welcome = new LaunchWindow();
        try {
            token.Show();
            double progress = 0;
            foreach (int i in new[] { 0, 1, 2, 3 }) {
                token.SetStage(i, "stage " + i);
                Assert.True(token.Progress.Width > progress);
                progress = token.Progress.Width;
            }
            welcome.Present(new StartPage(Array.Empty<RecentProject>(), "NEXT", null, k => k,
                () => { }, () => { }, _ => { }, () => { }, _ => { }, () => { }), false, token);
            Assert.False(welcome.IsVisible);
            Assert.False(welcome.Loading.IsVisible);
            Assert.True(welcome.Welcome.IsVisible);
            Assert.True(welcome.Width > token.Width);
            welcome.Show();
            NextStartup.RetireAfterFirstFrame(token, welcome);
            Assert.True(token.IsVisible);
            Assert.Equal(new CornerRadius(25), token.Surface.CornerRadius);
            Assert.Equal(444, token.Surface.Bounds.Width);
            Assert.Equal(175, token.Surface.Bounds.Height);
            for (int i = 0; i < 40 && token.IsVisible; i++) {
                await System.Threading.Tasks.Task.Delay(25);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
            }
            Assert.False(token.IsVisible);
            Assert.True(welcome.IsVisible);
            Assert.NotEmpty(welcome.Albums.Children);
        } finally {
            welcome.Close();
            if (token.IsVisible) token.Close();
        }
    }

    [AvaloniaFact]
    public async System.Threading.Tasks.Task AnimatedWindowReachesTheSameFinalLayout() {
        var window = new LaunchWindow();
        try {
            window.Show();
            window.Present(new StartPage(Array.Empty<RecentProject>(), "NEXT", null, k => k,
                () => { }, () => { }, _ => { }, () => { }, _ => { }, () => { }), false);
            Assert.False(window.Loading.IsVisible);
            Assert.True(window.Welcome.IsVisible);
            for (int i = 0; i < 60 && window.Albums.Dealing; ++i) {
                await System.Threading.Tasks.Task.Delay(40);
                Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
            }
            Assert.False(window.Albums.Dealing);
            Assert.Equal(1200, window.Width);
            Assert.InRange(window.Albums.Children.Count, 3, 5);
            Assert.True(window.TitleBar.IsVisible);
            Assert.True(window.Welcome.IsVisible);
            Assert.Equal(1, window.Footer.Opacity);
        } finally { window.Close(); }
    }

    [AvaloniaFact]
    public void ResizeReflowsWithoutScalingActionsOrCoveringControls() {
        var window = new LaunchWindow();
        try {
            window.Show();
            Assert.False(window.CanResize);
            var projects = Enumerable.Range(0, 10).Select(i => new RecentProject($"Part{i}", $"C:/Part{i}", "12:00")).ToArray();
            int created = 0;
            window.Present(new StartPage(projects, "NEXT", "recovery.utv", k => k,
                () => created++, () => { }, _ => throw new Exception("Unexpected project selection"), () => { }, _ => { }, () => { }), true);
            Assert.True(window.CanResize);
            Assert.Equal(8, window.Edges.Children.Count);
            foreach (var (w, h) in new[] { (1200, 750), (480, 540), (810, 560), (1440, 900) }) {
                window.Width = w;
                window.Height = h;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                var browser = window.Browser;
                Assert.Equal(window.Surface.Bounds.Width < 808 ? 1 : 0, Grid.GetRow(browser));
                Assert.Equal(50, browser.Primary.Children[0].Bounds.Height);
                Assert.True(browser.Scroller.Bounds.Height >= 45);
                Assert.True(browser.Bounds.Bottom <= window.Body.Bounds.Height + 1);
                Assert.False(browser.Bounds.Intersects(window.Albums.Bounds));
                Assert.True(browser.Primary.Children[0].Bounds.Width >= 120);
                Assert.True(window.Edges.IsVisible);
                Assert.True(window.Frame.BoxShadow.Count > 0);
                double width = window.Surface.Bounds.Width, height = window.Surface.Bounds.Height;
                var grips = new[] {
                    new Point(12, 12), new Point(width / 2, 4), new Point(width - 12, 12),
                    new Point(4, height / 2), new Point(width - 4, height / 2),
                    new Point(12, height - 12), new Point(width / 2, height - 4), new Point(width - 12, height - 12)
                };
                for (int i = 0; i < grips.Length; i++) {
                    grips[i] = window.Surface.TranslatePoint(grips[i], window)!.Value;
                    window.MouseMove(grips[i]);
                    var grip = window.Edges.Children[i];
                    var actual = window.InputHitTest(grips[i]);
                    Assert.True(actual == grip, $"window {window.ClientSize}, edge {i} bounds {grip.Bounds}, pointer {grips[i]}, hit {actual}");
                }
                var newButton = browser.Primary.Children[0];
                var center = newButton.TranslatePoint(new Point(newButton.Bounds.Width / 2, 25), window)!.Value;
                window.MouseMove(center);
                var hit = Assert.IsAssignableFrom<Visual>(window.InputHitTest(center));
                Assert.True(hit == newButton || hit.GetVisualAncestors().Contains(newButton), $"window {w}x{h}, {center}, {hit}, {string.Join(",", hit.GetVisualAncestors().OfType<Control>().Select(c => c.Name ?? c.GetType().Name))}");
                int previous = created;
                window.MouseDown(center, MouseButton.Left);
                window.MouseUp(center, MouseButton.Left);
                Assert.Equal(previous + 1, created);
            }
        } finally { window.Close(); }
    }

    [Fact]
    public void DemoIsEditableAndIndependent() {
        var first = NextStartup.CreateDemo();
        var second = NextStartup.CreateDemo();
        Assert.NotSame(first, second);
        Assert.False(first.Saved);
        Assert.Empty(first.FilePath);
        Assert.Equal("UTvTU", first.name);
        Assert.Equal(16, Assert.IsType<OpenUtau.Core.Ustx.UVoicePart>(Assert.Single(first.parts)).notes.Count);
    }

    [AvaloniaFact]
    public void LaunchPaletteTracksThemeAcrossLoadingAndWelcome() {
        var window = new LaunchWindow { RequestedThemeVariant = ThemeVariant.Light };
        try {
            window.Show();
            static byte Red(IBrush brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color.R;
            Assert.True(Red(window.Surface.Background) > 180);
            Assert.True(Red(window.Symbol.Fill) < 60);
            window.RequestedThemeVariant = ThemeVariant.Dark;
            window.Present(new StartPage(Array.Empty<RecentProject>(), "NEXT", null, k => k,
                () => { }, () => { }, _ => { }, () => { }, _ => { }, () => { }), true);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(Red(window.Surface.Background) < 60);
            Assert.True(Red(window.Symbol.Fill) > 180);
            var primary = Assert.IsType<Button>(window.Browser.Primary.Children[0]);
            Assert.Equal(default(Thickness), primary.BorderThickness);
            Assert.Equal(new CornerRadius(13), primary.CornerRadius);
            Assert.Equal(new CornerRadius(10), window.Browser.SearchBox.CornerRadius);
            Assert.Equal(default(Thickness), window.Browser.SearchBox.BorderThickness);
            var panel = primary.GetVisualDescendants().OfType<Border>().First(b => b.Name == "Panel");
            Assert.Equal(0, panel.BoxShadow.Count);
            Assert.Equal(221, Red(panel.Background));
            var text = primary.GetVisualDescendants().OfType<TextBlock>().Single();
            Assert.Equal(17, Red(text.Foreground));
            var point = primary.TranslatePoint(new Point(20, 20), window)!.Value;
            window.MouseMove(point);
            Assert.Equal(238, Red(panel.Background));
            window.MouseDown(point, MouseButton.Left);
            Assert.Equal(197, Red(panel.Background));
            window.MouseUp(point, MouseButton.Left);
            window.MouseMove(new Point(0, 0));
            window.RequestedThemeVariant = ThemeVariant.Light;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(37, Red(panel.Background));
            Assert.Equal(250, Red(text.Foreground));
            Assert.True(Red(window.Browser.StartTitle.Foreground) < 60);
        } finally {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void NoRecentsShowsOneActionableDemoAndInertBacks() {
        var window = new LaunchWindow();
        try {
            window.Show();
            int demos = 0;
            window.Present(new StartPage(Array.Empty<RecentProject>(), "NEXT", null, k => k,
                () => { }, () => { }, _ => throw new Exception(), () => { }, _ => { }, () => demos++), true);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var top = Assert.Single(window.Albums.Children.Where(c => c.IsHitTestVisible));
            Assert.Equal(window.Albums.Children.Max(c => c.ZIndex), top.ZIndex);
            var button = top.GetVisualDescendants().OfType<Button>().Single();
            Assert.Equal(new CornerRadius(0), button.CornerRadius);
            Assert.Equal(300, button.Bounds.Width);
            Assert.Equal(300, button.Bounds.Height);
            var card = Assert.IsType<AlbumSleeve>(top);
            Point At(double x) => card.TranslatePoint(new Point(x, 168), window)!.Value;
            window.MouseMove(At(166));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Equal(100, card.Extension);
            window.MouseMove(At(350));
            Assert.Equal(100, card.Extension);
            window.MouseMove(new Point(12, 12));
            Assert.Equal(0, card.Extension);
            window.MouseMove(At(166));
            window.MouseDown(At(166), MouseButton.Left);
            window.MouseUp(At(166), MouseButton.Left);
            Assert.Equal(1, demos);
            Assert.False(window.Browser.SearchButton.IsVisible);
            Assert.False(window.Browser.Scroller.IsVisible);
            Assert.True(window.Browser.DemoSlot.IsVisible);
            Assert.IsType<Button>(window.Browser.DemoSlot.Content).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(2, demos);
        } finally { window.Close(); }
    }

    [AvaloniaFact]
    public void StagesAndReducedMotionSupportRecoveryAndRecentProjects() {
        var window = new LaunchWindow();
        try {
            window.Show();
            foreach (int i in new[] { 0, 1, 2 }) window.SetStage(i, "Stage " + i);
            Assert.Equal("Stage 2", window.Status.Text);
            string action = "";
            var projects = Enumerable.Range(0, 6).Select(i => new RecentProject(
                $"Song{i}.utv", $"F:/Song{i}.utv", "14:32")).ToArray();
            window.Present(new StartPage(projects, "NEXT", "backup.utv", k => k,
                () => action = "new", () => action = "open", path => action = path, () => action = "more", _ => action = "drop", () => action = "demo"), true);
            void Settle() {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }
            Settle();
            Assert.False(window.Loading.IsVisible);
            Assert.True(window.Welcome.IsVisible);
            Assert.Equal(6, window.Browser.Rows.Children.Count);
            Assert.Equal(1200, window.Width);
            Assert.Equal(750, window.Height);
            void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Click(window.Albums.Children[0].GetVisualDescendants().OfType<Button>().Single());
            Assert.Equal("F:/Song0.utv", action);
            Click(window.Albums.Children[1].GetVisualDescendants().OfType<Button>().Single());
            Assert.Equal("F:/Song1.utv", action);
            var primary = window.Browser.Primary.Children.Cast<Button>().ToArray();
            Assert.Equal(2, primary.Length);
            Assert.Equal(50, primary[0].Bounds.Height);
            Click(primary[0]);
            Assert.Equal("new", action);
            Click(primary[1]);
            Assert.Equal("open", action);
            Click(Assert.IsType<Button>(window.Browser.RestoreSlot.Content));
            Assert.Equal("backup.utv", action);
            Click(window.Browser.SearchButton);
            Assert.True(window.Browser.SearchBox.IsVisible);
            window.Browser.SearchBox.Text = "song4";
            Settle();
            var row = Assert.Single(window.Browser.Rows.Children);
            Assert.Equal(65, row.Bounds.Height);
            var tile = Assert.IsType<Border>(row);
            Assert.Equal(new CornerRadius(15), tile.CornerRadius);
            Assert.Equal(default(Thickness), tile.BorderThickness);
            Click(row.GetVisualDescendants().OfType<Button>().Single(b => double.IsNaN(b.Width)));
            Assert.Equal("F:/Song4.utv", action);
        } finally { window.Close(); }
    }
}

[Collection("UtvDesktop")]
public class NextLaunchProjectTests {
    [Fact]
    public void DemoSurvivesSaveAndRecentOrderIgnoresWriteTime() {
        if (!OperatingSystem.IsWindows()) return;
        using var dispatcher = TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var temp = Directory.CreateTempSubdirectory("next-album-");
        var manager = OpenUtau.Core.DocManager.Inst;
        var previous = manager.Project;
        try {
            var demo = NextStartup.CreateDemo();
            demo.album = new OpenUtau.Core.Ustx.ProjectAlbum { template = 2, author = "测试", composer = "A", coverJpeg = "YWJj" };
            demo.ValidateFull();
            manager.ExecuteCmd(new OpenUtau.Core.LoadProjectNotification(demo));
            string path = OpenUtau.Core.Format.UtvProject.CreateCopy(Path.Combine(temp.FullName, "demo"), demo);
            var copy = OpenUtau.Core.Format.UtvProject.OpenCopy(path);
            Assert.Equal("UTvTU", copy.name);
            Assert.Equal("测试", copy.album!.author);
            Assert.Equal("A", copy.album.composer);
            Assert.Equal("YWJj", copy.album.coverJpeg);
            Assert.Equal(("UTvTU", 2, "YWJj"), OpenUtau.Core.Format.UtvProject.ReadAlbum(path, out var stats)!.Value);
            Assert.Equal(new OpenUtau.Core.Format.UtvProject.AlbumStats(1, demo.tempos[0].bpm, 4, 4), stats);
            Assert.Equal(16, Assert.IsType<OpenUtau.Core.Ustx.UVoicePart>(Assert.Single(copy.parts)).notes.Count);
            var other = Path.Combine(temp.FullName, "other.utv");
            File.WriteAllText(other, "");
            File.SetLastWriteTime(other, DateTime.Now.AddHours(1));
            Assert.Equal(new[] { path, other }, NextStartup.AvailableProjects(new[] {
                Path.Combine(temp.FullName, "missing.utv"), path, other, path }));
        } finally {
            manager.ExecuteCmd(new OpenUtau.Core.LoadProjectNotification(previous));
            temp.Delete(true);
        }
    }
}
