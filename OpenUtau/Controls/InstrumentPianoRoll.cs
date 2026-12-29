using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using UTvTU.Next.Theming;

namespace OpenUtau.App.Controls;

// Unlike a voice part, this surface accepts simultaneous notes, has no lyrics or phonemes and
// displays one velocity marker per onset. The table and roll edit the same draft objects.
public sealed class InstrumentPianoRoll : Control {
    const int KeyWidth = 54;
    const int Header = 25;
    const int Row = 17;
    double Lane => Math.Clamp(Math.Floor(Bounds.Height * .18), 22, 52);
    static readonly Key[] Keyboard = { Key.A, Key.W, Key.S, Key.E, Key.D, Key.F, Key.T,
        Key.G, Key.Y, Key.H, Key.U, Key.J, Key.K };
    static readonly string[] Names = { "C", "C♯", "D", "D♯", "E", "F", "F♯", "G", "G♯", "A", "A♯", "B" };
    enum Gesture { None, Keyboard, Draw, Move, Resize, Velocity, Box }
    Gesture gesture;
    readonly HashSet<int> held = new();
    int pointerKey = -1;
    Point pressed;
    Rect marquee;
    UInstrumentNote? drawing;
    InstrumentDraft draft = new(null);
    TimeAxis? axis;
    int origin;
    int resolution = 480;
    int centerKey = 64;
    int keyboardBase = 60;

    internal void SetKeyboardBase(int key) {
        if (keyboardBase == key) return;
        ReleaseKeys();
        keyboardBase = key;
        if (draft.Notes.Count == 0) Fit();
    }

    double beatWidth = 94;
    double scroll;
    int snap = 120;
    double? playhead;

    internal MidiTake? Recording { get; set; }
    internal int RecordingOffset { get; set; }
    internal int InputChannel { get; set; } = 1;

    public event Action<int, bool>? KeyPlayed;
    public event Action? Edited;
    public event Action? ViewChanged;
    public event Action? PlayRequested;

    public InstrumentPianoRoll() {
        Focusable = true;
        ClipToBounds = true;
        SizeChanged += (_, _) => UpdateView();
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    internal void Initialize(InstrumentDraft model, UProject project, int originTick) {
        draft = model;
        resolution = project.resolution;
        axis = project.timeAxis;
        origin = originTick;
        Snap = resolution / 4;
    }

    public int Snap {
        get => snap;
        set { snap = Math.Max(1, value); InvalidateVisual(); }
    }
    public double Scroll {
        get => scroll;
        set {
            double next = Math.Clamp(value, 0, MaximumScroll);
            if (next != scroll) { scroll = next; UpdateView(); }
        }
    }
    public double VisibleTicks => Math.Max(0, Bounds.Width - KeyWidth) / beatWidth * resolution;
    public double MaximumScroll => Math.Max(0, Math.Max(Recording != null ? (playhead ?? 0) + VisibleTicks : 16d * resolution,
        draft.Notes.Select(n => (double)n.Tick + n.Length).DefaultIfEmpty().Max() + resolution * 8d) - VisibleTicks);
    public double? Playhead {
        get => playhead;
        set {
            playhead = value;
            if (value is double tick && (tick < scroll || tick > scroll + VisibleTicks))
                Scroll = Math.Max(0, tick - VisibleTicks * .1);
            InvalidateVisual();
        }
    }

    public void Fit() {
        if (draft.Notes.Count == 0) {
            centerKey = keyboardBase + 4;
            beatWidth = 94;
            scroll = 0;
        } else {
            centerKey = (draft.Notes.Min(n => n.Key) + draft.Notes.Max(n => n.Key)) / 2;
            int start = draft.Notes.Min(n => n.Tick);
            double span = draft.Notes.Max(n => (double)n.Tick + n.Length) - start;
            if (Bounds.Width > KeyWidth)
                beatWidth = Math.Clamp((Bounds.Width - KeyWidth - 12) * resolution / Math.Max(span, resolution * 4), 12, 144);
            scroll = Math.Max(0, start - resolution / 4);
        }
        UpdateView();
    }

    internal void Reveal(UInstrumentNote note) {
        if (note.Key > TopKey || note.Key < TopKey - VisibleRows + 1)
            centerKey = note.Key;
        if (note.Tick < scroll || note.Tick >= scroll + VisibleTicks - Snap)
            scroll = Math.Max(0, note.Tick - VisibleTicks / 3);
        UpdateView();
    }

    public void UpdateView() {
        scroll = Math.Clamp(scroll, 0, MaximumScroll);
        ViewChanged?.Invoke();
        InvalidateVisual();
    }

    double Bottom => Math.Max(Header, Bounds.Height - Lane);
    int VisibleRows => Math.Clamp((int)Math.Ceiling((Bottom - Header) / Row), 1, 128);
    int TopKey => Math.Clamp(centerKey + VisibleRows / 2, VisibleRows - 1, 127);
    double X(double tick) => KeyWidth + (tick - scroll) * beatWidth / resolution;
    double Y(int key) => Header + (TopKey - key) * Row;
    double TickAt(double x) => scroll + (x - KeyWidth) * resolution / beatWidth;
    int KeyAt(double y) => Math.Clamp(TopKey - (int)Math.Floor((y - Header) / Row), 0, 127);
    static bool Black(int key) => key % 12 is 1 or 3 or 6 or 8 or 10;
    static string Pitch(int key) => Names[key % 12] + (key / 12 - 1).ToString(CultureInfo.InvariantCulture);
    internal Rect NoteRect(UInstrumentNote note) => new(X(note.Tick), Y(note.Key) + 1,
        Math.Max(4, note.Length * beatWidth / resolution - 1), Row - 2);

    protected override Size MeasureOverride(Size availableSize) => new(0, Math.Min(availableSize.Height, 390));

    public override void Render(DrawingContext context) {
        double width = Bounds.Width, height = Bounds.Height;
        if (width <= KeyWidth || height <= Header + Lane) return;
        IBrush Color(NextColor key) => this.Brush(key);
        void Text(string label, IBrush brush, double x, double y) =>
            TextLayoutCache.Get(label, brush, 11).Draw(context, new Point(x, y));
        var panel = Color(NextColor.StudioPanel);
        var ink = Color(NextColor.StudioMuted);
        var major = new Pen(Color(NextColor.GridMajor), 1);
        var minor = new Pen(Color(NextColor.GridMinor), 1);
        var white = Color(NextColor.PianoWhite);
        var black = Color(NextColor.PianoBlack);
        var noteBody = Color(NextColor.ClipSelected);
        var noteInk = Color(NextColor.ClipInk);
        var selected = Color(NextColor.StudioAction);
        var selectedInk = Color(NextColor.OnPrimary);
        context.DrawRectangle(Color(NextColor.StudioCanvas), null, new Rect(0, 0, width, height));
        context.DrawRectangle(panel, null, new Rect(0, 0, width, Header));
        context.DrawRectangle(panel, null, new Rect(0, Bottom, width, Lane));
        Text("VEL", ink, 13, Bottom + (Lane - 15) / 2);
        Text("MIDI", ink, 11, 5);
        using (context.PushClip(new Rect(0, Header, width, Bottom - Header))) {
            for (int i = 0; i < VisibleRows; ++i) {
                int key = TopKey - i;
                double y = Y(key);
                bool accidental = Black(key);
                if (accidental) context.DrawRectangle(Color(NextColor.GridAlt), null, new Rect(KeyWidth, y, width - KeyWidth, Row));
                context.DrawRectangle(held.Contains(key) ? noteBody : accidental ? black : white,
                    null, new Rect(0, y, KeyWidth - 1, Row - 1));
                if (key % 12 == 0 || held.Contains(key)) Text(Pitch(key), black, 12, y + 1);
                if (key % 12 == 0) context.DrawLine(major, new Point(KeyWidth, y + Row), new Point(width, y + Row));
            }
        }
        using var clip = context.PushClip(new Rect(KeyWidth, 0, width - KeyWidth, height));
        int unit = Snap;
        while (unit < resolution && unit * beatWidth / resolution < 8) unit *= 2;
        for (double tick = Math.Ceiling(scroll / unit) * unit; tick <= scroll + VisibleTicks; tick += unit) {
            double x = X(tick);
            context.DrawLine(tick % resolution == 0 ? major : minor, new Point(x, Header), new Point(x, height));
        }
        if (axis != null) {
            int first = (int)Math.Clamp(origin + scroll, 0, int.MaxValue - 1);
            axis.TickPosToBarBeat(first, out int bar, out int beat, out _);
            int tick = axis.BarBeatToTickPos(bar, beat);
            double lastLabel = -100;
            while (tick >= 0 && tick - (double)origin <= scroll + VisibleTicks) {
                double x = X(tick - (double)origin);
                if (beat == 0) context.DrawLine(major, new Point(x, 0), new Point(x, height));
                if (x >= KeyWidth - 1 && x - lastLabel > 40 && (beat == 0 || beatWidth >= 56)) {
                    Text(beat == 0 ? (bar + 1).ToString() : $"{bar + 1}.{beat + 1}", ink, x + 5, 5);
                    lastLabel = x;
                }
                axis.NextBarBeat(bar, beat, out bar, out beat);
                int next = axis.BarBeatToTickPos(bar, beat);
                if (next <= tick) break;
                tick = next;
            }
        }
        var visible = draft.VisibleNotes(scroll, scroll + VisibleTicks);
        using (context.PushClip(new Rect(KeyWidth, Header, width - KeyWidth, Bottom - Header))) {
            foreach (var note in visible) {
                var rect = NoteRect(note);
                if (rect.Bottom < Header || rect.Top >= Bottom) continue;
                bool active = draft.Selection.Contains(note);
                context.DrawRectangle(active ? selected : noteBody, null, new RoundedRect(rect, 3));
                if (rect.Width > 34) Text(Pitch(note.Key), active ? selectedInk : noteInk, rect.X + 6, rect.Y);
            }
            if (Recording is { } take) {
                void ShowRecorded(UInstrumentNote note, bool held) {
                    int tick = RecordingOffset + note.Tick;
                    double finish = held ? playhead ?? tick : tick + note.Length;
                    if (finish < scroll || tick > scroll + VisibleTicks) return;
                    context.DrawRectangle(selected, null, new Rect(X(tick), Y(note.Key) + 1,
                        Math.Max(4, X(finish) - X(tick) - 1), Row - 2));
                }
                foreach (var note in take.Completed) ShowRecorded(note, false);
                foreach (var note in take.Active) ShowRecorded(note, true);
            }
            if (gesture == Gesture.Box) context.DrawRectangle(null, major, marquee);
        }
        foreach (var note in visible) {
            if (note.Tick < scroll) continue;
            double top = (Lane - 8d) * note.Velocity / 127;
            context.DrawRectangle(draft.Selection.Contains(note) ? selected : ink, null, new Rect(X(note.Tick), height - top - 4, 4, top));
        }
        context.DrawLine(major, new Point(KeyWidth, Bottom), new Point(width, Bottom));
        if (Playhead is double time) context.DrawLine(new Pen(Color(NextColor.StudioText), 1.5),
            new Point(X(time), 0), new Point(X(time), height));
    }

    void Sound(int key, bool down) {
        if (down ? held.Add(key) : held.Remove(key)) {
            KeyPlayed?.Invoke(key, down);
            InvalidateVisual();
        }
    }

    public void ReleaseKeys() {
        foreach (int key in held.ToArray()) Sound(key, false);
        pointerKey = -1;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e) {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        if (gesture != Gesture.None || point.Position.Y < Header) return;
        Focus();
        pressed = point.Position;
        var p = point.Properties;
        if (pressed.X < KeyWidth) {
            if (!p.IsLeftButtonPressed || pressed.Y >= Bottom) return;
            pointerKey = KeyAt(pressed.Y);
            Sound(pointerKey, true);
            gesture = Gesture.Keyboard;
        } else {
            if (Recording != null) return;
            var hit = pressed.Y >= Bottom
                ? draft.Notes.LastOrDefault(n => Math.Abs(X(n.Tick) - pressed.X + 2) <= 6)
                : draft.Notes.LastOrDefault(n => NoteRect(n).Contains(pressed));
            if (p.IsRightButtonPressed) {
                if (hit != null) {
                    if (!draft.Selection.Contains(hit)) draft.SelectOnly(hit);
                    draft.Delete();
                    Edited?.Invoke();
                }
                e.Handled = true;
                return;
            }
            if (!p.IsLeftButtonPressed) return;
            if (hit != null) {
                if ((e.KeyModifiers & KeyModifiers.Control) != 0) {
                    if (!draft.Selection.Add(hit)) draft.Selection.Remove(hit);
                    Edited?.Invoke();
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }
                if (!draft.Selection.Contains(hit)) draft.SelectOnly(hit);
                draft.Begin();
                var rect = NoteRect(hit);
                gesture = pressed.Y >= Bottom ? Gesture.Velocity :
                    rect.Right - pressed.X < Math.Min(7, rect.Width / 3) ? Gesture.Resize : Gesture.Move;
            } else if (pressed.Y >= Bottom) {
                return;
            } else if ((e.KeyModifiers & KeyModifiers.Shift) != 0) {
                gesture = Gesture.Box;
                marquee = new Rect(pressed, pressed);
                draft.SelectOnly(null);
            } else {
                draft.Begin();
                int tick = (int)Math.Clamp(Math.Floor(TickAt(pressed.X) / Snap) * Snap, 0, int.MaxValue - Snap);
                drawing = new UInstrumentNote { Tick = tick, Key = KeyAt(pressed.Y), Length = Snap, Channel = InputChannel };
                draft.Notes.Add(drawing);
                draft.SelectOnly(drawing);
                gesture = Gesture.Draw;
            }
        }
        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e) {
        base.OnPointerMoved(e);
        if (gesture == Gesture.None || e.Pointer.Captured != this) return;
        var point = e.GetPosition(this);
        if (gesture == Gesture.Keyboard) {
            int key = KeyAt(point.Y);
            if (key != pointerKey) {
                if (pointerKey >= 0) Sound(pointerKey, false);
                pointerKey = key;
                Sound(key, true);
            }
        } else if (gesture == Gesture.Box) {
            marquee = new Rect(pressed, point).Normalize();
            draft.Selection.Clear();
            foreach (var note in draft.Notes)
                if (marquee.Intersects(NoteRect(note))) draft.Selection.Add(note);
        } else if (gesture == Gesture.Draw && drawing != null) {
            double length = Math.Ceiling((TickAt(point.X) - drawing.Tick) / Snap) * Snap;
            drawing.Length = (int)Math.Clamp(length, Snap, int.MaxValue - drawing.Tick);
        } else {
            var dx = (int)Math.Round((point.X - pressed.X) * resolution / (Snap * beatWidth)) * Snap;
            int dy = (int)Math.Round((pressed.Y - point.Y) / Row);
            if (gesture == Gesture.Velocity) dy = (int)Math.Round((pressed.Y - point.Y) * 127 / (Lane - 8));
            draft.Transform(dx, dy, gesture == Gesture.Resize, gesture == Gesture.Velocity);
        }
        e.Handled = true;
        InvalidateVisual();
    }

    void EndGesture(bool commit) {
        if (gesture == Gesture.None) return;
        if (pointerKey >= 0) Sound(pointerKey, false);
        pointerKey = -1;
        gesture = Gesture.None;
        drawing = null;
        if (commit) draft.Commit();
        else draft.Revert();
        Edited?.Invoke();
        UpdateView();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e) {
        if (gesture != Gesture.None && e.Pointer.Captured == this) {
            EndGesture(true);
            e.Pointer.Capture(null);
            e.Handled = true;
        }
        base.OnPointerReleased(e);
    }
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) {
        EndGesture(false);
        base.OnPointerCaptureLost(e);
    }
    protected override void OnLostFocus(FocusChangedEventArgs e) {
        ReleaseKeys();
        base.OnLostFocus(e);
    }
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e) {
        if (gesture != Gesture.None) return;
        double delta = e.Delta.Y == 0 ? e.Delta.X : e.Delta.Y;
        if ((e.KeyModifiers & KeyModifiers.Control) != 0) {
            double x = Math.Max(KeyWidth, e.GetPosition(this).X);
            double anchor = TickAt(x);
            beatWidth = Math.Clamp(beatWidth * Math.Pow(1.2, delta), 12, 420);
            scroll += anchor - TickAt(x);
        } else if ((e.KeyModifiers & KeyModifiers.Shift) != 0 || e.Delta.X != 0) {
            scroll -= delta * resolution;
        } else {
            centerKey = Math.Clamp(centerKey + (int)Math.Round(delta * 3), VisibleRows / 2, Math.Max(VisibleRows / 2, 127 - VisibleRows / 2));
        }
        UpdateView();
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e) {
        base.OnKeyDown(e);
        if (gesture != Gesture.None || e.Handled) return;
        int key = Array.IndexOf(Keyboard, e.Key);
        if (e.KeyModifiers == KeyModifiers.None && key >= 0) Sound(keyboardBase + key, true);
        else if (e.Key == Key.Space) PlayRequested?.Invoke();
        else if (Recording != null) return;
        else {
            if (e.Key == Key.Delete) draft.Delete();
            else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.A) draft.Selection.UnionWith(draft.Notes);
            else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.D) draft.Duplicate();
            else if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down) {
                draft.Begin();
                int dt = e.Key == Key.Left ? -Snap : e.Key == Key.Right ? Snap : 0;
                int dy = e.Key == Key.Up ? 1 : e.Key == Key.Down ? -1 : 0;
                draft.Transform(dt, dy, dt != 0 && e.KeyModifiers == KeyModifiers.Shift);
                draft.Commit();
            } else return;
            Edited?.Invoke();
            UpdateView();
        }
        e.Handled = true;
    }
    protected override void OnKeyUp(KeyEventArgs e) {
        base.OnKeyUp(e);
        int key = Array.IndexOf(Keyboard, e.Key);
        if (key < 0 || !held.Contains(keyboardBase + key)) return;
        Sound(keyboardBase + key, false);
        e.Handled = true;
    }
}
