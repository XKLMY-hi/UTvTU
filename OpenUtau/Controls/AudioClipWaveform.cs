using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using UTvTU.Next.Theming;

namespace OpenUtau.App.Controls;

/// <summary>Clip-local overview. All horizontal coordinates are relative to the
/// draft's proposed output length. Selecting time never writes a project edit.</summary>
internal sealed class AudioClipWaveform : Control {
    const int Header = 24;
    ClipEnvelope? peaks;
    StreamGeometry? lines, overloads;
    Size rendered;
    double duration, gain;
    bool reverse;
    double play = -1;
    (double Start, double End) range;
    double? drag;
    double tip;

    internal Action<double>? Seek;
    internal Action<double, double>? Select;
    internal bool HasEnvelope => peaks != null;
    internal double Seconds => duration;
    internal (double Start, double End) Range => range;
    internal double Playhead => play;

    public AudioClipWaveform() {
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Ibeam);
        Focusable = true;
    }

    internal void Use(ClipEnvelope envelope) {
        peaks = envelope;
        lines = null;
        InvalidateVisual();
    }

    internal void SetPreview(double seconds, double db, bool reversed) {
        if (duration == seconds && gain == db && reverse == reversed) return;
        if (gain != db || reverse != reversed) lines = null;
        (duration, gain, reverse) = (Math.Max(0, seconds), db, reversed);
        InvalidateVisual();
    }

    internal void SetTime(double start, double end, double position) {
        var next = (Math.Clamp(start, 0, 1), Math.Clamp(end, 0, 1));
        position = position is >= 0 and <= 1 ? position : -1;
        if (range == next && play == position) return;
        range = next;
        play = position;
        InvalidateVisual();
    }

    double Relative(PointerEventArgs args) => Math.Clamp(args.GetPosition(this).X / Math.Max(1, Bounds.Width), 0, 1);
    protected override void OnPointerPressed(PointerPressedEventArgs e) {
        base.OnPointerPressed(e);
        if (duration <= 0 || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();
        drag = tip = Relative(e);
        e.Pointer.Capture(this);
        e.Handled = true;
    }
    protected override void OnPointerMoved(PointerEventArgs e) {
        base.OnPointerMoved(e);
        if (drag == null) return;
        tip = Relative(e);
        InvalidateVisual();
        e.Handled = true;
    }
    protected override void OnPointerReleased(PointerReleasedEventArgs e) {
        base.OnPointerReleased(e);
        if (drag is not { } start || e.InitialPressMouseButton != MouseButton.Left) return;
        double end = Relative(e);
        drag = null;
        e.Pointer.Capture(null);
        if (Math.Abs(start - end) * Bounds.Width < 3) Seek?.Invoke(end);
        else Select?.Invoke(Math.Min(start, end), Math.Max(start, end));
        InvalidateVisual();
        e.Handled = true;
    }
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) {
        base.OnPointerCaptureLost(e);
        drag = null;
        InvalidateVisual();
    }

    static void Vertical(StreamGeometryContext stream, double x, double top, double bottom) {
        stream.BeginFigure(new Point(x, top), false);
        stream.LineTo(new Point(x, bottom));
        stream.EndFigure(false);
    }

    // The geometry stays valid as the playhead moves. Only a gain/direction
    // change, a resize, or a new envelope incurs the per-column work.
    void BuildLines(ClipEnvelope envelope, double channelHeight) {
        lines = new StreamGeometry();
        overloads = new StreamGeometry();
        rendered = Bounds.Size;
        int width = Math.Clamp((int)Bounds.Width, 1, 8192);
        float scale = (float)Math.Pow(10, gain / 20);
        using var main = lines.Open();
        using var warning = overloads.Open();
        for (int c = 0; c < envelope.Channels; ++c) {
            double center = Header + channelHeight * (c + .5);
            double amplitude = channelHeight * .44;
            for (int x = 0; x < width; ++x) {
                var p = envelope.At(x, width, c, scale, reverse);
                double top = center - Math.Min(1, p.Max) * amplitude;
                double bottom = center - Math.Max(-1, p.Min) * amplitude;
                double px = (x + .5) * Bounds.Width / width;
                if (bottom > top) Vertical(main, px, top, bottom);
                if (p.Max > 1) Vertical(warning, px, top, top + 3);
                if (p.Min < -1) Vertical(warning, px, bottom - 3, bottom);
            }
        }
    }

    public override void Render(DrawingContext context) {
        double width = Bounds.Width, height = Bounds.Height;
        if (width < 2 || height <= Header + 4 || duration <= 0) return;
        IBrush Color(NextColor key) => this.Brush(key);
        var ink = Color(NextColor.StudioMuted);
        var grid = new Pen(Color(NextColor.GridMinor));
        var center = new Pen(Color(NextColor.GridMajor));
        context.DrawRectangle(Color(NextColor.StudioCanvas), null, new Rect(Bounds.Size));
        context.DrawRectangle(Color(NextColor.Ruler), null, new Rect(0, 0, width, Header));
        var selection = drag is { } origin ? (Math.Min(origin, tip), Math.Max(origin, tip)) : range;
        if (selection.Item2 > selection.Item1) {
            using var layer = context.PushOpacity(.28);
            context.DrawRectangle(Color(NextColor.ExpressionLine), null,
                new Rect(selection.Item1 * width, 0, width * (selection.Item2 - selection.Item1), height));
        }
        double ideal = duration * 90 / width;
        double unit = Math.Pow(10, Math.Floor(Math.Log10(ideal)));
        double step = unit * ((ideal / unit) switch { <= 1 => 1, <= 2 => 2, <= 5 => 5, _ => 10 });
        for (int n = 0; n * step < duration; ++n) {
            double seconds = n * step;
            double x = seconds / duration * width;
            context.DrawLine(grid, new Point(x, Header - 4), new Point(x, height));
            string label = seconds.ToString("0.###", CultureInfo.CurrentCulture) + " s";
            var layout = TextLayoutCache.Get(label, ink, 11);
            if (x + layout.Width + 4 < width) layout.Draw(context, new Point(x + 4, 4));
        }
        if (peaks != null) {
            double channelHeight = (height - Header) / peaks.Channels;
            for (int c = 0; c < peaks.Channels; ++c) {
                double y = Header + channelHeight * (c + .5);
                context.DrawLine(center, new Point(0, y), new Point(width, y));
                if (peaks.Channels > 1)
                    TextLayoutCache.Get(c == 0 ? "L" : "R", ink, 10).Draw(context, new Point(4, Header + c * channelHeight));
            }
            if (lines == null || rendered != Bounds.Size) BuildLines(peaks, channelHeight);
            double stroke = Math.Max(1, width / 8192);
            context.DrawGeometry(null, new Pen(Color(NextColor.ExpressionLine), stroke), lines!);
            context.DrawGeometry(null, new Pen(Color(NextColor.MeterClip), stroke), overloads!);
        }
        if (play >= 0) {
            double x = Math.Clamp(play * width, .5, width - .5);
            context.DrawLine(new Pen(Color(NextColor.StudioText)), new Point(x, 0), new Point(x, height));
        }
    }
}
