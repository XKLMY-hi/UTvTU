using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using OpenUtau.Core.Editing;
using UTvTU.Next.Theming;

namespace OpenUtau.App.Controls;

// Both lines share absolute pitch and timing. A thin lead contour remains
// visible behind the new voice even on a unison double.
public sealed class HarmonyPreview : Control {
    VocalHarmony? plan;
    int min, max, from, to;

    public HarmonyPreview() {
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    internal void Set(VocalHarmony? value) {
        plan = value;
        if (value != null) {
            min = Math.Min(value.Lowest, value.Notes.Min(n => n.Lead)) - 1;
            max = Math.Max(value.Highest, value.Notes.Max(n => n.Lead)) + 1;
            from = value.Notes[0].Position;
            to = value.Notes[^1].Position + value.Notes[^1].Length;
        }
        InvalidateVisual();
    }

    public override void Render(DrawingContext context) {
        base.Render(context);
        if (plan == null || Bounds.Width < 1 || Bounds.Height < 1 || to <= from) return;
        var lead = this.Brush(NextColor.StudioMuted);
        var harmony = this.Brush(NextColor.StudioAction);
        var grid = this.Brush(NextColor.StudioPanel);
        double step = Bounds.Height / (max - min);
        double tick = Bounds.Width / (to - from);
        double Y(int pitch) => (max - pitch) * step;
        double h = Math.Clamp(step * .75, 2, 9);
        for (int i = min; i <= max; i++) {
            if (i % 12 == 0 || (step > 6 && i % 12 == 7))
                context.DrawRectangle(grid, null, new Rect(0, Y(i), Bounds.Width, 1));
        }
        foreach (var n in plan.Notes) {
            double x = (n.Position - from) * tick;
            double width = Math.Max(1, n.Length * tick - 1);
            context.DrawRectangle(lead, null, new Rect(x, Y(n.Lead) - h * .5, width, h));
            double height = n.Lead == n.Tone ? h * .5 : h;
            context.DrawRectangle(harmony, null, new Rect(x, Y(n.Tone) - height * .5, width, height));
        }
    }
}
