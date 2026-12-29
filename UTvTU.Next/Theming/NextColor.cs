using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace UTvTU.Next.Theming;

public enum NextColor {
    Selection,
    OnSelection,
    Warning,
    TrackHeader,
    TrackSelected,
    TrackButton,
    LibrarySelected,
    Insert,
    MixButton,
    PanDial,
    Channel,
    ChannelSelected,
    ChannelAccent,
    MeterWell,
    MeterLevel,
    Fader,
    FaderSlot,
    FaderGrip,
    Ruler,
    GridAlt,
    GridMajor,
    GridMinor,
    PianoWhite,
    PianoBlack,
    PianoEdge,
    ClipSelected,
    ClipInk,
    NoteSelected,
    ExpressionBase,
    ExpressionLine,
    StudioBase,
    StudioPanel,
    StudioCanvas,
    StudioText,
    StudioMuted,
    StudioKey,
    StudioTool,
    StudioTab,
    StudioAction,
    Surface,
    Ink,
    Muted,
    Line,
    Primary,
    OnPrimary,
    PrimaryHover,
    PrimaryDown,
    Soft,
    Row,
    Hover,
    Down,
    Paper,
    Back,
    MeterWarn,
    MeterClip,
    TrackSecondary,
    TrackSeparator,
    TrackMeter,
    TrackSignal,
    TrackFx,
    MuteActive,
    SoloActive,
    OnMixActive
}

public static class NextPalette {
    public static string Key(NextColor role) => $"Next.{role}";

    public static IBrush Brush(this Control view, NextColor role) =>
        view.FindResource(view.ActualThemeVariant, Key(role)) as IBrush ??
            throw new InvalidOperationException($"Missing NEXT brush: {role}");

    public static IReadOnlyList<string> ApplyOverrides(ResourceDictionary target, IReadOnlyDictionary<string, string> colors) {
        var rejected = new List<string>();
        foreach (var (name, value) in colors) {
            if (Enum.TryParse<NextColor>(name, out var role) && role.ToString() == name &&
                Enum.IsDefined(role) && !string.IsNullOrWhiteSpace(value) && Color.TryParse(value, out var color)) {
                target[Key(role)] = new ImmutableSolidColorBrush(color);
            } else {
                rejected.Add(name);
            }
        }
        return rejected;
    }
}
