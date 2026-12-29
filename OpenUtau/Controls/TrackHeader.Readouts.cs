using System;
using OpenUtau.Core.SignalChain;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace OpenUtau.App.Controls;

public partial class TrackHeader {
    TextBlock? readout;
    IPointer? readoutPointer;
    double originX, initialValue;
    bool dragged;

    void ReadoutPressed(object? sender, PointerPressedEventArgs e) {
        if (ViewModel == null || sender is not TextBlock target || readout != null) return;
        var point = e.GetCurrentPoint(this);
        if (point.Properties.IsRightButtonPressed) {
            SetReadout(target, 0);
            e.Handled = true;
        } else if (point.Properties.IsLeftButtonPressed) {
            target.Focus(NavigationMethod.Pointer);
            readout = target;
            readoutPointer = e.Pointer;
            originX = point.Position.X;
            initialValue = target == VolumeReadout ? ChannelFader.EditDb(ViewModel.Volume) : ViewModel.Pan;
            dragged = false;
            e.Pointer.Capture(target);
            e.Handled = true;
        }
    }

    void ReadoutMoved(object? sender, PointerEventArgs e) {
        if (sender != readout || readout == null || readoutPointer != e.Pointer || ViewModel == null) return;
        e.Handled = true;
        double delta = e.GetPosition(this).X - originX;
        if (!dragged) {
            if (Math.Abs(delta) < 3) return;
            ViewModel.BeginMixGesture();
            dragged = true;
        }
        double step = readout == VolumeReadout ? .1 : 1;
        SetReadout(readout, Math.Round(initialValue + delta * step, readout == VolumeReadout ? 1 : 0));
    }

    void ReadoutReleased(object? sender, PointerReleasedEventArgs e) {
        if (readout == null || readoutPointer != e.Pointer || e.InitialPressMouseButton != MouseButton.Left) return;
        var target = readout;
        bool type = !dragged;
        EndReadout();
        if (type) TypeReadout(target);
        e.Handled = true;
    }

    void EndReadout() {
        var pointer = readoutPointer;
        var target = readout;
        readout = null;
        readoutPointer = null;
        if (dragged) ViewModel?.EndMixGesture();
        dragged = false;
        if (target != null && pointer?.Captured == target) pointer.Capture(null);
    }

    void ReadoutCaptureLost(object? sender, PointerCaptureLostEventArgs e) {
        if (readout == sender && e.Pointer == readoutPointer) EndReadout();
    }

    void ReadoutKeyDown(object? sender, KeyEventArgs e) {
        if (ViewModel == null || sender is not TextBlock target || e.KeyModifiers != KeyModifiers.None) return;
        switch (e.Key) {
            case Key.Enter:
            case Key.Space:
                TypeReadout(target);
                break;
            case Key.Home:
                SetReadout(target, 0);
                break;
            case Key.Left:
            case Key.Down:
            case Key.Right:
            case Key.Up:
                double amount = e.Key is Key.Left or Key.Down ? -1 : 1;
                SetReadout(target, target == VolumeReadout ? Math.Round(ChannelFader.EditDb(ViewModel.Volume) + .1 * amount, 1)
                    : Math.Round(ViewModel.Pan + amount));
                break;
            default: return;
        }
        e.Handled = true;
    }

    void TypeReadout(TextBlock target) {
        if (ViewModel == null) return;
        if (target == VolumeReadout) ActivateVolumeOrPanTextBox(VolumeTextBox, ChannelFader.EditDb(ViewModel.Volume).ToString("0.0"));
        else ActivateVolumeOrPanTextBox(PanTextBox, ViewModel.Pan.ToString("0"));
    }

    void SetReadout(TextBlock target, double value) {
        if (ViewModel == null || !double.IsFinite(value)) return;
        if (target == VolumeReadout) ViewModel.Volume = ChannelFader.Position(value);
        else ViewModel.Pan = Math.Clamp(value, PanSlider.Minimum, PanSlider.Maximum);
    }

    void ReadoutContext(object? sender, ContextRequestedEventArgs e) => e.Handled = true;
}
