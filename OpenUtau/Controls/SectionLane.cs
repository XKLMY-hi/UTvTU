using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;
using UTvTU.Next.Theming;

namespace OpenUtau.App.Controls;

// Tick coordinates match the arrangement ruler, including fractional scroll.
public abstract class ArrangementLabelLane : Control {
    public static readonly StyledProperty<double> TickWidthProperty =
        AvaloniaProperty.Register<ArrangementLabelLane, double>(nameof(TickWidth));
    public static readonly StyledProperty<double> TickOffsetProperty =
        AvaloniaProperty.Register<ArrangementLabelLane, double>(nameof(TickOffset));
    public double TickWidth {
        get => GetValue(TickWidthProperty);
        set => SetValue(TickWidthProperty, value);
    }
    public double TickOffset {
        get => GetValue(TickOffsetProperty);
        set => SetValue(TickOffsetProperty, value);
    }
    int left, right;
    static ArrangementLabelLane() => AffectsRender<ArrangementLabelLane>(TickWidthProperty, TickOffsetProperty);

    protected ArrangementLabelLane() {
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    protected void Refresh(int start, int end) {
        left = start;
        right = end;
        InvalidateVisual();
    }

    protected abstract int Count { get; }
    protected abstract (int Start, int End, string Name) Label(int index);
    protected virtual int FirstVisible => 0;
    protected virtual int PastVisible => Count;
    protected double TickAt(double x) => x / TickWidth + TickOffset;

    public override void Render(DrawingContext context) {
        base.Render(context);
        if (TickWidth <= 0 || Bounds.Height < 4) return;
        var selected = this.Brush(NextColor.StudioAction);
        var panel = this.Brush(NextColor.StudioPanel);
        var normal = this.Brush(NextColor.StudioText);
        var on = this.Brush(NextColor.OnPrimary);
        context.DrawRectangle(this.Brush(NextColor.StudioCanvas), null, new Rect(Bounds.Size));
        int past = PastVisible;
        for (int i = FirstVisible; i < past; ++i) {
            var item = Label(i);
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

}

public sealed class SectionLane : ArrangementLabelLane {
    USection[] items = [];
    internal event Action<USection, bool>? Activated;

    internal void Update(USection[] sections, int start, int end) {
        items = sections;
        Refresh(start, end);
    }

    internal USection? At(double x) {
        if (TickWidth <= 0) return null;
        double tick = TickAt(x);
        return items.LastOrDefault(s => s.Start <= tick && tick < s.End);
    }

    protected override int Count => items.Length;
    protected override (int Start, int End, string Name) Label(int index) {
        var item = items[index];
        return (item.Start, item.End, item.Name);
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

public sealed class ChordLane : ArrangementLabelLane {
    UChordChart chart = UChordChart.Empty;
    bool flats;
    string[] names = [];
    internal event Action<int, UChord?, bool>? Activated;

    internal void Update(UChordChart value, int key, int start, int end) {
        bool useFlats = ChordSymbols.PreferFlats(key, value.Scale);
        if (value != chart || flats != useFlats) {
            chart = value;
            flats = useFlats;
            names = value.Events.Select(chord => ChordSymbols.Name(chord, flats)).ToArray();
        }
        Refresh(start, end);
    }

    protected override int Count => chart.Events.Count;
    protected override int FirstVisible => chart.FirstAfter((int)TickOffset);
    protected override int PastVisible => Math.Min(Count, chart.FirstAfter(
        (int)Math.Min(int.MaxValue, TickAt(Bounds.Width))) + 1);

    protected override (int Start, int End, string Name) Label(int index) {
        var item = chart.Events[index];
        return (item.Start, item.End, names[index]);
    }

    internal UChord? At(double x) => TickWidth <= 0 ? null : chart.At((int)Math.Floor(TickAt(x)));

    protected override void OnPointerPressed(PointerPressedEventArgs e) {
        base.OnPointerPressed(e);
        var p = e.GetCurrentPoint(this);
        if (TickWidth <= 0 || !(p.Properties.IsLeftButtonPressed || p.Properties.IsRightButtonPressed)) return;
        var tick = TickAt(p.Position.X);
        if (tick < 0 || tick >= int.MaxValue) return;
        e.Handled = true;
        Activated?.Invoke((int)tick, At(p.Position.X), p.Properties.IsRightButtonPressed || e.ClickCount > 1);
    }
}
