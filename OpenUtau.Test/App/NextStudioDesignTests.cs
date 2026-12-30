#nullable enable
using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.Views;
using OpenUtau.Theming;
using UTvTU.Next.Theming;
using Xunit;

namespace OpenUtau.Test.App;

[Collection("Theme")]
public sealed class NextStudioDesignTests {
    static double Luminance(IBrush? brush) {
        var color = Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;
        static double Convert(byte c) => c <= 10 ? c / 3294.6 : Math.Pow((c / 255d + .055) / 1.055, 2.4);
        return .2126 * Convert(color.R) + .7152 * Convert(color.G) + .0722 * Convert(color.B);
    }

    static void AssertLegible(IBrush? ink, IBrush? surface) {
        var (a, b) = (Luminance(ink), Luminance(surface));
        Assert.True((Math.Max(a, b) + .05) / (Math.Min(a, b) + .05) >= 4.5, $"{ink} on {surface}");
    }

    [AvaloniaFact]
    public void SettingsIconsAreSquareFocusTargetsWithNamesAndTooltipsInBothThemes() {
        var view = new PreferencesView();
        var window = new Window { Width = 800, Height = 512, Content = view };
        try {
            window.Show();
            foreach (var mode in new[] { ThemeVariant.Light, ThemeVariant.Dark }) {
                window.RequestedThemeVariant = mode;
                view.ShowPlugIns();
                view.VstPathsDetails.IsExpanded = true;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var browse = view.VstPathsDetails.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.Classes.Contains("icon"));
                Assert.Equal(new Size(34, 34), browse.Bounds.Size);
                Assert.True(browse.Focusable);
                Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(browse)));
                Assert.Equal(AutomationProperties.GetName(browse), ToolTip.GetTip(browse));
                Assert.NotNull(browse.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single().Data);
                Assert.True(browse.TranslatePoint(new Point(browse.Bounds.Width, 0), view)!.Value.X <= 800);
            }
        } finally { window.Close(); view.ReleaseSession(); }
    }

    [AvaloniaFact]
    public void RichActionContentAndDialogLabelsShareMetricsInBothModes() {
        var label = new TextBlock { Text = "转制" };
        var action = new Button { Content = new StackPanel { Children = { label } }, Classes = { "nextAction", "primary" } };
        var dialog = new Button { Content = "保存", Classes = { "dialogAction", "primary" } };
        var alternate = new Button { Content = "预览", Classes = { "nextAction" } };
        var small = new Button { Content = "编辑", Classes = { "nextAction", "compact", "quiet" } };
        var remove = new Button { Content = "移除", Classes = { "nextAction", "danger" } };
        var surface = new WorkspaceToolView {
            Classes = { "refinedTool" },
            Content = new StackPanel { Children = { action, dialog, alternate, small, remove } }
        };
        var window = new Window { Width = 520, Height = 360, Content = surface };
        try {
            WorkspaceTheme.Attach(window, surface);
            window.Show();
            foreach (var mode in new[] { ThemeVariant.Light, ThemeVariant.Dark }) {
                window.RequestedThemeVariant = mode;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.True(label.Bounds.Width > 0);
                Assert.Equal(34, action.Bounds.Height);
                Assert.Equal(88, action.MinWidth);
                Assert.Equal(88, dialog.MinWidth);
                Assert.Equal(64, small.MinWidth);
                Assert.Equal(13, action.FontSize);
                Assert.Equal(12, small.FontSize);
                Assert.Equal(dialog.Bounds.Height, action.Bounds.Height);
                Assert.Equal(new CornerRadius(6), action.CornerRadius);
                Assert.Equal(28, small.Bounds.Height);
                Assert.Equal(12, small.FontSize);
                Assert.Equal(action.Brush(NextColor.StudioAction), action.Background);
                Assert.Equal(dialog.Background, action.Background);
                Assert.Equal(action.Foreground, label.Foreground);
                AssertLegible(label.Foreground, action.Background);
                AssertLegible(alternate.Foreground, alternate.Background);
                AssertLegible(remove.Foreground, remove.Background);
                Assert.Equal(action.Brush(NextColor.Warning), surface.Resources["md3.error"]);
                Assert.Equal(action.Brush(NextColor.StudioTool), surface.Resources["md3.tertiary-container"]);
                Assert.False(window.Resources.ContainsKey("md3.error"));
            }
        } finally { window.Close(); }
    }

    [AvaloniaFact]
    public void TypographyAndSemanticBrushesReactToThemeChanges() {
        var samples = new[] { "nextTitle", "nextHeading", "nextBody", "nextHint" }
            .Select(role => new TextBlock { Classes = { role }, Text = role }).ToArray();
        var content = new StackPanel();
        foreach (var label in samples) content.Children.Add(label);
        var window = new Window { Content = content };
        try {
            window.Show();
            foreach (var mode in new[] { ThemeVariant.Dark, ThemeVariant.Light }) {
                window.RequestedThemeVariant = mode;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(new[] { 18d, 14, 13, 12 }, samples.Select(s => s.FontSize));
                foreach (var sample in samples) {
                    AssertLegible(sample.Foreground, window.Brush(NextColor.StudioPanel));
                }
                Assert.Equal(window.Brush(NextColor.StudioMuted), samples[^1].Foreground);
            }
        } finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(380, 300)]
    [InlineData(640, 540)]
    public void EditorToolsKeepTheirActionsVisibleAndInputsReadable(int width, int height) {
        foreach (var tool in new WorkspaceToolView[] {
            new LyricsDialog(), new LyricsReplaceDialog(), new PasteParamDialog(), new TimeSignatureDialog(),
            new VoiceColorMappingDialog(), new TypeInDialog(), new SliderDialog("Tempo", 137, 20, 300, 1)
        }) {
            tool.Width = tool.Height = double.NaN;
            var window = new Window { Content = tool, Width = width, Height = height };
            try {
                WorkspaceTheme.Attach(window, tool);
                window.Show();
                foreach (var mode in new[] { ThemeVariant.Light, ThemeVariant.Dark }) {
                    window.RequestedThemeVariant = mode;
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    var descendants = tool.GetVisualDescendants().ToList();
                    var apply = descendants.OfType<Button>().Single(b => b.Classes.Contains("primary") && b.Classes.Contains("dialogAction"));
                    var point = apply.TranslatePoint(default, window)!.Value;
                    Assert.InRange(point.Y, 0, window.Bounds.Height - apply.Bounds.Height + .5);
                    Assert.InRange(point.X, 0, window.Bounds.Width - apply.Bounds.Width + .5);
                    foreach (var field in descendants.OfType<TextBox>().Where(b => b.IsEffectivelyVisible)) {
                        Assert.Equal(tool.Brush(NextColor.Insert), field.Background);
                        AssertLegible(field.Foreground, field.Background);
                        AssertLegible(field.SelectionForegroundBrush, field.SelectionBrush);
                    }
                }
                if (tool is SliderDialog) {
                    Assert.Equal(137, tool.FindControl<Slider>("Slider")!.Value);
                }
            } finally { window.Close(); }
        }
    }
}
