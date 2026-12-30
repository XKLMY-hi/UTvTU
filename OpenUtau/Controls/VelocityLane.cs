using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using OpenUtau.App.Editing;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using ReactiveUI;

namespace OpenUtau.App.Controls;

/// <summary>Velocity handles use the same grid, selection and history as the notes above.
/// Simultaneous notes get separate handles in pitch order, not a single overwritten value.</summary>
public sealed class VelocityLane : Control {
    readonly UiThreadAffinity affinity = new();
    NotesViewModel? Notes => (DataContext as PianoRollViewModel)?.NotesViewModel;
    CompositeDisposable? subscriptions;
    IPointer? pointer;
    UVoicePart? part;
    DocumentEditGesture? edit;
    UNote[] targets = [];
    int? value;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        var attached = subscriptions = new CompositeDisposable();
        void Refresh() => affinity.Post(() => {
            if (subscriptions != attached || !IsEffectivelyVisible) return;
            InvalidateVisual();
        });
        MessageBus.Current.Listen<NotesRefreshEvent>().Subscribe(_ => Refresh()).DisposeWith(attached);
        MessageBus.Current.Listen<NotesSelectionEvent>().Subscribe(_ => Refresh()).DisposeWith(attached);
        if (Notes is { } notes) {
            notes.WhenAnyValue(m => m.TickWidth, m => m.TickOffset, m => m.Part)
                .Subscribe(_ => Refresh()).DisposeWith(attached);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
        EndDrag();
        subscriptions?.Dispose();
        subscriptions = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && !IsVisible) EndDrag();
    }

    const double MarginY = 6;
    double Range => Math.Max(1, Bounds.Height - MarginY * 2);
    internal double Y(int velocity) => MarginY + (127 - velocity) * Range / 126;
    int FromY(double y) => Math.Clamp((int)Math.Round(127 - 126 * (y - MarginY) / Range), 1, 127);

    internal IEnumerable<(UNote Note, Point Center)> Handles(NotesViewModel notes) {
        if (notes.Part == null || !notes.IsInstrument) yield break;
        // UNote is ordered by position, then object identity. Sort the visible
        // chord here so its handles do not swap places on reload or undo.
        var chord = new List<UNote>(8);
        using var cursor = notes.Part.notes.GetEnumerator();
        bool more = cursor.MoveNext();
        while (more) {
            int tick = cursor.Current.position;
            double x = (tick - notes.TickOffset) * notes.TickWidth + 4;
            if (x > Bounds.Width + 4) break;
            do {
                chord.Add(cursor.Current);
                more = cursor.MoveNext();
            } while (more && cursor.Current.position == tick);
            if (x + 7 * (chord.Count - 1) >= -4) {
                chord.Sort(static (a, b) => {
                    int key = a.tone.CompareTo(b.tone);
                    if (key != 0) return key;
                    int channel = a.Playing.Channel.CompareTo(b.Playing.Channel);
                    return channel != 0 ? channel : a.duration.CompareTo(b.duration);
                });
                foreach (var n in chord) {
                    if (x >= -4 && x < Bounds.Width + 4) yield return (n, new Point(x, Y(n.Playing.Velocity)));
                    x += 7;
                }
            }
            chord.Clear();
        }
    }

    public override void Render(DrawingContext context) {
        base.Render(context);
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        if (Notes is not { IsInstrument: true } notes) return;
        var ink = ArrangementVisuals.Brush("Next.StudioMuted", Brushes.Gray);
        var active = ArrangementVisuals.Brush("Next.ChannelAccent", Brushes.White);
        var baseInk = ArrangementVisuals.Brush("Next.StudioText", Brushes.Gray);
        using (context.PushOpacity(.3)) {
            var pen = new Pen(ink, 1);
            for (int i = 32; i < 127; i += 32)
                context.DrawLine(pen, new Point(0, Y(i) + .5), new Point(Bounds.Width, Y(i) + .5));
        }
        foreach (var (note, center) in Handles(notes)) {
            bool selected = notes.Selection.Contains(note);
            var brush = selected ? active : ink;
            double w = selected ? 4 : 2;
            context.FillRectangle(brush, new Rect(center.X - w / 2, center.Y, w, Bounds.Height - center.Y - 1));
            context.DrawEllipse(selected ? baseInk : brush, null, center, 3, 3);
        }
    }

    UNote? Hit(NotesViewModel notes, Point point) {
        UNote? best = null;
        double distance = double.MaxValue;
        foreach (var (note, center) in Handles(notes)) {
            double dx = Math.Abs(point.X - center.X);
            if (dx > 6) continue;
            double next = dx + Math.Min(1, Math.Abs(point.Y - center.Y) / Range);
            if (next < distance) { distance = next; best = note; }
        }
        return best;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e) {
        base.OnPointerPressed(e);
        if (pointer != null || Notes is not { Part: { } current, IsInstrument: true } notes ||
                DocManager.Inst.HasOpenUndoGroup) return;
        var point = e.GetCurrentPoint(this);
        var hit = Hit(notes, point.Position);
        bool reset = point.Properties.IsRightButtonPressed;
        if (hit == null || !reset && !point.Properties.IsLeftButtonPressed) return;
        if (!notes.Selection.Contains(hit)) notes.SelectNote(hit, !e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        part = current;
        targets = notes.Selection.ToArray();
        edit = new DocumentEditGesture(notes.Project, "note.playing.edit", deferValidate: true);
        pointer = e.Pointer;
        pointer.Capture(this);
        e.Handled = true;
        Apply(reset ? NotePerformance.Default.Velocity : FromY(point.Position.Y));
        if (reset) EndDrag();
    }

    void Apply(int velocity) {
        if (value == velocity) return;
        if (edit?.CanExecute != true || part == null || Notes is not { IsInstrument: true } owner ||
                owner.Part != part || !owner.Project.parts.Contains(part) ||
                targets.Any(n => !part.notes.Contains(n))) {
            EndDrag();
            return;
        }
        value = velocity;
        var changed = targets.Where(n => n.Playing.Velocity != velocity).ToArray();
        if (changed.Length > 0 && !edit.Execute(new SetNotePerformanceCommand(part, changed, p => p with { Velocity = velocity })))
            EndDrag();
    }

    protected override void OnPointerMoved(PointerEventArgs e) {
        base.OnPointerMoved(e);
        if (pointer != e.Pointer) return;
        Apply(FromY(e.GetPosition(this).Y));
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e) {
        base.OnPointerReleased(e);
        if (pointer != e.Pointer) return;
        EndDrag();
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) {
        if (pointer == e.Pointer) EndDrag();
        base.OnPointerCaptureLost(e);
    }

    internal void EndDrag() {
        var old = pointer;
        pointer = null;
        var pending = edit;
        part = null;
        edit = null;
        value = null;
        targets = [];
        if (old?.Captured == this) old.Capture(null);
        pending?.Dispose();
    }
}
