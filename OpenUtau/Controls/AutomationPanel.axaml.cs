using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Controls;

public partial class AutomationPanel : UserControl {
    internal event Action? Closed;
    internal UTrack? Track => Lane.Track;
    static string Text(string key) => ThemeManager.GetString("automation." + key);

    public AutomationPanel() {
        InitializeComponent();
        Lane.SelectionChanged += UpdateReadout;
        Lane.Committed += Commit;
        Lane.CloseRequested += Dismiss;
        Lane.Snap = tick => {
            if (DataContext is not TracksViewModel vm || vm.SnapUnit <= 0) return tick;
            vm.TickToLineTick(tick, out int left, out int right);
            return tick - left <= right - tick ? left : right;
        };
        PropertyChanged += (_, e) => {
            if (e.Property == IsVisibleProperty && !IsVisible) Lane.Cancel();
        };
    }

    internal void Align(double inset, double availableHeight) {
        // The inset follows the real left splitter, including its collapsed state.
        Inspector.Width = Math.Max(0, inset);
        Height = Math.Clamp(availableHeight * .32, 86, 156);
        Help.IsVisible = Height >= 128;
    }

    internal void Edit(UTrack track, AutomationParameter parameter) {
        if (!DocManager.Inst.Project.tracks.Contains(track)) return;
        Lane.ShowLane(track, parameter);
        RefreshTitle();
        IsVisible = true;
        Lane.Focus();
    }

    void RefreshTitle() {
        if (Lane.Track is not { } track) return;
        string parameter = Text(Lane.Parameter == AutomationParameter.Volume ? "volume" : "pan");
        ChannelTitle.Text = $"{track.TrackNo + 1:00}   {track.TrackName}   ▾";
        ParameterButton.Content = parameter + "   ▾";
        Unit.Text = Lane.Parameter == AutomationParameter.Volume ? "Δ dB" : "Δ %";
        ToolTip.SetTip(Channel, $"{Text("track")}  ·  {track.TrackName}");
        Clear.IsEnabled = track.Automation.Lane(Lane.Parameter).Count > 0;
    }

    internal void Refresh(UCommand command) {
        if (Lane.Track is not { } track) return;
        if (command is LoadProjectNotification || !DocManager.Inst.Project.tracks.Contains(track)) {
            Dismiss();
            return;
        }
        if (command is SetTrackAutomationCommand edit && edit.Track == track) {
            Lane.ShowLane(track, Lane.Parameter);
            RefreshTitle();
        } else if (command is TrackCommand) RefreshTitle();
        else if (command is ProjectCommand { ChangesTiming: true }) TimelineGrid.InvalidateVisual();
    }

    void UpdateReadout() {
        var point = Lane.Selected;
        TickField.IsEnabled = ValueField.IsEnabled = point.HasValue && !Lane.Editing;
        TickField.Text = point?.Tick.ToString() ?? "";
        ValueField.Text = point?.Value.ToString("0.##") ?? "";
        Help.Text = Text("edit");
    }

    void PointKey(object? sender, KeyEventArgs e) {
        if (e.Key == Key.Escape) {
            UpdateReadout();
            Lane.Focus();
            e.Handled = true;
        } else if (e.Key == Key.Enter) {
            var number = ValueField.Text;
            if (int.TryParse(TickField.Text, out int tick) &&
                    (double.TryParse(number, NumberStyles.Float, CultureInfo.CurrentCulture, out double value) ||
                    double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) &&
                    Lane.ReplaceSelected(tick, value)) Lane.Focus();
            else {
                Help.Text = Text("invalid");
                (sender as TextBox)?.SelectAll();
            }
            e.Handled = true;
        }
    }

    void Commit(UTrack track, UTrackAutomation data) {
        var doc = DocManager.Inst;
        if (doc.HasOpenUndoGroup || !doc.Project.tracks.Contains(track) || track.Automation.Same(data)) return;
        doc.StartUndoGroup("automation.undo");
        try {
            doc.ExecuteCmd(new SetTrackAutomationCommand(track, data));
        } finally {
            doc.EndUndoGroup();
        }
        RefreshTitle();
    }

    void SelectChannel(object? sender, RoutedEventArgs e) {
        var menu = new ContextMenu();
        foreach (var track in DocManager.Inst.Project.tracks) {
            var option = new MenuItem { Header = $"{track.TrackNo + 1:00}   {track.TrackName}" };
            option.Click += (_, _) => Edit(track, Lane.Parameter);
            menu.Items.Add(option);
        }
        menu.Open(Channel);
    }
    void EditVolume(object? sender, RoutedEventArgs e) {
        if (Track != null) Edit(Track, AutomationParameter.Volume);
    }
    void EditPan(object? sender, RoutedEventArgs e) {
        if (Track != null) Edit(Track, AutomationParameter.Pan);
    }
    void ClearLane(object? sender, RoutedEventArgs e) => Lane.ClearLane();
    void CloseLane(object? sender, RoutedEventArgs e) => Dismiss();
    internal void Dismiss() {
        Lane.ShowLane(null, AutomationParameter.Volume);
        IsVisible = false;
        Closed?.Invoke();
    }
}
