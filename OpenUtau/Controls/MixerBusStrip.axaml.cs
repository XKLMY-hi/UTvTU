using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using OpenUtau.App.Editing;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Controls;

public partial class MixerBusStrip : UserControl {
    readonly MixerMeter meter = new();
    MixerRoutingEditor? editor;
    UMixBus? bus;
    UMixBus? drag;
    UMixBus? typed;
    public Guid BusId => bus?.Id ?? Guid.Empty;
    internal event Action<Guid>? RoutingRequested;

    public MixerBusStrip() {
        InitializeComponent();
        FaderBox.Handle = FaderHandle;
        FaderBox.SizeChanged += (_, _) => MixerFaderVisual.Arrange(FaderBox, linearDb: true);
        FaderBox.GestureStarted += (_, _) => drag = bus;
        FaderBox.GestureEnded += (_, _) => {
            if (drag == null) return;
            var initial = drag;
            drag = null;
            if (editor?.Edit(initial, initial with { GainDb = FaderBox.Value }) != true) {
                editor?.CancelPreview();
                if (bus != null) SetDb(bus.GainDb);
            }
        };
        FaderBox.ValueEdited += (_, _) => {
            if (bus == null || editor == null) return;
            double value = Math.Round(FaderBox.Value, 1);
            SetDb(value);
            var target = drag ?? bus;
            editor.Edit(target, target with { GainDb = value }, drag != null);
        };
        VolumeField.EditingStarted += (_, _) => typed = bus;
        VolumeField.ValueCommitted += (_, _) => {
            if (typed != null && editor?.Edit(typed, typed with { GainDb = VolumeField.Value }) != true && bus != null)
                SetDb(bus.GainDb);
            typed = null;
        };
        DetachedFromVisualTree += (_, _) => CancelEdit();
    }

    internal void CancelEdit() {
        if (drag != null) editor?.CancelPreview();
        drag = typed = null;
        FaderBox.EndGesture();
        VolumeField.CancelEdit();
    }

    void SetDb(double db) {
        FaderBox.Value = VolumeField.Value = db;
        VolumeField.Readout.Text = db <= -60 ? "−∞ dB" : $"{db:+0.0;-0.0;0.0} dB";
    }

    internal void Refresh(MixerRoutingEditor model, UMixBus definition, bool selected) {
        if (definition != bus && (typed != null || drag != null)) CancelEdit();
        editor = model;
        bus = definition;
        StripCard.Classes.Set("selected", selected);
        BusName.Text = bus.Name;
        ToolTip.SetTip(BusName, bus.Name);
        bool group = bus.Kind == MixBusKind.Group;
        Kind.Text = MixerRoutingEditor.KindName(bus.Kind);
        Parameter.Text = bus.Kind switch {
            MixBusKind.Delay => $"{bus.DelayMs:0.#} ms",
            MixBusKind.Reverb => string.Format(ThemeManager.GetString("routing.room.short"), Math.Round(bus.RoomSize * 100)),
            _ => ThemeManager.GetString("routing.main.short"),
        };
        int count = model.Project.tracks.Count(t => group ? t.Routing.Group == bus.Id : t.Routing.Level(bus.Id) != null);
        InputCount.Text = string.Format(ThemeManager.GetString("routing.count"), count);
        OutputKind.Text = ThemeManager.GetString(group ? "routing.master" : "routing.tail");
        Mute.Classes.Set("on", bus.Muted);
        Solo.Classes.Set("on", bus.Solo);
        PanLabel.Text = $"{bus.Pan:0R;0L;C}";
        PanPointer.RenderTransform = new RotateTransform(bus.Pan * 1.35);
        if (drag == null && !VolumeField.IsEditing) SetDb(bus.GainDb);
    }

    internal void UpdateLevel() {
        if (bus == null) return;
        meter.Push(PlaybackManager.Inst.ReadBusLevelDb(bus.Id));
        meter.Apply(MeterFill, FaderBox.Bounds.Height);
    }

    void OnRouting(object? sender, RoutedEventArgs e) => RoutingRequested?.Invoke(BusId);
    void OnMute(object? sender, RoutedEventArgs e) {
        if (bus != null) editor?.Edit(bus, bus with { Muted = !bus.Muted });
    }
    void OnSolo(object? sender, RoutedEventArgs e) {
        if (bus != null) editor?.Edit(bus, bus with { Solo = !bus.Solo });
    }
}
