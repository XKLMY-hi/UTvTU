using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using OpenUtau.App.ViewModels;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Controls;

// Paint the in-flight take in exactly the same coordinate system as the score.
// No provisional note is published to the project or the backing render.
public sealed class ScoreRecordingLayer : Control {
    internal ScoreRecording? Recording { get; set; }

    public override void Render(DrawingContext context) {
        if (Recording is not { } take) return;
        var vm = take.Target.Roll;
        int cursor = take.CurrentTick;
        var ink = ArrangementVisuals.Brush("Next.ChannelAccent", Brushes.White);
        void Draw(UInstrumentNote n, bool active) {
            int tick = take.Offset + n.Tick;
            var corner = vm.TickToneToPoint(tick, n.Key);
            if (corner.X > Bounds.Width || corner.Y >= Bounds.Height || corner.Y + vm.TrackHeight < 0) return;
            double width = Math.Max(2, vm.TickWidth * (active ? cursor - tick : n.Length));
            if (corner.X + width <= 0) return;
            context.FillRectangle(ink, new Rect(corner.X, corner.Y + 1, width, Math.Max(1, vm.TrackHeight - 2)), 2);
        }
        using (context.PushOpacity(.65)) {
            foreach (var n in take.Take.Completed) Draw(n, false);
        }
        foreach (var n in take.Take.Active) Draw(n, true);
        double x = vm.TickToneToPoint(cursor, 0).X;
        context.DrawLine(new Pen(ink, 1.5), new Point(x, 0), new Point(x, Bounds.Height));
    }
}
