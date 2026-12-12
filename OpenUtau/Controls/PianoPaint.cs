using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Media;
using UTvTU.Next.Theming;

namespace OpenUtau.App.Controls;

// One set per canvas and variant. Resolve resources outside the individual note/phoneme loops.
internal sealed class PianoPaint {
    static readonly ConditionalWeakTable<Control, PianoPaint> cache = new();

    internal static PianoPaint For(Control view) => cache.GetValue(view, static c => new PianoPaint(c));

    internal readonly IBrush Note, Selected, Ink, Warning, Pitch, Parameter, Point, Canvas, Text, Muted, Fill;
    internal readonly IPen Error, PitchLine, FinalLine, Detail, Grid, RealCurve, Driven;
    internal readonly IPen[] NormalLines, SelectedLines;

    PianoPaint(Control view) {
        Note = view.Brush(NextColor.Note);
        Selected = view.Brush(NextColor.NoteSelected);
        Ink = view.Brush(NextColor.NoteInk);
        Warning = view.Brush(NextColor.Warning);
        Pitch = view.Brush(NextColor.Pitch);
        Parameter = view.Brush(NextColor.Parameter);
        Point = view.Brush(NextColor.ParameterPoint);
        Canvas = view.Brush(NextColor.StudioCanvas);
        Text = view.Brush(NextColor.StudioText);
        Muted = view.Brush(NextColor.StudioMuted);
        Fill = view.Brush(NextColor.SelectionFill);
        Error = new Pen(Warning);
        PitchLine = new Pen(Pitch, 1.5);
        FinalLine = new Pen(view.Brush(NextColor.FinalPitch), 1.5);
        Detail = new Pen(Muted);
        Grid = new Pen(view.Brush(NextColor.GridBar));
        RealCurve = new Pen(Point, 1, DashStyle.Dash);
        Driven = new Pen(FinalLine.Brush, 1.5, new DashStyle(new double[] { 3, 2 }, 0));
        NormalLines = [new Pen(Parameter), new Pen(Parameter, 2), new Pen(Parameter, 3)];
        SelectedLines = [new Pen(Selected), new Pen(Selected, 2), new Pen(Selected, 3)];
        view.ActualThemeVariantChanged += Invalidate;
    }

    static void Invalidate(object? sender, System.EventArgs args) {
        if (sender is Control view) {
            view.ActualThemeVariantChanged -= Invalidate;
            cache.Remove(view);
            view.InvalidateVisual();
        }
    }
}
