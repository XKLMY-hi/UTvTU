#nullable enable
using System;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App;
using OpenUtau.App.Controls;
using OpenUtau.App.Views;
using UTvTU.Next;
using Xunit;

namespace OpenUtau.Test.App;

[Collection("WorkspaceSession")]
public sealed class HomeLayoutTests {
    static void Settle(Window window) {
        for (int i = 0; i < 3; i++) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
    }

    static Rect Inside(Control child, Window window) {
        Assert.True(child.IsEffectivelyVisible, $"{child.Name} is hidden.");
        var origin = child.TranslatePoint(default, window)!.Value;
        var bounds = new Rect(origin, child.Bounds.Size);
        Assert.True(bounds.Width > 0 && bounds.Height > 0, $"{child.Name} has no space at {window.Bounds.Size}.");
        Assert.True(bounds.Left >= -.5 && bounds.Top >= -.5 &&
                    bounds.Right <= window.Bounds.Width + .5 && bounds.Bottom <= window.Bounds.Height + .5,
                    $"{child.Name} exceeds {window.Bounds.Size} at {bounds}");
        return bounds;
    }

    static void Activate(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void HomePresentationUsesTheCorrectRecordAndSharedActions(bool hasRecent, bool hasSession) {
        using var home = new StudioHome();
        var window = new Window { Width = 1366, Height = 740, Content = home };
        string action = "";
        var recent = new RecentProject("Rain.utv", "D:/Rain.utv", "Today") {
            Album = ("Rain at dusk", 2, ""), Summary = "5 · 98 BPM · 3/4"
        };
        try {
            home.SetSession(hasSession ? "* Current" : null, "NEXT", [], _ => { });
            home.ReturnToProject = () => action = "resume";
            home.ManageSettings = () => action = "settings";
            home.ManageVoices = () => action = "library";
            home.ShowProjects(new StartPage(hasRecent ? [recent] : [], "NEXT", null, ThemeManager.GetString,
                () => action = "new", () => action = "open", path => action = path, () => { }, _ => { }, () => action = "demo"), true);
            window.Show();
            Settle(window);
            Assert.True(home.Open.IsVisible != hasSession);
            Assert.Equal(hasSession, home.Resume.IsVisible);
            Assert.Equal(hasSession ? "* Current" : hasRecent ? "Rain at dusk" : "UTvTU", home.ActiveTitle.Text);
            if (hasRecent && !hasSession) Assert.Equal(recent.Summary, home.AlbumSummary.Text);
            Assert.Equal(3, home.Albums.Children.Count);
            var front = Assert.IsType<AlbumSleeve>(Assert.Single(home.Albums.Children.Where(c => c.IsHitTestVisible)));
            Assert.Equal(99, front.Extension);
            Assert.InRange(home.Albums.JacketSize, 309, 312);
            Assert.Equal(405, home.Vocal.Bounds.Width);
            Assert.Equal(49, home.Vocal.Bounds.Height);
            Assert.Equal(45, home.Instrument.Bounds.Height);
            Assert.Equal(25, home.ActionTitle.FontSize);
            Assert.True(Inside(home.Albums, window).Right < Inside(home.Vocal, window).Left);
            Activate(front.GetVisualDescendants().OfType<Button>().Single());
            Assert.Equal(hasSession ? "resume" : hasRecent ? recent.Path : "demo", action);
            if (!hasSession) {
                Activate(home.Open);
                Assert.Equal("open", action);
            }
            Activate(home.Settings);
            Assert.Equal("settings", action);
            Activate(home.Manage);
            Assert.Equal("library", action);
            window.Width = 800; window.Height = 412;
            Settle(window);
            Assert.Equal(38, home.Vocal.Bounds.Height);
            Assert.Equal(38, home.Instrument.Bounds.Height);
            Assert.Equal(20, home.ActionTitle.FontSize);
            Assert.True(Inside(home.Albums, window).Right < Inside(home.Vocal, window).Left);
            Assert.True(Inside(home.Settings, window).Bottom <= Inside(home.Footer, window).Top);
            Assert.Same(front, home.Albums.Children[0]);
        } finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(800, 412)]
    [InlineData(800, 480)]
    [InlineData(800, 538)]
    [InlineData(1366, 706)]
    [InlineData(1920, 1018)]
    public void AFullCatalogKeepsActionsAndRecoveryVisibleWhileOnlyTheListScrolls(int width, int height) {
        using var home = new StudioHome();
        var window = new Window { Width = width, Height = height, Content = home };
        int engineVisits = 0, pluginVisits = 0;
        home.ManageEngines = () => engineVisits++;
        home.ManagePlugins = () => pluginVisits++;
        try {
            window.Show();
            home.SetSession("* " + new string('W', 100), "UTvTU 2.1", ["Choir.utv"], _ => { });
            home.EngineState.Text = "UTVocal 2.1 · Runtime not configured";
            home.PluginState.Text = "128 VST3 instruments";
            var recent = Enumerable.Range(1, 10).Select(n =>
                new RecentProject($"Project {n}", $@"F:\Studio\Project {n}.utv", "Today")).ToArray();
            home.ShowProjects(new StartPage(recent, "NEXT", @"F:\Studio\recovery.utv", ThemeManager.GetString,
                () => { }, () => { }, _ => { }, () => { }, _ => { }, () => { }), true);
            Settle(window);
            var browser = Assert.Single(home.GetVisualDescendants().OfType<ProjectBrowser>());
            var scroller = browser.FindControl<ScrollViewer>("Scroller")!;
            var restore = Assert.IsType<Button>(browser.FindControl<ContentControl>("RestoreSlot")!.Content);
            var primary = browser.FindControl<Grid>("Primary")!.Children.OfType<Button>().ToArray();
            Assert.Equal(2, primary.Length);
            var buttons = new[] { home.Resume, home.Vocal, home.Instrument, home.Audio, home.EngineSettings,
                home.PluginSettings, home.Templates, home.Demo, restore }.Concat(primary).ToArray();
            foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light }) {
                window.RequestedThemeVariant = theme;
                Settle(window);
                var bounds = buttons.Select(b => Inside(b, window)).ToArray();
                for (int i = 0; i < buttons.Length; ++i) {
                    Assert.True(buttons[i].Focusable);
                    Assert.True(bounds[i].Height >= 28);
                    for (int j = i + 1; j < buttons.Length; ++j)
                        Assert.False(bounds[i].Intersects(bounds[j]), $"{buttons[i].Name} overlaps {buttons[j].Name}.");
                }
                Assert.True(Inside(home.Albums, window).Height > 80);
                Assert.True(Inside(scroller, window).Height >= 65);
                Assert.True(scroller.Extent.Height > scroller.Viewport.Height);
                Assert.True(Inside(home.Footer, window).Top >= bounds.Max(b => b.Bottom));
                foreach (var button in new[] { home.EngineSettings, home.PluginSettings }) {
                    Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(button)));
                    Assert.Equal(home.FindResource(theme, "Next.StudioPanel"), button.Background);
                    Assert.Equal(home.FindResource(theme, "Next.StudioText"), button.Foreground);
                    Activate(button);
                }
                scroller.Offset = new Vector(0, 600);
                Settle(window);
                Assert.True(scroller.Offset.Y > 0);
                Assert.Equal(bounds, buttons.Select(b => Inside(b, window)).ToArray());
                Activate(home.Vocal); Settle(window);
                Inside(home.FindControl<SingerPicker>("Picker")!, window);
                Inside(home.Unassigned, window);
                Assert.True(home.DismissTransient());
                Settle(window);
                Assert.Same(browser, Assert.Single(home.GetVisualDescendants().OfType<ProjectBrowser>()));
                scroller.Offset = default;
            }
            Assert.Equal((2, 2), (engineVisits, pluginVisits));
        } finally { window.Close(); }
    }
}
