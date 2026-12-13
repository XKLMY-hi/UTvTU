using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using OpenUtau.Core.Util;
using OpenUtau.Core.Theming;
using OpenUtau.Theming;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Controls {
    // Presentation only. Stable brushes also keep TextLayoutCache keys bounded while scrolling.
    internal sealed class ArrangementVisuals {
        // Palette generation happens once per seed/theme/contrast, never per rendered frame.
        static readonly Dictionary<(Color, Color, Color, Color, Color, bool, bool), ArrangementVisuals> clips = new();
        internal readonly SolidColorBrush Body, Edge, Ink, Detail, Accent;

        ArrangementVisuals(Color accent, Color container, Color ink, Color detail, Color edge) {
            Body = new(container);
            Ink = new(ink);
            Detail = new(detail);
            Edge = new(edge);
            Accent = new(accent);
        }

        internal static ArrangementVisuals For(UTrack? track, bool selected) {
            var pool = ColorPool.Current;
            bool dark = ThemeManager.IsDarkMode;
            bool muted = track?.Muted == true;
            var accent = Preferences.Default.UseTrackColor && track != null
                ? ThemeManager.GetTrackColor(track.TrackColor).AccentColor.Color
                : pool.Color(Md3Role.Primary);
            Color Role(Md3Role role) {
                if (!Preferences.Default.UseTrackColor || track == null) return pool.Color(role);
                uint seed = 0xFF000000u | (uint)(accent.R << 16) | (uint)(accent.G << 8) | accent.B;
                return Md3ColorPool.ToColor(ColorPool.Derived(seed).Get(role));
            }
            // Fixed tonal roles keep musical clips soft and filled on a dark editing surface.
            // Light mode uses the corresponding container pair. Selection swaps the tone, not the hue.
            var container = Role(dark
                ? selected ? Md3Role.PrimaryFixed : Md3Role.PrimaryFixedDim
                : selected ? Md3Role.PrimaryFixedDim : Md3Role.PrimaryContainer);
            var ink = Role(dark || selected ? Md3Role.OnPrimaryFixed : Md3Role.OnPrimaryContainer);
            var detail = Role(Md3Role.OnPrimaryFixedVariant);
            var edge = Role(Md3Role.OnPrimaryFixedVariant);
            if (!Preferences.Default.UseTrackColor || track == null) {
                accent = ColorOf("Next.Selection", ThemeManager.AccentBrush1);
                container = selected ? ColorOf("Next.ClipSelected", ThemeManager.AccentBrush2) : accent;
                ink = ColorOf("Next.OnSelection", ThemeManager.ForegroundBrush);
                detail = ColorOf("Next.ClipInk", ThemeManager.NeutralAccentBrush);
                edge = detail;
            }
            if (muted) {
                container = ColorOf(selected ? "Next.StudioTab" : "Next.StudioTool", ThemeManager.BackgroundBrush);
                ink = ColorOf("Next.StudioMuted", ThemeManager.ForegroundBrush);
                detail = Mix(container, ink, .55);
                edge = ink;
            }
            var cacheKey = (accent, container, ink, detail, edge, selected, muted);
            if (!clips.TryGetValue(cacheKey, out var result)) {
                if (clips.Count > 256) clips.Clear();
                clips[cacheKey] = result = new(accent, container, ink, detail, edge);
            }
            return result;
        }
        internal static IBrush Brush(string key, IBrush? fallback) =>
            Application.Current?.FindResource(ThemeManager.IsDarkMode ? ThemeVariant.Dark : ThemeVariant.Light, key)
                as IBrush ?? fallback ?? Brushes.Gray;
        internal static Color ColorOf(string key, IBrush? fallback) =>
            (Brush(key, fallback) as ISolidColorBrush)?.Color ?? Avalonia.Media.Colors.Gray;
        internal static Color Mix(Color background, Color foreground, double amount) => Color.FromRgb(
            (byte)Math.Round(background.R + (foreground.R - background.R) * amount),
            (byte)Math.Round(background.G + (foreground.G - background.G) * amount),
            (byte)Math.Round(background.B + (foreground.B - background.B) * amount));
    }
}
