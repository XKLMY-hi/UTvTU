using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Markup.Xaml.MarkupExtensions;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core.Util;
using UTvTU.Next.Editor;
using UTvTU.Next.Theming;

namespace OpenUtau.App;

// Translate resource names still used by embedded tools at their boundary, never in application resources.
internal class NextToolWindow : Window {
    internal NextToolWindow(Window parent) {
        FontFamily = parent.FontFamily;
        Icon = parent.Icon;
        RequestedThemeVariant = parent.RequestedThemeVariant;
        this[!BackgroundProperty] = new DynamicResourceExtension("Next.StudioBase");
        this[!ForegroundProperty] = new DynamicResourceExtension("Next.StudioText");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        ActualThemeVariantChanged += (_, _) => ApplyColors();
        ApplyColors();
    }

    void ApplyColors() {
        void Map(NextColor role, params string[] names) {
            var brush = this.Brush(role);
            foreach (var name in names) Resources[name] = brush;
        }
        Map(NextColor.StudioBase, "md3.surface", "md3.background");
        Map(NextColor.StudioPanel, "md3.surface-container", "md3.surface-container-low", "SystemControlBackgroundAltHighBrush");
        Map(NextColor.StudioCanvas, "md3.surface-container-lowest");
        Map(NextColor.StudioTool, "md3.surface-container-high");
        Map(NextColor.StudioTab, "md3.surface-container-highest");
        Map(NextColor.StudioText, "md3.on-surface", "md3.on-background", "SystemControlForegroundBaseHighBrush");
        Map(NextColor.StudioMuted, "md3.on-surface-variant", "md3.outline");
        Map(NextColor.Line, "md3.outline-variant");
        Map(NextColor.Selection, "md3.primary", "md3.primary-container", "md3.secondary-container");
        Map(NextColor.OnSelection, "md3.on-primary", "md3.on-primary-container", "md3.on-secondary-container");
        Map(NextColor.Warning, "md3.error");
    }
}

internal sealed class NextSettingsWindow : NextToolWindow {
    readonly PreferencesView preferences = new();
    readonly SidebarViewModel singers = new();

    internal NextSettingsWindow(Window parent) : base(parent) {
        Title = ThemeManager.GetString("prefs.caption");
        Width = 1080;
        Height = 720;
        MinWidth = 760;
        MinHeight = 480;
        Content = preferences;
        preferences.NextHost = this;
        OpenSession();
        Closed += (_, _) => {
            preferences.NextHost = null;
            preferences.ReleaseSession();
            singers.Dispose();
        };
    }

    void OpenSession() {
        preferences.DataContext = new PreferencesViewModel();
        preferences.SingersDataContext = singers;
        preferences.ShowDefaultPage();
    }

    internal async Task ResetAsync() {
        if (await EditorPrompt.Show(this, ThemeManager.GetString, Title ?? "", ThemeManager.GetString("prefs.reset.all"),
            PromptKind.Confirm) != Decision.Yes || !IsVisible) return;
        Preferences.Reset();
        App.SetTheme();
        preferences.ReleaseSession();
        OpenSession();
    }
}
