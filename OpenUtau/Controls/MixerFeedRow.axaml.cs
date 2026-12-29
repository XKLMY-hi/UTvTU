using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using OpenUtau.App.Editing;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Controls;

public partial class MixerFeedRow : UserControl {
    MixerRoutingEditor? editor;
    TrackRouting? original;
    bool binding, dragging;
    internal UTrack? Track { get; private set; }
    internal Guid Bus { get; private set; }

    public MixerFeedRow() {
        InitializeComponent();
        Level.AddHandler(PointerPressedEvent, (_, e) => {
            if (e.GetCurrentPoint(Level).Properties.IsLeftButtonPressed) Begin();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        Level.AddHandler(PointerReleasedEvent, (_, _) => Finish(), RoutingStrategies.Tunnel, handledEventsToo: true);
        Level.PointerCaptureLost += (_, _) => Finish();
        Level.ValueChanged += (_, _) => {
            if (binding || Track == null || editor == null || !Level.IsEnabled) return;
            double value = Math.Round(Level.Value, 1);
            ShowLevel(value);
            editor.Send(Track, Bus, value, dragging);
        };
        Amount.ValueCommitted += (_, _) => {
            if (Track != null && editor != null && ReferenceEquals(original, Track.Routing))
                editor.Send(Track, Bus, Amount.Value);
        };
        DetachedFromVisualTree += (_, _) => Cancel();
    }

    internal void Begin() {
        if (Track != null && Level.IsEnabled && !binding) {
            original = Track.Routing;
            dragging = true;
        }
    }
    internal void Finish() {
        if (!dragging) return;
        dragging = false;
        if (Track == null || editor == null || !ReferenceEquals(original, Track.Routing) ||
                !editor.Send(Track, Bus, Math.Round(Level.Value, 1)))
            editor?.CancelPreview();
    }
    internal void Cancel() {
        if (dragging) editor?.CancelPreview();
        dragging = false;
        Amount.CancelEdit();
    }

    internal void Bind(MixerRoutingEditor model, UTrack track, UMixBus bus, bool byBus) {
        bool group = bus.Kind == MixBusKind.Group;
        if (Track != track || bus.Id != Bus || !ReferenceEquals(original, track.Routing)) Cancel();
        editor = model;
        Track = track;
        Bus = bus.Id;
        original = track.Routing;
        binding = true;
        try {
            Caption.Text = byBus ? $"{track.TrackNo + 1:00}   {track.TrackName}" : bus.Name;
            ToolTip.SetTip(Connected, Caption.Text);
            var level = original.Level(Bus);
            bool enabled = group ? original.Group == Bus : level.HasValue;
            Connected.IsChecked = enabled;
            Level.IsVisible = Amount.IsVisible = !group;
            Level.IsEnabled = Amount.IsEnabled = enabled;
            if (!group && !dragging && !Amount.IsEditing) {
                Level.Value = level ?? -12;
                ShowLevel(level ?? -12);
            }
        } finally { binding = false; }
    }

    void ShowLevel(double value) {
        Amount.Value = value;
        Amount.Readout.Text = value <= -60 ? "−∞ dB" : $"{value:+0.0;-0.0;0.0} dB";
    }

    void Toggle(object? sender, RoutedEventArgs e) {
        if (binding || editor == null || Track == null || editor.Bank.Find(Bus) is not { } bus) return;
        bool enable = Connected.IsChecked == true;
        if (bus.Kind == MixBusKind.Group) editor.Output(Track, enable ? Bus : null);
        else editor.Send(Track, Bus, enable ? -12 : null);
    }
}
