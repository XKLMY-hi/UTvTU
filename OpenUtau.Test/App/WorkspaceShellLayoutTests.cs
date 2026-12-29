using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App;
using OpenUtau.App.Controls;
using Xunit;

namespace OpenUtau.Test.App {
    /// <summary>
    /// Measures the actual shell XML hierarchy with its compiled local styles and real Avalonia
    /// controls. MainWindow itself starts update checks and timers, so this fixture excludes the
    /// document workspace, event handlers, flyouts and VM bindings. Readouts use representative
    /// values; this verifies shell geometry, not document/navigation behavior or pixel rendering.
    /// </summary>
    [Collection("Theme")]
    public class WorkspaceShellLayoutTests {
        static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        static XElement Source() => XDocument.Load(System.IO.Path.Combine(
            AppContext.BaseDirectory, "Views", "MainWindow.axaml")).Root!;
        static XElement Named(XElement root, string name) => root.DescendantsAndSelf()
            .Single(e => (string?)e.Attribute(Xaml + "Name") == name);

        internal sealed class Fixture : IDisposable {
            public readonly Window Window;
            public readonly Grid Shell;
            public readonly List<Avalonia.Controls.Shapes.Path> Artwork = new();
            public readonly Dictionary<string, Control> NamedControls = new();

            public Fixture(double width, double height, ThemeVariant theme) {
                var source = Source();
                var main = Named(source, "MainGrid");
                Shell = new Grid { RowDefinitions = new RowDefinitions((string)main.Attribute("RowDefinitions")!) };
                foreach (var name in new[] { "ShellHeaderRow", "ShellStatusRow" }) {
                    Shell.Children.Add(Build(Named(source, name)));
                }
                // Include the real bottom strip in the remaining shell row. Editor
                // geometry and input are exercised by the full-window tests.
                var dock = Build(Named(source, "ShellDockBar"));
                dock.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom;
                Grid.SetRow(dock, 1);
                Shell.Children.Add(dock);
                Window = new Window { Width = width, Height = height, Content = Shell, RequestedThemeVariant = theme };
                Window.Styles.Add(new StyleInclude(new Uri("avares://OpenUtau/")) {
                    Source = new Uri("avares://OpenUtau/Styles/WorkspaceShell.axaml"),
                });
                Window.Styles.Add(new StyleInclude(new Uri("avares://OpenUtau/")) {
                    Source = new Uri("avares://OpenUtau/Styles/FrontendShell.axaml"),
                });
                Window.Show();
                Dispatcher.UIThread.RunJobs();
                Window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
            }

            public Control Build(XElement e) {
                Control control = e.Name.LocalName switch {
                    "Grid" => new Grid(),
                    "WorkspaceHeader" => new WorkspaceHeader(),
                    "StackPanel" => new StackPanel(),
                    "Border" => new Border(),
                    "Button" => new Button(),
                    "PlayPauseButton" => new PlayPauseButton(),
                    "ToggleButton" => new Avalonia.Controls.Primitives.ToggleButton(),
                    "TextBlock" => new TextBlock(),
                    "Menu" => new Menu(),
                    "MenuItem" => new MenuItem(),
                    "Viewbox" => new Viewbox(),
                    "Canvas" => new Canvas(),
                    "Path" => new Avalonia.Controls.Shapes.Path(),
                    "Ellipse" => new Avalonia.Controls.Shapes.Ellipse(),
                    "DawIcon" => new DawIcon(),
                    "ViewScaler" => new ViewScaler(),
                    "ProgressBar" => new ProgressBar(),
                    _ => throw new InvalidOperationException($"Unhandled shell element {e.Name}"),
                };
                foreach (var attr in e.Attributes()) {
                    string key = attr.Name.LocalName;
                    string value = attr.Value;
                    if (key == "Name") {
                        control.Name = value;
                        NamedControls.Add(value, control);
                    } else if (key == "Classes") {
                        foreach (var cls in value.Split(' ', StringSplitOptions.RemoveEmptyEntries)) control.Classes.Add(cls);
                    } else if (value.StartsWith("{DynamicResource Md3", StringComparison.Ordinal)) {
                        string resourceKey = value.Substring("{DynamicResource ".Length).TrimEnd('}');
                        var property = AvaloniaPropertyRegistry.Instance.FindRegistered(control.GetType(), key);
                        if (property != null) control[!property] = new DynamicResourceExtension(resourceKey);
                    } else if (!value.StartsWith("{", StringComparison.Ordinal)) {
                        ApplyLiteral(control, key, value);
                    }
                }
                if (control is DawIcon icon && (string?)e.Attribute("Data") is { } geometryText) {
                    // Reparse the actual source under the active geometry provider. Application
                    // assets may have been created before a test scopes the real Skia provider.
                    if (geometryText.StartsWith("{StaticResource ", StringComparison.Ordinal)) {
                        var assets = XDocument.Load(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Icons.axaml"));
                        var key = geometryText.Substring(16).TrimEnd('}');
                        geometryText = assets.Descendants().Single(node => (string?)node.Attribute(Xaml + "Key") == key).Value;
                    }
                    icon.Data = Geometry.Parse(geometryText);
                }
                if (control is Avalonia.Controls.Shapes.Path path && (string?)e.Attribute("Data") is { } pathKey) {
                    var resource = Application.Current!.FindResource(pathKey.Substring(16).TrimEnd('}'));
                    path.Data = Assert.IsAssignableFrom<Geometry>(resource);
                    Artwork.Add(path);
                }
                if (control is TextBlock text) {
                    if (((string?)e.Attribute("Foreground"))?.Contains("$parent[Button]") == true) {
                        text.Bind(TextBlock.ForegroundProperty, new Avalonia.Data.Binding("Foreground") {
                            RelativeSource = new Avalonia.Data.RelativeSource(Avalonia.Data.RelativeSourceMode.FindAncestor) {
                                AncestorType = typeof(Button)
                            }
                        });
                    }
                    var textAttribute = (string?)e.Attribute("Text");
                    text.Text = ResolveText(textAttribute);
                    if (e.Elements().Any(c => c.Name.LocalName == "TextBlock.Text")) {
                        text.Text = e.ToString().Contains("BeatPerBar", StringComparison.Ordinal) ? "12 / 16" : "999.00";
                    }
                }
                if (control is Button button && e.Attribute("Content") is { } contentAttr) button.Content = ResolveText(contentAttr.Value);
                if (control is MenuItem item) item.Header = ResolveText((string?)e.Attribute("Header"));
                // MenuItem instances from VM ItemsSource must never be duplicated into another menu.
                // Only top-level headers participate in closed-menu shell measurement.
                if (control is MenuItem || control is ViewScaler) return control;
                var children = e.Elements().Where(c => !c.Name.LocalName.Contains('.')).Select(Build).ToList();
                if (control is Panel panel) foreach (var child in children) panel.Children.Add(child);
                else if (control is Border border) border.Child = children.SingleOrDefault();
                else if (control is Viewbox viewbox) viewbox.Child = children.SingleOrDefault();
                else if (control is ContentControl content) content.Content = children.SingleOrDefault() ?? content.Content;
                else if (control is ItemsControl items) foreach (var child in children) items.Items.Add(child);
                return control;
            }

            static string ResolveText(string? value) {
                if (value == null) return "";
                if (value.StartsWith("{DynamicResource ", StringComparison.Ordinal)) {
                    var key = value.Substring(17).TrimEnd('}');
                    return ThemeManager.GetString(key);
                }
                if (value.Contains("MusicalPosition", StringComparison.Ordinal)) return "009.01.000";
                if (value.Contains("PlaybackViewModel.Bpm", StringComparison.Ordinal)) return "120.0";
                if (value.Contains("ElapsedTime", StringComparison.Ordinal)) return "00:20.870";
                if (value.Contains("PlayPosTime", StringComparison.Ordinal)) return "99:59.999";
                if (value.Contains("ProgressText", StringComparison.Ordinal)) return "Rendering vocal track 12 of 24";
                if (value.Contains("AppVersion", StringComparison.Ordinal)) return "UTvTU 0.2.0";
                return value.StartsWith("{", StringComparison.Ordinal) ? "" : value;
            }

            static void ApplyLiteral(Control c, string key, string value) {
                double Number() => double.Parse(value, CultureInfo.InvariantCulture);
                switch (key) {
                    case "Width": c.Width = Number(); break;
                    case "Height": c.Height = Number(); break;
                    case "MinWidth": c.MinWidth = Number(); break;
                    case "MinHeight": c.MinHeight = Number(); break;
                    case "MaxWidth": c.MaxWidth = Number(); break;
                    case "Margin": c.Margin = Thickness.Parse(value); break;
                    case "Padding" when c is Border b: b.Padding = Thickness.Parse(value); break;
                    case "Padding" when c is Avalonia.Controls.Primitives.TemplatedControl t: t.Padding = Thickness.Parse(value); break;
                    case "BorderThickness" when c is Border b: b.BorderThickness = Thickness.Parse(value); break;
                    case "CornerRadius" when c is Border b: b.CornerRadius = CornerRadius.Parse(value); break;
                    case "FontSize" when c is TextBlock t: t.FontSize = Number(); break;
                    case "FontFamily" when c is TextBlock t: t.FontFamily = new FontFamily(value); break;
                    case "FontWeight" when c is TextBlock t: t.FontWeight = Enum.Parse<FontWeight>(value); break;
                    case "RowDefinitions" when c is Grid g: g.RowDefinitions = new RowDefinitions(value); break;
                    case "StretchDirection" when c is Viewbox box: box.StretchDirection = Enum.Parse<StretchDirection>(value); break;
                    case "UseLayoutRounding": c.UseLayoutRounding = bool.Parse(value); break;
                    case "ColumnSpacing" when c is Grid grid: grid.ColumnSpacing = Number(); break;
                    case "ColumnDefinitions" when c is Grid g: g.ColumnDefinitions = new ColumnDefinitions(value); break;
                    case "Grid.Row": Grid.SetRow(c, (int)Number()); break;
                    case "Grid.Column": Grid.SetColumn(c, (int)Number()); break;
                    case "Canvas.Left": Canvas.SetLeft(c, Number()); break;
                    case "Canvas.Top": Canvas.SetTop(c, Number()); break;
                    case "Spacing" when c is StackPanel s: s.Spacing = Number(); break;
                    case "Orientation" when c is StackPanel s: s.Orientation = Enum.Parse<Orientation>(value); break;
                    case "HorizontalAlignment": c.HorizontalAlignment = Enum.Parse<HorizontalAlignment>(value); break;
                    case "VerticalAlignment": c.VerticalAlignment = Enum.Parse<VerticalAlignment>(value); break;
                    case "ClipToBounds": c.ClipToBounds = bool.Parse(value); break;
                    case "TextTrimming" when c is TextBlock t: t.TextTrimming = TextTrimming.CharacterEllipsis; break;
                }
            }

            public Rect InShell(Control control) {
                var origin = control.TranslatePoint(default, Shell);
                Assert.True(origin.HasValue, $"{control.Name} must be attached to shell");
                return new Rect(origin!.Value, control.Bounds.Size);
            }
            public void Dispose() => Window.Close();
        }

        [AvaloniaTheory]
        [InlineData(800, 600)]
        [InlineData(960, 600)]
        [InlineData(1200, 800)]
        [InlineData(1440, 900)]
        [InlineData(1800, 900)]
        public void ActualShellRows_ArrangeWithoutControlOverlap(double width, double height) {
            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark }) {
                using var f = new Fixture(width, height, theme);
                var header = f.InShell(f.NamedControls["ShellHeaderRow"]);
                var status = f.InShell(f.NamedControls["ShellStatusRow"]);
                Assert.Equal(112, header.Height);
                Assert.Equal(54, f.NamedControls["TransportSurface"].Bounds.Height);
                Assert.Equal(32, status.Height, 3);
                Assert.Equal(height, status.Bottom, 3);
                var groups = new[] { "TitleCommands", "ScreenTitle", "TransportGroup", "ViewSwitcherGroup", "TopRightCluster", "WorkspaceUtilities" }
                    .Select(n => f.InShell(f.NamedControls[n])).ToArray();
                for (int i = 0; i < groups.Length; i++) {
                    for (int j = i + 1; j < groups.Length; j++) {
                        Assert.False(groups[i].Intersects(groups[j]), $"Header groups overlap: {groups[i]} / {groups[j]}");
                    }
                }
                foreach (var button in f.Shell.GetVisualDescendants().OfType<Button>().Where(b =>
                    b.Classes.Any(cls => cls is "topBtn" or "tpBtn" or "tpPlay" or "viewTab" or "brandBtn"))) {
                    var bounds = f.InShell(button);
                    Assert.InRange(bounds.Left, 0, width);
                    Assert.InRange(bounds.Right, 0, width);
                    var row = button.GetVisualAncestors().OfType<Border>().First(b => b.Name?.StartsWith("Shell", StringComparison.Ordinal) == true);
                    var rowBounds = f.InShell(row);
                    Assert.True(bounds.Top >= rowBounds.Top - 0.5 && bounds.Bottom <= rowBounds.Bottom + 0.5,
                        $"{button.Name}/{string.Join(' ', button.Classes)} overflows its row: {bounds} / {rowBounds}");
                    Assert.True(button.Focusable);
                    int expected = button.Classes.Contains("viewTab") ? 25 : button.Classes.Contains("shellPrimary") ? 34
                        : button.Classes.Contains("topBtn") || button.Classes.Contains("metronome") ? 32 : 36;
                    Assert.Equal(expected, bounds.Height, 3);
                    if (button.Name == "ShellRenderButton") {
                        Assert.True(bounds.Width >= 82);
                        Assert.Equal(new CornerRadius(6), button.CornerRadius);
                        Assert.Equal(default(Thickness), button.BorderThickness);
                        var fill = Assert.IsAssignableFrom<ISolidColorBrush>(button.Background);
                        Assert.Equal(theme == ThemeVariant.Dark ? 220 : 37, fill.Color.R);
                    }
                }
            }
        }

        [AvaloniaFact]
        public void ToolPagesKeepTheSameTitleAndPlaybackRows() {
            using var f = new Fixture(1200, 800, ThemeVariant.Dark);
            var header = (WorkspaceHeader)f.NamedControls["WorkspaceHeader"];
            var title = f.InShell(f.NamedControls["TitleCommands"]);
            var transport = f.InShell(f.NamedControls["TransportGroup"]);
            header.PageMode = true;
            f.NamedControls["ViewSwitcherGroup"].IsVisible = false;
            f.NamedControls["WorkspaceUtilities"].IsVisible = false;
            f.Window.UpdateLayout();
            Assert.Equal(112, header.Bounds.Height);
            Assert.Equal(title, f.InShell(f.NamedControls["TitleCommands"]));
            Assert.Equal(transport, f.InShell(f.NamedControls["TransportGroup"]));
        }

        [AvaloniaFact]
        public void ResizingHeader_KeepsGroupIdentity_AndUsesNextButtons() {
            using var f = new Fixture(1800, 900, ThemeVariant.Dark);
            var header = f.NamedControls["WorkspaceHeader"];
            var transport = f.NamedControls["TransportGroup"];
            var views = f.NamedControls["ViewSwitcherGroup"];
            foreach (int width in new[] { 1800, 800, 1440 }) {
                f.Window.Width = width;
                Dispatcher.UIThread.RunJobs();
                f.Window.UpdateLayout();
                Assert.Equal(112, header.Bounds.Height);
                Assert.True(f.InShell(views).Top >= f.InShell(transport).Bottom);
                Assert.Equal(25, views.Bounds.Height);
                Assert.Equal(35, f.NamedControls["ShellDockBar"].Bounds.Height);
                var clock = f.InShell(f.NamedControls["TimeReadout"]);
                var tempo = f.InShell(f.NamedControls["TempoReadout"]);
                var record = f.InShell(f.NamedControls["TransportRecord"]);
                var play = f.InShell(f.NamedControls["TransportPlay"]);
                Assert.True(record.Width >= 32 && record.Height >= 32);
                Assert.True(play.Right <= record.Left && record.Right <= clock.Left);
                Assert.True(clock.Width >= 120, $"Clock clipped at {width}: {clock}");
                Assert.False(clock.Intersects(tempo));
            }
            var tab = (Button)f.NamedControls["ViewTabPianoRoll"];
            tab.Classes.Add("selected");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new CornerRadius(4), tab.CornerRadius);
            Assert.Equal(66, Assert.IsAssignableFrom<ISolidColorBrush>(tab.Background).Color.R);
            Assert.Equal(Assert.IsAssignableFrom<ISolidColorBrush>(tab.FindResource(tab.ActualThemeVariant, "Next.StudioText")).Color,
                Assert.IsAssignableFrom<ISolidColorBrush>(tab.Foreground).Color);
            var text = tab.GetVisualDescendants().OfType<TextBlock>().Single();
            Assert.Equal(12, text.FontSize);
            Assert.Equal(tab.Foreground, text.Foreground);
            Assert.Equal(new CornerRadius(6), ((Border)f.NamedControls["TransportSurface"]).CornerRadius);
        }

        [AvaloniaFact]
        public void KeyboardFocus_DoesNotExpandButtons_AndDisabledPianoHintHasEnabledParent() {
            using var f = new Fixture(800, 600, ThemeVariant.Dark);
            var save = (Button)f.NamedControls["ShellSaveButton"];
            var before = save.Bounds;
            Assert.True(save.Focus(NavigationMethod.Tab));
            Dispatcher.UIThread.RunJobs();
            f.Window.UpdateLayout();
            Assert.True(save.IsFocused);
            Assert.Equal(before, save.Bounds);
            var pianoXml = Named(Source(), "ViewTabPianoRoll");
            Assert.Equal("{Binding PianoRollNavigation.CanOpen}", (string?)pianoXml.Attribute("IsEnabled"));
            Assert.Equal("{Binding PianoRollNavigation.Hint}", (string?)pianoXml.Parent!.Attribute("ToolTip.Tip"));
            Assert.Equal("Border", pianoXml.Parent.Name.LocalName);
        }

        [AvaloniaFact]
        public void LibrarySearchAndSelectedSingerUseStudioMetrics() {
            using var f = new Fixture(800, 600, ThemeVariant.Dark);
            var search = new TextBox { Classes = { "studioSearch" } };
            var row = new Border { Classes = { "sideItem", "singer" } };
            var list = new ListBox { Items = { new ListBoxItem { Content = row } }, SelectedIndex = 0 };
            var library = new Border {
                Name = "LibrarySurface", Width = 226,
                Child = new StackPanel { Children = { search, list } }
            };
            Grid.SetRow(library, 1);
            f.Shell.Children.Add(library);
            Dispatcher.UIThread.RunJobs();
            f.Window.UpdateLayout();
            Assert.Equal(32, search.Bounds.Height);
            Assert.Equal(new CornerRadius(7), search.CornerRadius);
            Assert.Equal(43, row.Bounds.Height);
            Assert.Equal(new CornerRadius(6), row.CornerRadius);
            Assert.Equal(f.Window.FindResource(ThemeVariant.Dark, "Next.LibrarySelected"), row.Background);
        }

        [AvaloniaTheory]
        [InlineData(180)]
        [InlineData(199)]
        [InlineData(220)]
        [InlineData(272)]
        public void ActualLibraryTabs_ShareAvailablePanelWidth(double width) {
            using var f = new Fixture(800, 600, ThemeVariant.Dark);
            var tabs = (Grid)f.Build(Named(Source(), "LibraryTabs"));
            var host = new Border { Width = width, Height = 40, Child = tabs };
            f.Shell.Children.Add(host);
            Grid.SetRow(host, 1);
            f.Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            f.Window.UpdateLayout();
            var buttons = tabs.Children.OfType<Button>().ToArray();
            Assert.Equal(4, buttons.Length);
            double next = 0;
            foreach (var button in buttons) {
                double share = (tabs.Bounds.Width - tabs.ColumnSpacing * (buttons.Length - 1)) / buttons.Length;
                Assert.InRange(button.Bounds.Width, Math.Floor(share), Math.Ceiling(share));
                Assert.Equal(30, button.Bounds.Height, 3);
                Assert.Equal(new CornerRadius(6), button.CornerRadius);
                Assert.True(button.Bounds.Left >= next - 0.5);
                Assert.True(button.Bounds.Right <= tabs.Bounds.Width + 0.5, $"tabs {tabs.Bounds}, buttons {string.Join(",", buttons.Select(b => b.Bounds))}");
                next = button.Bounds.Right;
            }
        }
    }
}
