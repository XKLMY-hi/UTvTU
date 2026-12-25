using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using UTvTU.Next.Theming;

namespace UTvTU.Next.Editor;

// The scroll extent represents the whole song. Only visible bars and clips produce drawing calls.
internal sealed class ArrangementLayer : Control {
    readonly IProjectSession session;
    readonly bool ruler;
    internal ArrangementLayer(IProjectSession session, bool ruler) {
        this.session = session;
        this.ruler = ruler;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }
    internal const int Lane = 80;
    internal Arrangement? Song;
    internal double Scale;
    internal Rect Viewport;

    public override void Render(DrawingContext context) {
        base.Render(context);
        if (Song == null || Scale <= 0 || Viewport.Width <= 0) return;
        var grid = new Pen(this.Brush(NextColor.Line));
        var ink = this.Brush(NextColor.StudioMuted);
        var type = new Typeface("HarmonyOS Sans SC");
        void Text(string label, Point origin, IBrush color) => context.DrawText(
            new FormattedText(label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, type, 12, color), origin);
        var left = Viewport.Left;
        var right = Viewport.Right;
        int lo = 0, hi = 1;
        while (hi < 1_048_576 && session.BarStart(hi) * Scale < left) hi *= 2;
        while (lo + 1 < hi) {
            int mid = (lo + hi) / 2;
            if (session.BarStart(mid) * Scale < left) lo = mid;
            else hi = mid;
        }
        double last = double.NegativeInfinity;
        for (int bar = lo; bar <= 1_048_576; bar++) {
            double x = session.BarStart(bar) * Scale;
            if (x > right || x <= last) break;
            if (ruler) Text((bar + 1).ToString(), new Point(x + 6, 10), ink);
            else context.DrawLine(grid, new Point(x, Viewport.Top), new Point(x, Viewport.Bottom));
            last = x;
        }
        if (ruler) return;
        for (int i = (int)(Viewport.Top / Lane); i * Lane < Viewport.Bottom; i++) {
            context.DrawLine(grid, new Point(left, i * Lane), new Point(right, i * Lane));
        }
        var surface = this.Brush(NextColor.Selection);
        var wave = this.Brush(NextColor.StudioTab);
        var label = this.Brush(NextColor.OnSelection);
        foreach (var clip in Song.Clips) {
            var rect = new Rect(clip.Position * Scale, clip.Track * Lane + 4, Math.Max(1, clip.Duration * Scale - 2), Lane - 8);
            if (!rect.Intersects(Viewport)) continue;
            context.DrawRectangle(clip.Audio ? wave : surface, null, rect, 6, 6);
            using (context.PushClip(rect)) {
                Text(clip.Name, new Point(rect.X + 10, rect.Y + 8), clip.Audio ? this.Brush(NextColor.StudioText) : label);
            }
        }
    }
}
