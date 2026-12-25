using System;
using System.IO;
using System.Text;
using Avalonia.Media;
using OpenUtau.Core;
using UTvTU.Next.Theming;
using ReactiveUI.Fody.Helpers;
using OpenUtau.Colors;

namespace OpenUtau.App.ViewModels {
    public class ThemeEditorStateChangedEvent { }

    public class ThemeEditorViewModel : ViewModelBase {

        private readonly string customThemePath;
        private System.Collections.Generic.Dictionary<string, string>? nextColors;

        internal Color ResolveColor(NextColor role, Color fallback) =>
            nextColors != null && nextColors.TryGetValue(role.ToString(), out string? raw) &&
            Color.TryParse(raw, out var color) ? color : fallback;

        internal void SetColor(NextColor role, Color? color) {
            if (color is { } value) {
                (nextColors ??= new())[role.ToString()] = value.ToString();
            } else {
                nextColors?.Remove(role.ToString());
            }
        }

        public string Name { get; }
        [Reactive] public bool IsDarkMode { get; set; }

        readonly CustomTheme.ThemeYaml theme;

        public ThemeEditorViewModel(string customThemePath) {
            this.customThemePath = customThemePath;
            theme = Yaml.DefaultDeserializer.Deserialize<CustomTheme.ThemeYaml>(File.ReadAllText(customThemePath, Encoding.UTF8));
            Name = theme.Name;
            IsDarkMode = theme.IsDarkMode;
            nextColors = theme.NextColorsV1;
        }

        public void Save() {
            // Preserve legacy fields for older readers without publishing them to the running UI.
            theme.IsDarkMode = IsDarkMode;
            theme.NextColorsV1 = nextColors;
            File.WriteAllText(customThemePath, Yaml.DefaultSerializer.Serialize(theme), Encoding.UTF8);
        }
    }
}
