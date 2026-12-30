using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using OpenUtau.App.ViewModels;
using UTvTU.Next.Theming;

namespace OpenUtau.App.Controls;

public sealed class DrumGrid : Control {
    const double Labels = 94, Top = 22;
    static readonly string[] sounds = { "kick", "snare", "clap", "hat", "openhat", "tom", "high", "crash", "ride" };
    internal DrumPattern Pattern { get; private set; } = null!;
    InstrumentDraft draft = null!;
    double CellWidth => (Bounds.Width - Labels) / DrumPattern.Steps;
    double CellHeight => (Bounds.Height - Top) / DrumPattern.Keys.Length;
    int row, col, playing = -1;
    int? stroke;
    IPointer? strokePointer;
    public event Action? Edited;
    public event Action? PlayRequested;
    public event Action<int, int>? Hit;

    public DrumGrid() {
        Focusable = true;
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    internal void Initialize(InstrumentDraft model, int resolution) {
        draft = model;
        Pattern = new DrumPattern(model, resolution);
    }

    internal void BindScore(DrumScore? view) {
        stroke = null;
        if (strokePointer?.Captured == this) strokePointer.Capture(null);
        strokePointer = null;
        draft = view?.Draft!;
        Pattern = view?.Pattern!;
        playing = -1;
        InvalidateVisual();
    }

    internal void Follow(double? tick) {
        int step = tick is double t && t >= Pattern.Start && t < Pattern.End
            ? (int)((t - Pattern.Start) / Pattern.Step) : -1;
        if (playing == step) return;
        playing = step;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context) {
        base.Render(context);
        if (Pattern == null || CellWidth < 5 || CellHeight < 5) return;
        var surface = this.Brush(NextColor.StudioCanvas);
        var panel = this.Brush(NextColor.StudioPanel);
        var grid = this.Brush(NextColor.GridAlt);
        var ink = this.Brush(NextColor.StudioText);
        var muted = this.Brush(NextColor.StudioMuted);
        var on = this.Brush(NextColor.StudioAction);
        var cursor = new Pen(ink, 1);
        void Label(string text, double x, double y, IBrush color) =>
            TextLayoutCache.Get(text, color, 11).Draw(context, new Point(x, y));
        context.DrawRectangle(surface, null, new Rect(Bounds.Size));
        context.DrawRectangle(panel, null, new Rect(0, 0, Labels - 3, Bounds.Height));
        Label("CH 10", 9, 4, muted);
        for (int r = 0; r < sounds.Length; r++) {
            double y = Top + r * CellHeight;
            Label(ThemeManager.GetString("instrument.drum." + sounds[r]), 9, y + CellHeight / 2 - 7,
                IsFocused && row == r ? ink : muted);
        }
        for (int c = 0; c < DrumPattern.Steps; c++) {
            double x = Labels + c * CellWidth;
            Label((c + 1).ToString(), x + CellWidth / 2 - (c >= 9 ? 6 : 3), 3, c % 4 == 0 ? ink : muted);
            if (c == playing) context.DrawRectangle(on, null, new Rect(x + 1, Top - 3, CellWidth - 2, 2));
            for (int r = 0; r < sounds.Length; r++) {
                double y = Top + r * CellHeight;
                var rect = new Rect(x + 1.5, y + 1.5, CellWidth - 3, CellHeight - 3);
                context.DrawRectangle((c / 4) % 2 == 0 ? panel : grid, null, rect, 3, 3);
                if (Pattern[r, c] is { } hit) {
                    double height = Math.Max(2, rect.Height * hit.Velocity / 127);
                    context.DrawRectangle(on, null,
                        new Rect(rect.Left, rect.Bottom - height, rect.Width, height), 2, 2);
                    if (rect.Width > 27 && height > 16) Label(hit.Velocity.ToString(), x + 5,
                        rect.Bottom - 16, this.Brush(NextColor.OnPrimary));
                }
                if (IsFocused && r == row && c == col)
                    context.DrawRectangle(null, cursor, rect.Inflate(.5), 3, 3);
            }
        }
    }

    (int Row, int Column) Cell(Point p) => ((int)Math.Floor((p.Y - Top) / CellHeight),
        (int)Math.Floor((p.X - Labels) / CellWidth));

    void Change(int velocity) {
        Pattern.Set(row, col, velocity);
        if (velocity > 0) Hit?.Invoke(DrumPattern.Keys[row], velocity);
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e) {
        base.OnPointerPressed(e);
        var p = e.GetCurrentPoint(this);
        if (Pattern == null || CellWidth < 5 || CellHeight < 5 || stroke.HasValue || !(p.Properties.IsLeftButtonPressed || p.Properties.IsRightButtonPressed)) return;
        var (r, c) = Cell(p.Position);
        if (r < 0 || r >= sounds.Length || c >= DrumPattern.Steps) return;
        Focus();
        row = r;
        if (c < 0) { Hit?.Invoke(DrumPattern.Keys[r], 98); InvalidateVisual(); e.Handled = true; return; }
        col = c;
        stroke = p.Properties.IsRightButtonPressed ? 0 : e.KeyModifiers.HasFlag(KeyModifiers.Shift)
            ? 127 : Pattern[r, c] == null ? 98 : 0;
        draft.Begin();
        Change(stroke.Value);
        strokePointer = e.Pointer;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e) {
        base.OnPointerMoved(e);
        if (!stroke.HasValue || e.Pointer.Captured != this) return;
        var (r, c) = Cell(e.GetPosition(this));
        if (r != row || c < 0 || c >= DrumPattern.Steps) return;
        while (col != c) {
            col += Math.Sign(c - col);
            Pattern.Set(row, col, stroke.Value);
        }
        InvalidateVisual();
        e.Handled = true;
    }

    void EndStroke() {
        if (!stroke.HasValue) return;
        stroke = null;
        strokePointer = null;
        draft.Commit();
        Edited?.Invoke();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e) {
        base.OnPointerReleased(e);
        if (e.Pointer.Captured != this) return;
        EndStroke();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) {
        EndStroke();
        base.OnPointerCaptureLost(e);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e) {
        base.OnPointerWheelChanged(e);
        if (Pattern == null || CellWidth < 5 || CellHeight < 5 || stroke.HasValue || e.Delta.Y == 0) return;
        var (r, c) = Cell(e.GetPosition(this));
        if (r < 0 || r >= sounds.Length || c < 0 || c >= DrumPattern.Steps || Pattern[r, c] is not { } hit) return;
        row = r;
        col = c;
        draft.Begin();
        Change(Math.Clamp(hit.Velocity + Math.Sign(e.Delta.Y) * (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 1 : 5), 1, 127));
        draft.Commit();
        Edited?.Invoke();
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e) {
        base.OnKeyDown(e);
        if (Pattern == null || stroke.HasValue || e.Handled) return;
        switch (e.Key) {
            case Key.Left: col = Math.Max(0, col - 1); break;
            case Key.Right: col = Math.Min(DrumPattern.Steps - 1, col + 1); break;
            case Key.Up: row = Math.Max(0, row - 1); break;
            case Key.Down: row = Math.Min(sounds.Length - 1, row + 1); break;
            case Key.Enter: case Key.Delete:
                draft.Begin();
                Change(e.Key == Key.Delete ? 0 : e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 127 :
                    Pattern[row, col] == null ? 98 : 0);
                draft.Commit();
                Edited?.Invoke();
                break;
            case Key.Space: PlayRequested?.Invoke(); break;
            default: return;
        }
        InvalidateVisual();
        e.Handled = true;
    }
}
