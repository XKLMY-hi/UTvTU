using System;
using Avalonia;
using Avalonia.Media;

namespace OpenUtau.App.Controls;

/// <summary>One fixed-size drawing surface per strip. Levels never enter layout.</summary>
public sealed class MixerStereoMeter : StereoMeterControl {
    internal MixerMeter Left { get; } = new();
    internal MixerMeter Right { get; } = new();
    internal double PeakDb => Math.Max(Left.PeakDb, Right.PeakDb);
    internal Rect WellAt(bool right) {
        double width = Math.Max(0, (Bounds.Width - 1) / 2);
        return new Rect(right ? width + 1 : 0, 0, width, Bounds.Height);
    }

    internal Rect SignalAt(bool right) {
        var well = WellAt(right);
        double height = Math.Round((right ? Right : Left).Fraction * well.Height);
        height = Math.Min(well.Height, height);
        return new Rect(well.X, well.Bottom - height, well.Width, height);
    }

    internal void Reset() {
        Left.Reset();
        Right.Reset();
        InvalidateVisual();
    }

    internal void Push((float Left, float Right) db) {
        bool changed = Update(Left, db.Left);
        changed |= Update(Right, db.Right);
        if (changed) InvalidateVisual();
    }

    static bool Update(MixerMeter meter, float sample) {
        double level = meter.LevelDb, peak = meter.PeakDb;
        meter.Push(sample);
        return level != meter.LevelDb || peak != meter.PeakDb;
    }

    public override void Render(DrawingContext context) {
        if (Bounds.Width <= 1 || Bounds.Height < 2) return;
        DrawChannel(context, Left, false);
        DrawChannel(context, Right, true);
    }

    void DrawChannel(DrawingContext context, MixerMeter channel, bool right) {
        var well = WellAt(right);
        var signal = SignalAt(right);
        const double radius = MixerMetrics.MeterCornerRadius;
        context.DrawRectangle(Well, null, well, radius, radius);
        if (signal.Height > 0) {
            context.DrawRectangle(Signal, null, signal, radius, radius);
            double warning = Math.Round(well.Height * .1); // -6 dBFS
            if (signal.Top < warning)
                context.DrawRectangle(Warning, null, new Rect(signal.X, signal.Top, signal.Width, warning - signal.Top));
        }
        if (channel.PeakDb <= MixerMeter.MinDb) return;
        var brush = channel.PeakDb >= 0 ? Limit : channel.PeakDb >= -6 ? Warning : Signal;
        double y = Math.Clamp(Math.Round((1 - channel.PeakFraction) * well.Height), 0, well.Height - 2);
        context.DrawRectangle(brush, null, new Rect(well.X, y, well.Width, 2));
    }
}
