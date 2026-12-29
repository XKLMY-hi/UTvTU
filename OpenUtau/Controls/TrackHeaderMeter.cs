using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace OpenUtau.App.Controls;

public abstract class StereoMeterControl : Control {
    public static readonly StyledProperty<IBrush?> WellProperty =
        AvaloniaProperty.Register<StereoMeterControl, IBrush?>(nameof(Well));
    public static readonly StyledProperty<IBrush?> SignalProperty =
        AvaloniaProperty.Register<StereoMeterControl, IBrush?>(nameof(Signal));
    public static readonly StyledProperty<IBrush?> WarningProperty =
        AvaloniaProperty.Register<StereoMeterControl, IBrush?>(nameof(Warning));
    public static readonly StyledProperty<IBrush?> LimitProperty =
        AvaloniaProperty.Register<StereoMeterControl, IBrush?>(nameof(Limit));
    public IBrush? Well { get => GetValue(WellProperty); set => SetValue(WellProperty, value); }
    public IBrush? Signal { get => GetValue(SignalProperty); set => SetValue(SignalProperty, value); }
    public IBrush? Warning { get => GetValue(WarningProperty); set => SetValue(WarningProperty, value); }
    public IBrush? Limit { get => GetValue(LimitProperty); set => SetValue(LimitProperty, value); }

    static StereoMeterControl() {
        AffectsRender<StereoMeterControl>(WellProperty, SignalProperty, WarningProperty, LimitProperty);
    }

}

/// <summary>Two post-insert peaks. No binding traffic, timers or layout passes per sample.</summary>
public sealed class TrackHeaderMeter : StereoMeterControl {
    internal float Left { get; private set; } = -60;
    internal float Right { get; private set; } = -60;

    internal static double HeightFor(float db, double height) {
        if (height < 2 || !float.IsFinite(db) || db <= -60) return 0;
        if (db >= 0) return height;
        // Reserve a full pixel for the clip indicator, also at 42 DIP.
        return Math.Min(Math.Min(height - 1, Math.Round(height * .98)), Math.Round(height * .98 * (db + 60) / 60));
    }

    internal void Update(float left, float right, float decay) {
        float nextL = Math.Max(Left - decay, float.IsFinite(left) ? left : -60);
        float nextR = Math.Max(Right - decay, float.IsFinite(right) ? right : -60);
        if (Left == nextL && Right == nextR) return;
        double height = Bounds.Height;
        if (HeightFor(Left, height) != HeightFor(nextL, height) ||
            HeightFor(Right, height) != HeightFor(nextR, height)) InvalidateVisual();
        Left = nextL;
        Right = nextR;
    }

    public override void Render(DrawingContext context) {
        base.Render(context);
        var h = Bounds.Height;
        var width = (Bounds.Width - 1) / 2;
        if (width <= 0 || h < 2) return;
        double warn = Math.Round(h * .875);
        double clip = Math.Min(h - 1, Math.Round(h * .98));
        void Channel(double x, float db) {
            double level = HeightFor(db, h);
            context.DrawRectangle(Well, null, new Rect(x, 0, width, h));
            if (level <= 0) return;
            double green = Math.Min(level, warn);
            context.DrawRectangle(Signal, null, new Rect(x, h - green, width, green));
            if (level <= warn) return;
            double amber = Math.Min(level, clip);
            context.DrawRectangle(Warning, null, new Rect(x, h - amber, width, amber - warn));
            if (level > clip) context.DrawRectangle(Limit, null, new Rect(x, 0, width, h - clip));
        }
        Channel(0, Left);
        Channel(width + 1, Right);
        // One gap across both channels, anchored to the bottom. Leave the clip
        // cap untouched even when the track height is a multiple of five.
        double lit = HeightFor(Math.Max(Left, Right), h);
        for (double dip = 5; dip <= Math.Min(lit, clip); dip += 5)
            context.DrawRectangle(Well, null, new Rect(0, h - dip, Bounds.Width, 1));
    }
}
