using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using OpenUtau.Core.Ustx;
using UTvTU.Next.Theming;

namespace OpenUtau.App.Controls;

/// <summary>Beat-aligned envelope editor. Keep the gesture private until release.
/// Moving, cancelling, or losing capture can never create half an undo step.</summary>
public sealed class AutomationLane : Control {
    public static readonly StyledProperty<double> TickWidthProperty =
        AvaloniaProperty.Register<AutomationLane, double>(nameof(TickWidth));
    public static readonly StyledProperty<double> TickOffsetProperty =
        AvaloniaProperty.Register<AutomationLane, double>(nameof(TickOffset));
    public double TickWidth {
        get => GetValue(TickWidthProperty);
        set => SetValue(TickWidthProperty, value);
    }
    public double TickOffset {
        get => GetValue(TickOffsetProperty);
        set => SetValue(TickOffsetProperty, value);
    }

    internal UTrack? Track { get; private set; }
    internal AutomationParameter Parameter { get; private set; }
    internal Func<int, int>? Snap { get; set; }
    internal event Action<UTrack, UTrackAutomation>? Committed;
    internal event Action? SelectionChanged;
    internal event Action? CloseRequested;

    UTrackAutomation data = UTrackAutomation.Empty;
    IReadOnlyList<AutomationPoint> Points => draft ?? data.Lane(Parameter);
    int selected = -1;
    AutomationPoint[]? draft;
    IPointer? pointer;
    Point origin;
    bool moved, shifted;
    internal bool Editing => draft != null;
    internal AutomationPoint? Selected => selected >= 0 && selected < Points.Count ? Points[selected] : null;

    static AutomationLane() => AffectsRender<AutomationLane>(TickWidthProperty, TickOffsetProperty);
    public AutomationLane() {
        ClipToBounds = Focusable = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        DetachedFromVisualTree += (_, _) => Cancel();
    }

    internal void ShowLane(UTrack? track, AutomationParameter parameter) {
        Cancel();
        bool same = Track == track && parameter == Parameter;
        Track = track;
        Parameter = parameter;
        data = track?.Automation ?? UTrackAutomation.Empty;
        Select(same && selected < Points.Count ? selected : -1);
    }

    void Select(int index) {
        selected = index;
        SelectionChanged?.Invoke();
        InvalidateVisual();
    }

    internal double X(int tick) => (tick - TickOffset) * TickWidth;
    const double MarginY = 8;
    double HeightY => Math.Max(1, Bounds.Height - 2 * MarginY);
    internal double Y(double value) {
        // Reserve more vertical resolution around unity than at the noise floor.
        double offset = Parameter == AutomationParameter.Pan ? value / 100 :
            value >= 0 ? value / 12 : -Math.Sqrt(-value / 60);
        return MarginY + HeightY * (.5 - .5 * offset);
    }
    internal double Value(double y) {
        double offset = Math.Clamp(1 - 2 * (y - MarginY) / HeightY, -1, 1);
        if (Math.Abs(y - Y(0)) <= 1.5) return 0;
        return Parameter == AutomationParameter.Pan ? Math.Round(offset * 100) :
            Math.Round(offset >= 0 ? offset * 12 : -60 * offset * offset, 1);
    }

    int AtX(double x, bool bypass) {
        int tick = (int)Math.Clamp(Math.Round(x / TickWidth + TickOffset), 0, int.MaxValue - 1);
        return bypass || Snap == null ? tick : Math.Max(0, Snap(tick));
    }
    int IndexAt(double tick) {
        var points = Points;
        int lo = 0, hi = points.Count;
        while (lo < hi) {
            int i = lo + (hi - lo) / 2;
            if (points[i].Tick < tick) lo = i + 1;
            else hi = i;
        }
        return lo;
    }
    int Hit(Point pos) {
        int result = -1;
        double best = 64;
        for (int i = IndexAt(TickOffset + (pos.X - 8) / TickWidth); i < Points.Count; ++i) {
            var p = Points[i];
            double dx = X(p.Tick) - pos.X, dy = Y(p.Value) - pos.Y;
            if (dx > 8) break;
            double distance = dx * dx + dy * dy;
            if (distance <= best) { best = distance; result = i; }
        }
        return result;
    }

    internal void Begin(Point pos, bool bypass) {
        if (Track == null || TickWidth <= 0 || Editing) return;
        origin = pos;
        moved = shifted = false;
        int index = Hit(pos);
        var points = Points.ToList();
        if (index < 0) {
            int tick = AtX(pos.X, bypass);
            index = IndexAt(tick);
            var point = new AutomationPoint(tick, Value(pos.Y));
            if (index < points.Count && points[index].Tick == tick) points[index] = point;
            else points.Insert(index, point);
        }
        draft = points.ToArray();
        Select(index);
    }
    int Constrain(int tick) => Math.Clamp(tick, selected > 0 ? Points[selected - 1].Tick + 1 : 0,
        selected + 1 < Points.Count ? Points[selected + 1].Tick - 1 : int.MaxValue);
    internal void Drag(Point pos, bool bypass) {
        if (draft == null || TickWidth <= 0 || (!moved && Math.Abs(pos.X - origin.X) < 2 && Math.Abs(pos.Y - origin.Y) < 2)) return;
        moved = true;
        int tick = Math.Abs(pos.X - origin.X) < 2 && !shifted ? draft[selected].Tick : Constrain(AtX(pos.X, bypass));
        shifted |= Math.Abs(pos.X - origin.X) >= 2;
        draft[selected] = new AutomationPoint(tick, Value(pos.Y));
        Select(selected);
    }
    void Release() {
        var p = pointer;
        pointer = null;
        draft = null;
        if (p?.Captured == this) p.Capture(null);
    }
    internal void End() {
        if (draft is not { } change) return;
        Release();
        Submit(change);
    }
    internal void Cancel() {
        if (!Editing) return;
        Release();
        Select(-1);
    }
    void Submit(IReadOnlyList<AutomationPoint> points) {
        if (Track is not { } target || !ReferenceEquals(data, target.Automation)) {
            ShowLane(Track, Parameter);
            return;
        }
        if (!data.Lane(Parameter).SequenceEqual(points))
            Committed?.Invoke(target, data.With(Parameter, points));
        ShowLane(Track, Parameter);
    }
    internal bool ReplaceSelected(int tick, double value) {
        var (min, max) = UTrackAutomation.Limits(Parameter);
        if (Editing || Selected == null || !double.IsFinite(value) || value < min || value > max ||
                Constrain(tick) != tick) return false;
        var copy = Points.ToArray();
        copy[selected] = new(tick, value);
        Submit(copy);
        return true;
    }
    internal void DeleteSelected() {
        if (Editing || Selected == null) return;
        var copy = Points.ToList();
        copy.RemoveAt(selected);
        selected = -1;
        Submit(copy);
    }
    internal void ClearLane() {
        Cancel();
        Submit([]);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e) {
        base.OnPointerPressed(e);
        if (Track == null || TickWidth <= 0 || Editing) return;
        Focus();
        var point = e.GetCurrentPoint(this);
        if (point.Properties.IsRightButtonPressed) {
            Select(Hit(point.Position));
            DeleteSelected();
        } else if (point.Properties.IsLeftButtonPressed) {
            Begin(point.Position, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            pointer = e.Pointer;
            pointer.Capture(this);
        } else return;
        e.Handled = true;
    }
    protected override void OnPointerMoved(PointerEventArgs e) {
        base.OnPointerMoved(e);
        if (e.Pointer == pointer) {
            Drag(e.GetPosition(this), e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            e.Handled = true;
        }
    }
    protected override void OnPointerReleased(PointerReleasedEventArgs e) {
        base.OnPointerReleased(e);
        if (e.Pointer == pointer && e.InitialPressMouseButton == MouseButton.Left) {
            Drag(e.GetPosition(this), e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            End();
            e.Handled = true;
        }
    }
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) {
        base.OnPointerCaptureLost(e);
        if (e.Pointer == pointer) Cancel();
    }
    internal static bool Consumes(Key key) => key is Key.Left or Key.Right or Key.Home or Key.End or
        Key.Up or Key.Down or Key.Delete or Key.Back or Key.Escape;
    protected override void OnKeyDown(KeyEventArgs e) {
        base.OnKeyDown(e);
        if ((e.KeyModifiers & ~KeyModifiers.Shift) != 0 || !Consumes(e.Key)) return;
        e.Handled = true;
        if (e.Key == Key.Escape) {
            if (Editing) Cancel();
            else CloseRequested?.Invoke();
        }
        if (Editing || Points.Count == 0) return;
        switch (e.Key) {
            case Key.Left: Select(Math.Max(0, selected - 1)); break;
            case Key.Right: Select(Math.Min(Points.Count - 1, selected + 1)); break;
            case Key.Home: Select(0); break;
            case Key.End: Select(Points.Count - 1); break;
            case Key.Delete: case Key.Back: DeleteSelected(); break;
            case Key.Up: case Key.Down:
                if (Selected is not { } item) break;
                var (min, max) = UTrackAutomation.Limits(Parameter);
                double step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? .1 : 1;
                ReplaceSelected(item.Tick, Math.Clamp(Math.Round(item.Value + (e.Key == Key.Up ? step : -step), 2), min, max));
                break;
        }
    }

    public override void Render(DrawingContext context) {
        base.Render(context);
        double w = Bounds.Width, h = Bounds.Height;
        if (TickWidth <= 0 || w < 1 || h <= MarginY * 2 || Track == null) return;
        var paper = this.Brush(NextColor.StudioCanvas);
        var ink = this.Brush(NextColor.StudioText);
        var accent = this.Brush(NextColor.StudioAction);
        var thin = new Pen(this.Brush(NextColor.GridMajor), 1);
        var line = new Pen(accent, 1.6);
        context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));
        context.DrawLine(thin, new Point(0, Y(0)), new Point(w, Y(0)));
        var points = Points;
        int first = IndexAt(TickOffset - 8 / TickWidth);
        int last = Math.Min(points.Count - 1, IndexAt(TickOffset + (w + 8) / TickWidth));
        if (points.Count == 0) {
            context.DrawLine(line, new Point(0, Y(0)), new Point(w, Y(0)));
            var hint = TextLayoutCache.Get(ThemeManager.GetString("automation.hint"), this.Brush(NextColor.StudioMuted), 11);
            hint.Draw(context, new Point(10, 6));
            return;
        }
        int start = Math.Max(0, first - 1);
        var a = points[start];
        if (X(a.Tick) > 0) context.DrawLine(line, new(0, Y(a.Value)), new(Math.Min(w, X(a.Tick)), Y(a.Value)));
        for (int i = start + 1; i <= last; ++i) {
            var b = points[i];
            double left = X(a.Tick), right = X(b.Tick);
            double x = Math.Max(0, left), end = Math.Min(w, right);
            if (x < end) {
                // The screen scale is nonlinear in dB. Sample only the visible
                // interval so the trace agrees with the audible straight dB ramp.
                double slope = (b.Value - a.Value) / (right - left);
                Point At(double u) => new(u, Y(a.Value + slope * (u - left)));
                var prev = At(x);
                double step = Parameter == AutomationParameter.Pan ? w : 6;
                while (x < end) {
                    x = Math.Min(x + step, end);
                    var next = At(x);
                    context.DrawLine(line, prev, next);
                    prev = next;
                }
            }
            a = b;
        }
        if (X(a.Tick) < w) context.DrawLine(line, new(Math.Max(0, X(a.Tick)), Y(a.Value)), new(w, Y(a.Value)));
        for (int i = first; i <= last; ++i) {
            var point = points[i];
            double radius = i == selected ? 5 : 3.5;
            context.DrawEllipse(i == selected ? ink : paper, line, new(X(point.Tick), Y(point.Value)), radius, radius);
        }
        if (Selected is { } current && X(current.Tick) >= 0 && X(current.Tick) <= w) {
            string value = Parameter == AutomationParameter.Volume ? $"{current.Value:+0.0;-0.0;0.0} dB" :
                $"{current.Value:+0.#;-0.#;0}%";
            var label = TextLayoutCache.Get($"{current.Tick}  ·  {value}", ink, 11);
            double x = Math.Clamp(X(current.Tick) + 10, 3, Math.Max(3, w - label.Width - 10));
            double y = Y(current.Value) < h / 2 ? Math.Min(h - 19, Y(current.Value) + 9) : Math.Max(1, Y(current.Value) - 25);
            context.DrawRectangle(paper, thin, new Rect(x - 3, y - 1, label.Width + 7, 18), 3, 3);
            label.Draw(context, new Point(x, y));
        }
    }
}
