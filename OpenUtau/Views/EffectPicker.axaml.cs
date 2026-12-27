using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;

namespace OpenUtau.App.Views;

public partial class EffectPicker : WorkspaceToolView {
    readonly PluginBrowserViewModel? browser;
    readonly Func<string, bool>? load;
    bool stale;

    public EffectPicker() => InitializeComponent();

    internal EffectPicker(PluginBrowserViewModel browser, Func<string, bool> load, Action? manage) : this() {
        this.browser = browser;
        this.load = load;
        Paths.IsVisible = manage != null;
        Paths.Click += (_, _) => { Close(); manage?.Invoke(); };
        Cancel.Click += (_, _) => Close();
        LoadEffect.Click += (_, _) => Commit();
        Choices.SelectionChanged += (_, _) => LoadEffect.IsEnabled = !stale && Choices.SelectedItem is VstPluginItem;
        Search.TextChanged += (_, _) => Render();
        Scan.Click += async (_, _) => {
            if (browser.IsScanning || stale) return;
            var scan = browser.RescanInBackgroundAsync();
            Render();
            await scan;
            Render();
        };
        Opened += async (_, _) => {
            browser.RefreshPlugins();
            var scan = browser.IsScanning ? browser.RescanInBackgroundAsync() : browser.EnsureFirstScan();
            Render();
            Search.Focus();
            if (scan != null) {
                await scan;
                Render();
            }
        };
        Render();
    }

    void Render() {
        if (browser == null || IsClosed || stale) return;
        var selected = Choices.SelectedItem as VstPluginItem;
        var items = browser.FindEffects(Search.Text).ToArray();
        Choices.ItemsSource = items;
        Choices.SelectedItem = items.FirstOrDefault(item => item.Uid == selected?.Uid);
        LoadEffect.IsEnabled = Choices.SelectedItem != null && !browser.IsScanning;
        Scan.IsEnabled = Choices.IsEnabled = !browser.IsScanning;
        Scan.Content = ThemeManager.GetString(browser.IsScanning ? "sidebar.effects.scanning" : "prefs.vst.rescan");
        Notice.IsVisible = items.Length == 0;
        Notice.Text = ThemeManager.GetString(browser.IsScanning ? "sidebar.effects.scanning"
            : browser.PluginCount == 0 ? "effects.noplugins" : "sidebar.effects.nomatch");
    }

    void Commit() {
        if (IsClosed || stale || browser?.IsScanning != false || Choices.SelectedItem is not VstPluginItem item) return;
        if (load?.Invoke(item.Uid) == true) {
            Close();
            return;
        }
        stale = true;
        Choices.IsVisible = false;
        Scan.IsEnabled = Search.IsEnabled = LoadEffect.IsEnabled = false;
        Notice.IsVisible = true;
        Notice.Text = ThemeManager.GetString("vsteditor.stale");
    }

    void SearchKey(object? sender, KeyEventArgs e) {
        if (e.Key is not (Key.Down or Key.Enter) || !Choices.IsEnabled || Choices.ItemCount == 0) return;
        if (Choices.SelectedIndex < 0) Choices.SelectedIndex = 0;
        if (e.Key == Key.Enter) Commit();
        else Choices.Focus();
        e.Handled = true;
    }

    void ListKey(object? sender, KeyEventArgs e) {
        if (e.Key != Key.Enter) return;
        Commit();
        e.Handled = true;
    }

    void DoubleClick(object? sender, TappedEventArgs e) {
        if (e.Source is not Control source) return;
        var row = source as ListBoxItem ?? source.FindAncestorOfType<ListBoxItem>();
        if (row?.DataContext is VstPluginItem item && ReferenceEquals(item, Choices.SelectedItem)) Commit();
    }
}
