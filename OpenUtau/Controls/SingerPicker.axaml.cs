using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using OpenUtau.App.ViewModels;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Controls;

public partial class SingerPicker : UserControl {
    public event Action<USinger>? Chosen;
    public event Action? ClearRequested;
    public event Action? CloseRequested;
    public event Action? ManageRequested;
    public bool ConvertsToNewTrack { get; set; }
    SingerPickerViewModel? Model => DataContext as SingerPickerViewModel;
    public SingerPicker() {
        InitializeComponent();
        AddHandler(KeyDownEvent, HandleKey, RoutingStrategies.Tunnel);
    }
    bool hostedInFlyout;

    internal static Flyout ShowAt(Control anchor, Window? owner, USinger? current, bool addTrack,
            Action<USinger?> choose, Action manage, Action<Flyout> closed) {
        var model = new SingerPickerViewModel(current);
        var picker = new SingerPicker {
            DataContext = model, ConvertsToNewTrack = addTrack, hostedInFlyout = true,
            Width = Math.Clamp((owner?.Bounds.Width ?? 440) - 32, 240, 400),
            Height = Math.Clamp((owner?.Bounds.Height ?? 560) - 108, 192, 480),
        };
        picker.WriteMelody.IsVisible = addTrack;
        var flyout = new Flyout { Content = picker, Placement = PlacementMode.BottomEdgeAlignedLeft };
        flyout.FlyoutPresenterClasses.Add("singerPickerHost");
        picker.Chosen += singer => { flyout.Hide(); choose(singer); };
        picker.ClearRequested += () => { flyout.Hide(); choose(null); };
        picker.CloseRequested += flyout.Hide;
        picker.ManageRequested += () => { flyout.Hide(); manage(); };
        flyout.Opened += (_, _) => { model.Open(); picker.FocusSearch(); };
        flyout.Closed += (_, _) => {
            model.Dispose();
            closed(flyout);
            if (anchor.IsAttachedToVisualTree()) anchor.Focus();
        };
        try { flyout.ShowAt(anchor); }
        catch { model.Dispose(); throw; }
        return flyout;
    }

    public void FocusSearch() => SearchBox.Focus();
    void HandleKey(object? sender, KeyEventArgs e) {
        if (Model == null) return;
        if (e.Key is Key.Down or Key.Up) { Model.Move(e.Key == Key.Down ? 1 : -1); e.Handled = true; }
        else if (e.Key == Key.Enter) {
            if (e.Source is Visual source && source.GetSelfAndVisualAncestors().OfType<Button>().Any()) return;
            if (Model.Selected != null) Chosen?.Invoke(Model.Selected.Singer);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape) {
            if (Model.Search.Length > 0) Model.Search = "";
            else CloseRequested?.Invoke();
            e.Handled = true;
        }
    }
    void ConvertSinger(object? sender, TappedEventArgs e) {
        if (sender is Control { DataContext: SingerPickerRow row } view) {
            bool addTrack = ConvertsToNewTrack;
            var model = Model;
            UTVConvertDialog.Menu(view, row.Singer, e, converted => {
                // The inline start page can be replaced while conversion runs.
                // A track flyout normally closes when the tool opens.
                if (!addTrack || hostedInFlyout || IsEffectivelyVisible && ReferenceEquals(model, Model))
                    Chosen?.Invoke(converted);
            }, addTrack);
        }
    }
    void RowTapped(object? sender, TappedEventArgs e) {
        if (e.Source is Visual source && source.GetSelfAndVisualAncestors().OfType<Button>().Any()) return;
        if ((sender as Control)?.DataContext is SingerPickerRow row) Chosen?.Invoke(row.Singer);
        e.Handled = true;
    }
    void FavoriteClicked(object? sender, RoutedEventArgs e) {
        if ((sender as Control)?.DataContext is SingerPickerRow row) Model?.ToggleFavorite(row);
        e.Handled = true;
    }
    void ShowTypes(object? sender, RoutedEventArgs e) {
        if (Model == null) return;
        var menu = new MenuFlyout();
        foreach (var option in Model.TypeFilters) {
            var item = new MenuItem {
                Header = option.Label, ToggleType = MenuItemToggleType.Radio, IsChecked = option.IsSelected,
            };
            item.Click += (_, _) => {
                if (option.Type != Model?.TypeFilter) Model?.SetTypeFilter(option.Type);
                FocusSearch();
            };
            menu.Items.Add(item);
        }
        menu.ShowAt(TypeFilterBar);
        e.Handled = true;
    }
    void ClearClicked(object? sender, RoutedEventArgs e) { ClearRequested?.Invoke(); e.Handled = true; }
    void ManageClicked(object? sender, RoutedEventArgs e) { ManageRequested?.Invoke(); e.Handled = true; }
}
