using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using OpenUtau.Core.Ustx;
using UTvTU.Next.Theming;

namespace OpenUtau.App.Controls;

// Piano-roll timing and pitch are shared. The thinner line remains visible
// on unisons, and the playback position has no effect on the transport.
public sealed class VocalVersionPreview : Control {
    VocalTakeNote[] current = [], saved = [];
    int start, end, min, max;
    double cursor = double.NaN;

    public VocalVersionPreview() {
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    internal void Set(VocalTakeNote[] a, VocalTake take) {
        current = a;
        saved = take.Notes.ToArray();
        (start, end) = (take.Start, take.End);
        var tones = current.Concat(saved).Select(n => n.Tone);
        (min, max) = (tones.Min() - 1, tones.Max() + 1);
        Seek(double.NaN);
    }

    internal void Seek(double tick) {
        cursor = tick;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context) {
        base.Render(context);
        if (end <= start || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        double dx = Bounds.Width / (end - start);
        double dy = Bounds.Height / (max - min);
        var grid = this.Brush(NextColor.StudioPanel);
        var fg = this.Brush(NextColor.StudioAction);
        var muted = this.Brush(NextColor.StudioMuted);
        double y(int pitch) => (max - pitch) * dy;
        for (int pitch = min; pitch <= max; ++pitch)
            if (pitch % 12 == 0 || (pitch % 12 == 7 && dy > 4))
                context.DrawRectangle(grid, null, new Rect(0, y(pitch), Bounds.Width, 1));
        void Draw(VocalTakeNote[] notes, IBrush brush, double height) {
            foreach (var n in notes) {
                double x = (n.Start - start) * dx;
                context.DrawRectangle(brush, null, new Rect(x, y(n.Tone) - height * .5,
                    Math.Max(1, n.Length * dx - 1), height));
            }
        }
        double h = Math.Clamp(dy * .82, 3, 11);
        Draw(current, muted, h);
        Draw(saved, fg, h * .52);
        if (cursor >= start && cursor <= end)
            context.DrawRectangle(fg, null, new Rect((cursor - start) * dx, 0, 1.5, Bounds.Height));
    }
}
