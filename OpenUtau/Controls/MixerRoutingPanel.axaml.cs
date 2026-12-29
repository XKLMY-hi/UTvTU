using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using OpenUtau.App.Editing;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Controls;

public partial class MixerRoutingPanel : UserControl {
    sealed record Item(string Label, UTrack? Track = null, Guid? Bus = null) {
        public override string ToString() => Label;
    }

    MixerRoutingEditor? editor;
    bool updating = true;
    UTrack? track;
    internal Guid? ActiveBus { get; private set; }
    internal event Action? CloseRequested;
    internal event Action<UTrack?>? SelectionChanged;
    static string Text(string key) => ThemeManager.GetString("routing." + key);

    public MixerRoutingPanel() {
        InitializeComponent();
        updating = false;
    }

    internal void ShowChannel(MixerRoutingEditor model, UTrack? input, Guid? bus) {
        editor = model;
        track = input;
        ActiveBus = bus;
        Refresh(model);
        Body.Offset = default;
        SelectionChanged?.Invoke(track);
    }

    static void SetItems(ComboBox combo, List<Item> items, Item? selected) {
        if (combo.ItemsSource is not List<Item> old || !old.SequenceEqual(items))
            combo.ItemsSource = items;
        if (!Equals(combo.SelectedItem, selected)) combo.SelectedItem = selected;
    }

    internal void Refresh(MixerRoutingEditor model) {
        if (updating) return;
        updating = true;
        try {
            if (editor != model) {
                editor = model;
                track = null;
                ActiveBus = null;
            }
            var bank = model.Bank;
            var project = model.Project;
            var bus = ActiveBus is { } id ? bank.Find(id) : null;
            if (bus == null && !model.Active(track)) track = project.tracks.FirstOrDefault();
            if (bus != null) track = null;
            ActiveBus = bus?.Id;
            var items = project.tracks.Select(t => new Item($"{t.TrackNo + 1:00}   {t.TrackName}", t)).ToList();
            items.AddRange(bank.Buses.Select(b => new Item($"{MixerRoutingEditor.KindName(b.Kind)}   ·   {b.Name}", Bus: b.Id)));
            SetItems(Channel, items, items.FirstOrDefault(c => c.Track == track && c.Bus == ActiveBus));
            Add.IsEnabled = model.CanAdd;
            TrackProperties.IsVisible = track != null;
            BusProperties.IsVisible = Remove.IsVisible = bus != null;
            var pairs = new List<(UTrack Track, UMixBus Bus)>();
            if (bus != null) {
                if (!BusName.IsKeyboardFocusWithin) BusName.Text = bus.Name;
                Balance.Value = (decimal)bus.Pan;
                RoomControls.IsVisible = bus.Kind == MixBusKind.Reverb;
                DelayControls.IsVisible = bus.Kind == MixBusKind.Delay;
                Room.Value = (decimal)(bus.RoomSize * 100);
                Time.Value = (decimal)bus.DelayMs;
                Feedback.Value = (decimal)(bus.Feedback * 100);
                FeedTitle.Text = Text(bus.Kind == MixBusKind.Group ? "members" : "inputs");
                foreach (var source in project.tracks) pairs.Add((source, bus));
            } else if (track != null) {
                var outputs = new List<Item> { new(Text("master")) };
                outputs.AddRange(bank.Buses.Where(b => b.Kind == MixBusKind.Group).Select(b => new Item(b.Name, Bus: b.Id)));
                SetItems(Output, outputs, outputs.FirstOrDefault(c => c.Bus == track.Routing.Group));
                FeedTitle.Text = Text("sends");
                foreach (var aux in bank.Buses.Where(b => b.Kind != MixBusKind.Group)) pairs.Add((track, aux));
            }
            FeedTitle.IsVisible = track != null || bus != null;
            Empty.IsVisible = pairs.Count == 0;
            Empty.Text = Text(track == null ? "emptyTracks" : "empty");
            for (int i = 0; i < pairs.Count; ++i) {
                if (i == Feeds.Children.Count) Feeds.Children.Add(new MixerFeedRow());
                ((MixerFeedRow)Feeds.Children[i]).Bind(model, pairs[i].Track, pairs[i].Bus, bus != null);
            }
            while (Feeds.Children.Count > pairs.Count) {
                var last = (MixerFeedRow)Feeds.Children[^1];
                last.Cancel();
                Feeds.Children.Remove(last);
            }
        } finally { updating = false; }
    }

    void OnChannel(object? sender, SelectionChangedEventArgs e) {
        if (!updating && editor != null && Channel.SelectedItem is Item target)
            ShowChannel(editor, target.Track, target.Bus);
    }
    void OnOutput(object? sender, SelectionChangedEventArgs e) {
        if (!updating && editor != null && track != null && Output.SelectedItem is Item target)
            editor.Output(track, target.Bus);
    }
    void OnAdd(object? sender, RoutedEventArgs args) {
        if (sender is MenuItem { Tag: string name } && Enum.TryParse<MixBusKind>(name, out var kind))
            AddBus(kind);
    }
    internal void AddBus(MixBusKind kind) {
        if (editor?.Add(kind, track) is { } created) ShowChannel(editor, null, created.Id);
    }
    void Rename(object? sender, RoutedEventArgs e) {
        if (editor == null || ActiveBus is not { } id || editor.Bank.Find(id) is not { } bus) return;
        string? name = BusName.Text?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl)) {
            BusName.Text = bus.Name;
            return;
        }
        editor.Edit(bus, bus with { Name = name });
    }
    void OnNameKey(object? sender, KeyEventArgs e) {
        if (e.Key == Key.Enter) {
            Rename(sender, e);
            Channel.Focus();
            e.Handled = true;
        }
        if (e.Key == Key.Escape && ActiveBus is { } id) {
            BusName.Text = editor?.Bank.Find(id)?.Name;
            Channel.Focus();
            e.Handled = true;
        }
    }

    void OnSetting(object? sender, NumericUpDownValueChangedEventArgs e) {
        if (updating || e.NewValue == null || editor == null || ActiveBus is not { } id ||
                editor.Bank.Find(id) is not { } bus) return;
        double value = (double)e.NewValue.Value;
        var next = sender == Balance ? bus with { Pan = Math.Clamp(value, -100, 100) } :
            sender == Room ? bus with { RoomSize = Math.Clamp(value / 100, 0, 1) } :
            sender == Time ? bus with { DelayMs = Math.Clamp(value, 10, 1500) } :
            bus with { Feedback = Math.Clamp(value / 100, 0, .9) };
        editor.Edit(bus, next);
    }

    void RemoveBus(object? sender, RoutedEventArgs e) {
        if (ActiveBus is { } id && editor?.Bank.Find(id) is { } bus && editor.Remove(bus))
            ShowChannel(editor, null, null);
    }
    internal void CancelEdits() {
        foreach (var row in Feeds.Children.OfType<MixerFeedRow>()) row.Cancel();
    }
    void OnClose(object? sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
