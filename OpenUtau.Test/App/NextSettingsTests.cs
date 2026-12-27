#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core.UTVocal;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.App;

[Collection("WorkspaceSession")]
public sealed class NextSettingsTests {
    static void Settle(Window window) {
        for (int i = 0; i < 3; ++i) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
    }

    [AvaloniaFact]
    public void EngineReportsMissingComponentsSeparatelyAndRespectsManagedFolders() {
        var view = new PreferencesView();
        var window = new Window { Width = 800, Height = 600, Content = view };
        try {
            window.Show();
            var status = new UTVEngineStatus(false, "auto", null, "convert.py");
            view.DisplayRuntime(new(status, UTVRuntimeSource.Environment, @"F:\managed", @"F:\saved"));
            Settle(window);
            Assert.Equal(UTVEngines.Default.DisplayName, view.FindControl<TextBlock>("RuntimeVersion")!.Text);
            Assert.Equal("UTVOCAL_HOME", view.FindControl<TextBlock>("RuntimeSource")!.Text);
            Assert.Equal(ThemeManager.GetString("utvocal.runtime.auto"), view.FindControl<TextBlock>("RuntimeDevice")!.Text);
            Assert.Equal(ThemeManager.GetString("utvocal.runtime.ready"), view.FindControl<TextBlock>("SynthesisStatus")!.Text);
            Assert.Equal(ThemeManager.GetString("utvocal.runtime.convert"), view.FindControl<TextBlock>("ConversionStatus")!.Text);
            Assert.False(view.FindControl<Button>("ChooseRuntime")!.IsEnabled);
            Assert.True(view.FindControl<Button>("ResetRuntime")!.IsVisible);
            Assert.Equal(@"F:\managed", view.FindControl<SelectableTextBlock>("RuntimePath")!.Text);
            view.DisplayRuntime(new(new(false, "cuda", "worker.py", null), UTVRuntimeSource.User, @"F:\saved", @"F:\saved"));
            Settle(window);
            Assert.Equal("CUDA", view.FindControl<TextBlock>("RuntimeDevice")!.Text);
            Assert.Equal(ThemeManager.GetString("utvocal.runtime.render"), view.FindControl<TextBlock>("SynthesisStatus")!.Text);
            Assert.Equal(ThemeManager.GetString("utvocal.runtime.ready"), view.FindControl<TextBlock>("ConversionStatus")!.Text);
            Assert.True(view.FindControl<Button>("ChooseRuntime")!.IsEnabled);
            Assert.Equal("worker.py", view.FindControl<TextBlock>("RuntimeProblem")!.Text);
            view.DisplayRuntime(new(new(true, "cpu", null, null), UTVRuntimeSource.Bundled, @"F:\bundle", null));
            Assert.False(view.FindControl<Button>("ChooseRuntime")!.IsEnabled);
            Assert.False(view.FindControl<Button>("ResetRuntime")!.IsVisible);
            Assert.False(view.FindControl<TextBlock>("RuntimeProblem")!.IsVisible);
        } finally { window.Close(); view.ReleaseSession(); }
    }

    [AvaloniaFact]
    public void PluginShortcutAndSearchReachTheSamePageWithoutLosingPathEdits() {
        var view = new PreferencesView();
        var window = new Window { Width = 800, Height = 440, Content = view };
        try {
            window.Show(); Settle(window);
            var search = view.FindControl<TextBox>("SettingsSearch")!;
            var nav = view.FindControl<Button>("NavPlugins")!;
            var page = view.FindControl<AdaptiveColumns>("PagePlugins")!;
            var path = view.FindControl<TextBox>("NewVstPath")!;
            var categories = view.FindControl<ScrollViewer>("CategoryScroll")!;
            var position = search.TranslatePoint(default, view);
            search.Text = "no-result-fixture"; Settle(window);
            view.ShowEngines(); Settle(window);
            Assert.Empty(search.Text!);
            Assert.True(view.FindControl<Border>("RuntimeSection")!.IsEffectivelyVisible);
            Assert.Equal(ThemeManager.GetString("prefs.next.general"), view.FindControl<TextBlock>("PageHeading")!.Text);
            Assert.False(page.IsVisible);
            view.ShowPlugIns(); Settle(window);
            Assert.True(nav.Classes.Contains("selected"));
            Assert.True(page.IsVisible);
            Assert.False(view.FindControl<AdaptiveColumns>("PageGeneral")!.IsVisible);
            Assert.Equal(ThemeManager.GetString("prefs.next.plugins"), view.FindControl<TextBlock>("PageHeading")!.Text);
            categories.Offset = new Vector(0, 1000); Settle(window);
            Assert.True(categories.Offset.Y > 0);
            Assert.Equal(position, search.TranslatePoint(default, view));
            path.Text = "draft folder";
            view.ShowDefaultPage(); Settle(window);
            view.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F, KeyModifiers = KeyModifiers.Control });
            Assert.True(search.IsFocused);
            search.Text = ThemeManager.GetString("prefs.vst.rescan"); Settle(window);
            Assert.True(page.IsVisible);
            Assert.Equal("draft folder", path.Text);
            search.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            Settle(window);
            Assert.Empty(search.Text!);
            Assert.True(view.FindControl<Button>("NavAudio")!.IsVisible);
        } finally { window.Close(); view.ReleaseSession(); }
    }

    [Fact]
    public void PluginSnapshotReportsBothRolesAndRetainsTheirPaths() {
        var rows = PreferencesViewModel.DescribePlugins(new[] {
            new VstPluginEntry { Uid = "voice", Name = "Keys", Path = @"F:\keys.vst3", Role = VstPluginRole.Instrument, Type = VstPluginType.VST3 },
            new VstPluginEntry { Uid = "delay", Role = VstPluginRole.Effect, Type = VstPluginType.VST3 },
        });
        Assert.Equal(2, rows.Length);
        Assert.Equal(("Keys", "VST3i", @"F:\keys.vst3"), (rows[0].Name, rows[0].Badge, rows[0].Path));
        Assert.Equal(("delay", "VST3"), (rows[1].Name, rows[1].Badge));
    }

    [AvaloniaFact]
    public void PluginDiagnosticsKeepFileNamesSeparateFromAProbeInstallationProblem() {
        var view = new PreferencesView();
        var window = new Window { Width = 800, Height = 480, Content = view };
        try {
            window.Show();
            view.ShowPlugIns();
            Settle(window);
            string path = Path.Combine("Synth", "Keys.vst3");
            var issues = new Dictionary<string, Vst3ScanIssue> { [path] = Vst3ScanIssue.ModuleLoad };
            view.ShowScanIssues(issues, true);
            var area = view.FindControl<StackPanel>("PluginIssues")!;
            var message = view.FindControl<TextBlock>("IssueSummary")!;
            Assert.True(area.IsVisible);
            Assert.Contains("1", message.Text);
            var files = view.FindControl<ItemsControl>("IssueFiles")!;
            var details = new HashSet<string>();
            foreach (var reason in Enum.GetValues<Vst3ScanIssue>()) {
                issues[path] = reason;
                view.ShowScanIssues(issues, true);
                var file = Assert.IsType<PreferencesView.ScanIssueRow>(Assert.Single(files.Items.Cast<object>()));
                Assert.Equal("Keys.vst3", file.Name);
                Assert.Equal(path, file.Path);
                Assert.False(string.IsNullOrWhiteSpace(file.Detail));
                Assert.DoesNotContain("prefs.next.", file.Detail);
                Assert.True(details.Add(file.Detail));
            }
            Settle(window);
            var labels = files.GetVisualDescendants().OfType<TextBlock>()
                .Where(label => label.IsEffectivelyVisible && label.Bounds.Width > 0 && label.Bounds.Height > 0)
                .Select(label => label.Text).ToArray();
            Assert.Contains("Keys.vst3", labels);
            Assert.Contains(ThemeManager.GetString("prefs.next.probe.TooLarge"), labels);
            view.ShowScanIssues(issues, false);
            Assert.True(area.IsVisible);
            Assert.Contains("vst_probe.exe", message.Text);
            Assert.Empty(files.Items.Cast<object>());
            issues.Clear();
            view.ShowScanIssues(issues, true);
            Assert.False(area.IsVisible);
        } finally { window.Close(); view.ReleaseSession(); }
    }

    [AvaloniaFact]
    public async Task ScanningUsesTheLibraryAndDoesNotRestartWhenSettingsClose() {
        using var release = new ManualResetEventSlim();
        int runs = 0;
        using var browser = new PluginBrowserViewModel(() => Array.Empty<VstPluginInfo>(), () => {
            Interlocked.Increment(ref runs);
            release.Wait(TimeSpan.FromSeconds(8));
        });
        var view = new PreferencesView();
        var window = new Window { Width = 800, Height = 600, Content = view };
        try {
            window.Show();
            view.ShowPlugIns();
            view.ObserveBrowser(browser);
            var rescan = view.FindControl<Button>("RefreshPlugins")!;
            Assert.True(rescan.IsEnabled);
            var task = browser.RescanInBackgroundAsync();
            Assert.Same(task, browser.RescanInBackgroundAsync());
            Assert.False(rescan.IsEnabled);
            Assert.False(view.FindControl<Border>("VstSettingsSection")!.IsEnabled);
            Assert.Equal(ThemeManager.GetString("sidebar.effects.scanning"), view.FindControl<TextBlock>("PluginCount")!.Text);
            view.ReleaseSession();
            release.Set();
            await task;
            Assert.Equal(1, runs);
            view.ObserveBrowser(browser);
            Assert.True(rescan.IsEnabled);
            Assert.True(view.FindControl<Border>("VstSettingsSection")!.IsEnabled);
        } finally { release.Set(); window.Close(); view.ReleaseSession(); }
    }

    [AvaloniaFact]
    public void LongLocalizedRenderLabelLeavesTheTransportReadableAtMinimumWidth() {
        using var f = new WorkspaceShellLayoutTests.Fixture(1440, 700, ThemeVariant.Dark);
        var render = (Button)f.NamedControls["ShellRenderButton"];
        var label = render.GetVisualDescendants().OfType<TextBlock>().Single();
        label.Text = new string('W', 32);
        foreach (var width in new[] { 800, 1440, 800 }) {
            f.Window.Width = width; Settle(f.Window);
            var time = f.InShell(f.NamedControls["TimeReadout"]);
            var tempo = f.InShell(f.NamedControls["TempoReadout"]);
            var transport = f.InShell(f.NamedControls["TransportGroup"]);
            Assert.True(time.Width >= 120, $"Clock clipped at {width}: {time}");
            Assert.False(time.Intersects(tempo));
            Assert.False(transport.Intersects(f.InShell(f.NamedControls["TopRightCluster"])));
            Assert.Equal(width == 800, f.NamedControls["WorkspaceHeader"].Classes.Contains("compact"));
            Assert.Same(label, render.GetVisualDescendants().OfType<TextBlock>().Single());
        }
    }
}
