using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using OpenUtau.Core.Ustx;
using UTvTU.Next.Theming;

namespace OpenUtau.App.Controls;

// Tick coordinates match the arrangement ruler, including fractional scroll.
public sealed class SectionLane : Control {
    public static readonly StyledProperty<double> TickWidthProperty =
        AvaloniaProperty.Register<SectionLane, double>(nameof(TickWidth));
    public static readonly StyledProperty<double> TickOffsetProperty =
        AvaloniaProperty.Register<SectionLane, double>(nameof(TickOffset));
    public double TickWidth {
        get => GetValue(TickWidthProperty);
        set => SetValue(TickWidthProperty, value);
    }
    public double TickOffset {
        get => GetValue(TickOffsetProperty);
        set => SetValue(TickOffsetProperty, value);
    }
    USection[] items = Array.Empty<USection>();
    int left, right;
    internal event Action<USection, bool>? Activated;

    static SectionLane() => AffectsRender<SectionLane>(TickWidthProperty, TickOffsetProperty);

    public SectionLane() {
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    internal void Update(USection[] sections, int start, int end) {
        items = sections;
        left = start;
        right = end;
        InvalidateVisual();
    }

    internal USection? At(double x) {
        if (TickWidth <= 0) return null;
        double tick = x / TickWidth + TickOffset;
        return items.LastOrDefault(s => s.Start <= tick && tick < s.End);
    }

    public override void Render(DrawingContext context) {
        base.Render(context);
        if (TickWidth <= 0 || Bounds.Height < 4) return;
        var selected = this.Brush(NextColor.StudioAction);
        var panel = this.Brush(NextColor.StudioPanel);
        var normal = this.Brush(NextColor.StudioText);
        var on = this.Brush(NextColor.OnPrimary);
        context.DrawRectangle(this.Brush(NextColor.StudioCanvas), null, new Rect(Bounds.Size));
        foreach (var item in items) {
            double x = (item.Start - TickOffset) * TickWidth;
            double end = (item.End - TickOffset) * TickWidth;
            if (end <= 0 || x >= Bounds.Width) continue;
            double start = Math.Max(0, x);
            var rect = new Rect(start, 1, Math.Max(1, Math.Min(Bounds.Width, end) - start - 1), Bounds.Height - 2);
            bool active = item.Start == left && item.End == right;
            context.DrawRectangle(active ? selected : panel, null, rect);
            if (!active) context.DrawRectangle(selected, null, new Rect(start, 1, 2, rect.Height));
            if (rect.Width < 12) continue;
            using (context.PushClip(rect))
                TextLayoutCache.Get(item.Name, active ? on : normal, 11).Draw(context, new Point(start + 7, 4));
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e) {
        base.OnPointerPressed(e);
        var p = e.GetCurrentPoint(this);
        if ((p.Properties.IsLeftButtonPressed || p.Properties.IsRightButtonPressed) &&
                At(p.Position.X) is { } item) {
            e.Handled = true;
            Activated?.Invoke(item, p.Properties.IsRightButtonPressed);
        }
    }
}
