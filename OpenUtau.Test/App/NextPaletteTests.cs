using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using OpenUtau.App.ViewModels;
using OpenUtau.Colors;
using OpenUtau.Core;
using UTvTU.Next;
using UTvTU.Next.Theming;
using UTvTU.Next.Controls;
using Avalonia.VisualTree;
using Xunit;

namespace OpenUtau.Test.App;

[Collection("Theme")]
public class NextPaletteTests {
    [AvaloniaFact]
    public void EditorAliasesFollowNextColorsOnlyInsideWorkspace() {
        var editor = new Grid();
        var window = new Window { Content = editor, RequestedThemeVariant = ThemeVariant.Dark };
        try {
            OpenUtau.Theming.WorkspaceTheme.Attach(window, editor);
            window.Show();
            foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light }) {
                window.RequestedThemeVariant = variant;
                window.UpdateLayout();
                Assert.Equal(window.Brush(NextColor.StudioPanel), editor.Resources["md3.surface-container"]);
                Assert.Equal(window.Brush(NextColor.Selection), editor.Resources["md3.primary-container"]);
                Assert.True((bool)editor.Resources["Md3ReducedMotion"]);
                Assert.Equal(TimeSpan.Zero, editor.Resources["Md3MotionEffectsDefault"]);
                Assert.False(window.Resources.ContainsKey("md3.primary-container"));
            }
        } finally {
            window.Close();
        }
    }

    [Fact]
    public void OnlyLegacyDefaultPurpleMigratesToStudioBlue() {
        const uint purple = 0xFF6750A4;
        static uint Read(uint seed, string source, string version) =>
            Newtonsoft.Json.JsonConvert.DeserializeObject<OpenUtau.Core.Util.Preferences.SerializablePreferences>(
                $"{{'ThemeSeed':{seed},'ThemeColorSource':'{source}'{version}}}")!.ThemeSeed;
        Assert.Equal(0xFFAEBFCCu, Read(purple, "Custom", ""));
        Assert.Equal(purple, Read(purple, "Custom", ",'ThemeSeedVersion':1"));
        Assert.Equal(purple, Read(purple, "Windows", ""));
        Assert.Equal(0xFF334455u, Read(0xFF334455, "Custom", ""));
    }

    [AvaloniaFact]
    public void EditorDrawingResolvesNeutralSurfacesAndDistinctClipStates() {
        string original = OpenUtau.App.ThemeManager.IsDarkMode ? "Dark" : "Light";
        try {
            OpenUtau.App.ThemeManager.Apply("Dark");
            Color Resolve(string key) => OpenUtau.App.Controls.ArrangementVisuals.ColorOf("Next." + key, Brushes.Magenta);
            Assert.Equal(Color.Parse("#292929"), Resolve("StudioCanvas"));
            Assert.Equal(Color.Parse("#272727"), Resolve("GridAlt"));
            Assert.Equal(Color.Parse("#C7C7C7"), Resolve("PianoWhite"));
            Assert.Equal(Color.Parse("#222222"), Resolve("PianoBlack"));
            Assert.Equal(Color.Parse("#AEBFCC"), OpenUtau.App.Controls.ArrangementVisuals.For(null, false).Body.Color);
            Assert.Equal(Color.Parse("#BBCDDC"), OpenUtau.App.Controls.ArrangementVisuals.For(null, true).Body.Color);
            Assert.Equal(Color.Parse("#E0EDF5"), Resolve("NoteSelected"));
            OpenUtau.App.ThemeManager.Apply("Light");
            Assert.Equal(Color.Parse("#EFEFEF"), Resolve("StudioCanvas"));
            Assert.NotEqual(Resolve("Selection"), Resolve("ClipSelected"));
        } finally {
            OpenUtau.App.ThemeManager.Apply(original);
        }
    }

    [Fact]
    public void NextDoesNotDependOnLegacyUiOrDocumentSingletons() {
        var references = typeof(LaunchWindow).Assembly.GetReferencedAssemblies().Select(r => r.Name);
        Assert.DoesNotContain(references, name => name is "OpenUtau" or "OpenUtau.Core" or "UTvTU.DawUI" or "SukiUI");
    }

    [AvaloniaFact]
    public void ActionTemplateWorksOutsideLaunchWindow() {
        var action = NextControls.ActionButton("Save", NextControls.Label("Save", 14), 100, 36, () => { },
            kind: ButtonKind.Primary);
        var window = new Window { Content = action, RequestedThemeVariant = ThemeVariant.Dark };
        try {
            window.Show();
            window.UpdateLayout();
            var panel = action.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "Panel");
            Assert.Same(action.Brush(NextColor.Primary), panel.Background);
            window.RequestedThemeVariant = ThemeVariant.Light;
            Assert.Same(action.Brush(NextColor.Primary), panel.Background);
        } finally {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void EveryRoleHasBothVariantsAndAllowsAnOverride() {
        var roles = Enum.GetValues<NextColor>();
        var colors = roles.ToDictionary(r => r.ToString(), _ => "#123456");
        var dict = new ResourceDictionary();
        Assert.Empty(NextPalette.ApplyOverrides(dict, colors));
        foreach (var role in roles) {
            var key = NextPalette.Key(role);
            Assert.IsAssignableFrom<ISolidColorBrush>(dict[key]);
            foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark }) {
                Assert.True(Application.Current!.Resources.TryGetResource(key, variant, out var brush), key);
                Assert.IsAssignableFrom<ISolidColorBrush>(brush);
            }
        }
    }

    [AvaloniaFact]
    public void WindowAndDrawingShareOverridesAndFallback() {
        var yaml = Yaml.DefaultDeserializer.Deserialize<CustomTheme.ThemeYaml>("""
            name: Test
            is_dark_mode: true
            next_colors_v1:
              Surface: '#123456'
              Ink: broken
              IsDarkMode: '#ABABAB'
              999: '#121212'
            """);
        var dict = CustomTheme.BuildPalette(yaml);
        Assert.True((bool)dict["IsDarkMode"]!);
        Assert.False(dict.ContainsKey("Next.999"));
        Assert.False(dict.ContainsKey("Next.Ink"));
        var variant = new ThemeVariant("Test.Next", ThemeVariant.Dark);
        var root = Application.Current!.Resources;
        root.ThemeDictionaries.Add(variant, dict);
        var window = new LaunchWindow { RequestedThemeVariant = variant };
        try {
            window.Show();
            // The loading token has its own paper. The project browser switches to
            // the customizable Surface role when it takes over the same window.
            Assert.True(window.Loading.IsVisible);
            Assert.Equal(Color.Parse("#2D2D2D"), ((ISolidColorBrush)window.Surface.Background!).Color);
            window.RequestedThemeVariant = ThemeVariant.Light;
            Assert.Equal(Color.Parse("#EDEDED"), ((ISolidColorBrush)window.Surface.Background!).Color);
            window.RequestedThemeVariant = variant;
            window.Present(new StartPage(Array.Empty<RecentProject>(), "NEXT", null, k => k,
                () => { }, () => { }, _ => { }, () => { }, _ => { }, () => { }), reduceMotion: true);
            Assert.False(window.Loading.IsVisible);
            Assert.True(window.Welcome.IsVisible);
            Assert.Equal(Color.Parse("#123456"), ((ISolidColorBrush)window.Surface.Background!).Color);
            Assert.Same(window.Surface.Background, window.Brush(NextColor.Surface));
            Assert.Equal(Color.Parse("#F2F2F3"), ((ISolidColorBrush)window.Brush(NextColor.Ink)).Color);
            window.RequestedThemeVariant = ThemeVariant.Light;
            Assert.Equal(Color.Parse("#DFE0E1"), ((ISolidColorBrush)window.Surface.Background!).Color);
        } finally {
            window.Close();
            root.ThemeDictionaries.Remove(variant);
        }
    }

    [AvaloniaFact]
    public void ExistingEditorPreservesOverridesIncludingFutureRoles() {
        var path = Path.GetTempFileName();
        var app = Application.Current!;
        var previous = app.RequestedThemeVariant;
        var resources = app.Resources.ToArray();
        try {
            File.WriteAllText(path, "name: Test\nbackground_color: '#314159'\nnext_colors_v1:\n  FutureRole: '#123456'\n");
            var window = new OpenUtau.App.Views.ThemeEditorWindow(path);
            try {
                window.Show();
                var roles = window.FindControl<ComboBox>("RolePicker")!;
                Assert.Equal(NextColor.Selection, roles.SelectedItem);
                Assert.Single(window.GetVisualDescendants().OfType<ColorPicker>());
                foreach (var role in Enum.GetValues<NextColor>()) {
                    var label = Assert.IsType<TextBlock>(roles.ItemTemplate!.Build(role)).Text;
                    Assert.False(string.IsNullOrWhiteSpace(label));
                    Assert.DoesNotContain("themeeditor.", label);
                }
                roles.SelectedItem = NextColor.StudioPanel;
                var picker = window.FindControl<ColorPicker>("Picker")!;
                picker.Color = Color.Parse("#314151");
                Assert.Equal(picker.Color, ((ISolidColorBrush)window.FindControl<Border>("PanelPreview")!.Background!).Color);
                Assert.DoesNotContain("314151", File.ReadAllText(path));
            } finally { window.Close(); }
            var model = new ThemeEditorViewModel(path);
            model.SetColor(NextColor.StudioPanel, Color.Parse("#314151"));
            model.SetColor(NextColor.Warning, Avalonia.Media.Colors.Red);
            model.SetColor(NextColor.Warning, null);
            Assert.Equal(Avalonia.Media.Colors.Black, model.ResolveColor(NextColor.Warning, Avalonia.Media.Colors.Black));
            model.Save();
            var saved = Yaml.DefaultDeserializer.Deserialize<CustomTheme.ThemeYaml>(File.ReadAllText(path));
            Assert.Equal("#314159", saved.BackgroundColor);
            Assert.Equal("#123456", saved.NextColorsV1!["FutureRole"]);
            Assert.Equal(Color.Parse("#314151"), Color.Parse(saved.NextColorsV1["StudioPanel"]));
            Assert.False(saved.NextColorsV1.ContainsKey("Warning"));
        } finally {
            File.Delete(path);
            foreach (var key in app.Resources.Keys.Except(resources.Select(r => r.Key)).ToArray()) {
                app.Resources.Remove(key);
            }
            foreach (var item in resources) app.Resources[item.Key] = item.Value;
            app.RequestedThemeVariant = previous;
            OpenUtau.App.ThemeManager.RefreshProjection();
        }
    }
}
