using System;
using System.Linq;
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
    public async System.Threading.Tasks.Task AnimatedWindowReachesTheSameFinalLayout() {
        var window = new LaunchWindow();
        try {
            window.Show();
            window.Present(new StartPage(Array.Empty<RecentProject>(), "NEXT", null, k => k,
                () => { }, () => { }, _ => { }, () => { }, _ => { }, () => { }), false);
            Assert.False(window.Loading.IsVisible);
            Assert.True(window.Actions.IsVisible);
            for (int i = 0; i < 60 && window.Dealing; ++i) {
                await System.Threading.Tasks.Task.Delay(40);
                Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
            }
            Assert.False(window.Dealing);
            Assert.Equal(1200, window.Stage.Width);
            Assert.InRange(window.Albums.Children.Count, 3, 5);
            Assert.True(window.TitleBar.IsVisible);
            Assert.True(window.Actions.IsVisible);
            Assert.Equal(1, window.Footer.Opacity);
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
            Assert.Equal(300, button.Bounds.Width);
            Assert.Equal(300, button.Bounds.Height);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, demos);
            Assert.DoesNotContain(window.Rows.GetVisualDescendants(), c => c is Button);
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
            Assert.True(window.Actions.IsVisible);
            Assert.Equal(6, window.Rows.Children.Count);
            Assert.Equal(1200, window.Stage.Width);
            Assert.Equal(750, window.Stage.Height);
            var buttons = window.Actions.GetVisualDescendants().OfType<Button>().ToArray();
            void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Click(window.Albums.Children[0].GetVisualDescendants().OfType<Button>().Single());
            Assert.Equal("F:/Song0.utv", action);
            Click(window.Albums.Children[1].GetVisualDescendants().OfType<Button>().Single());
            Assert.Equal("F:/Song1.utv", action);
            var primary = buttons.Where(b => b.Width == 165).OrderBy(Canvas.GetLeft).ToArray();
            Assert.Equal(2, primary.Length);
            Assert.Equal(50, primary[0].Bounds.Height);
            Click(primary[0]);
            Assert.Equal("new", action);
            Click(primary[1]);
            Assert.Equal("open", action);
            Click(buttons.Single(b => b.Width == 208));
            Assert.Equal("backup.utv", action);
            Click(buttons.Single(b => b.Width == 36 && b.Parent == window.Actions));
            Assert.True(window.SearchBox.IsVisible);
            window.SearchBox.Text = "song4";
            Settle();
            var row = Assert.Single(window.Rows.Children);
            Assert.Equal(65, row.Bounds.Height);
            Click(row.GetVisualDescendants().OfType<Button>().Single(b => b.Width == 310));
            Assert.Equal("F:/Song4.utv", action);
        } finally { window.Close(); }
    }
}
