using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.App.Editing;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Controls;

public partial class MixerControl {
    MixerRoutingEditor? routing;

    void SetupRouting() {
        ViewModel.RoutingChanged += RefreshRouting;
        RoutingPanel.CloseRequested += CloseRouting;
        RoutingPanel.SelectionChanged += track => {
            if (track != null) ViewModel.SelectTrack(track);
            RefreshRouting();
        };
    }

    void RefreshRouting() {
        if (shutdown || DocManager.Inst.Project is not { } project) return;
        if (routing?.Project != project) routing = new MixerRoutingEditor(project);
        if (RouteHost.IsVisible) RoutingPanel.Refresh(routing);
        foreach (var strip in TrackStripsPanel.Children.OfType<MixerTrackStrip>()) strip.RefreshRouting();
        var strips = TrackStripsPanel.Children.OfType<MixerBusStrip>().ToArray();
        var buses = routing.Bank.Buses;
        if (!strips.Select(s => s.BusId).SequenceEqual(buses.Select(b => b.Id))) {
            foreach (var strip in strips) {
                strip.CancelEdit();
                strip.RoutingRequested -= ShowBus;
                TrackStripsPanel.Children.Remove(strip);
            }
            strips = new MixerBusStrip[buses.Count];
            for (int i = 0; i < strips.Length; ++i) {
                var strip = strips[i] = new MixerBusStrip();
                strip.RoutingRequested += ShowBus;
                TrackStripsPanel.Children.Add(strip);
            }
        }
        for (int i = 0; i < strips.Length; ++i) {
            var bus = buses[i];
            strips[i].Refresh(routing, bus, RouteHost.IsVisible && RoutingPanel.ActiveBus == bus.Id);
        }
    }

    void ToggleRouting(object? sender, RoutedEventArgs args) {
        if (RouteHost.IsVisible) CloseRouting();
        else ShowRouting(ViewModel.SelectedTrack);
    }

    internal void ShowRouting(UTrack? track) => OpenRoutePanel(track, null);
    void ShowBus(Guid bus) => OpenRoutePanel(null, bus);
    void OpenRoutePanel(UTrack? track, Guid? bus) {
        if (shutdown || routing == null || !routing.Current) return;
        RouteHost.IsVisible = true;
        RoutingPanel.ShowChannel(routing, track, bus);
        UpdateRackLayout();
    }

    void CloseRouting() {
        RoutingPanel.CancelEdits();
        RouteHost.IsVisible = false;
        RefreshRouting();
        UpdateRackLayout();
    }

    void DetachRouting() {
        RoutingPanel.CancelEdits();
        foreach (var strip in TrackStripsPanel.Children.OfType<MixerBusStrip>()) {
            strip.CancelEdit();
            strip.RoutingRequested -= ShowBus;
        }
    }
}
