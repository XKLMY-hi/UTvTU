using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.ViewModels;

internal enum InstrumentImportMode { Replace, Append, Layer }

// All edits are local to this tool until an undoable apply or freeze. Values, not
// references to a mutable DataGrid row, form the undo history. One drag is one edit.
internal sealed class InstrumentDraft {
    readonly record struct Note(int Tick, int Length, int Key, int Velocity, int Channel) {
        public Note(UInstrumentNote note) : this(note.Tick, note.Length, note.Key, note.Velocity, note.Channel) { }
        public UInstrumentNote Copy() => new() {
            Tick = Tick, Length = Length, Key = Key, Velocity = Velocity, Channel = Channel,
        };
    }

    sealed record Snapshot(Note[] Values, int[] Selection);
    readonly Note[] original;
    readonly List<Snapshot> undo = new();
    readonly List<Snapshot> redo = new();
    readonly List<UInstrumentNote> visible = new();
    double visibleStart = double.NaN, visibleEnd;
    Snapshot? before;

    public List<UInstrumentNote> Notes { get; }
    public HashSet<UInstrumentNote> Selection { get; } = new();
    public bool CanUndo => undo.Count > 0;
    public bool CanRedo => redo.Count > 0;
    public int Revision { get; private set; }
    public bool IsEditing => before != null;
    public bool HasChanges => !Matches(original);
    public int InvalidIndex => Notes.FindIndex(n => !n.IsValid());

    public InstrumentDraft(UInstrumentClip? clip) {
        Notes = clip?.Notes.Select(n => n.Copy()).ToList() ?? new List<UInstrumentNote>();
        original = Values();
    }

    Note[] Values() => Notes.Select(n => new Note(n)).ToArray();

    // A playhead repaint or a change in selection needs the same notes as the
    // previous frame. Preserve drawing order even for unsorted MIDI and chords.
    public ReadOnlySpan<UInstrumentNote> VisibleNotes(double start, double end) {
        if (IsEditing || visibleStart != start || visibleEnd != end) {
            visible.Clear();
            foreach (var note in Notes) {
                if (note.IsValid() && note.Tick + note.Length >= start && note.Tick <= end)
                    visible.Add(note);
            }
            visibleStart = IsEditing ? double.NaN : start;
            visibleEnd = end;
        }
        return CollectionsMarshal.AsSpan(visible);
    }

    Snapshot Capture() => new(Values(), Enumerable.Range(0, Notes.Count).Where(i => Selection.Contains(Notes[i])).ToArray());

    bool Matches(Note[] values) {
        if (values.Length != Notes.Count) return false;
        for (int i = 0; i < values.Length; ++i)
            if (new Note(Notes[i]) != values[i]) return false;
        return true;
    }

    public void Begin() => before ??= Capture();
    public void Commit() {
        if (before == null) return;
        if (!Matches(before.Values)) {
            Revision++;
            visibleStart = double.NaN;
            undo.Add(before);
            redo.Clear();
            // Bound both the gesture count and memory used by very large imported files.
            while (undo.Count > 1 && (undo.Count > 80 || undo.Sum(s => (long)s.Values.Length) > 400000))
                undo.RemoveAt(0);
        }
        before = null;
    }

    public void Revert() {
        if (before != null) Restore(before);
    }

    void Restore(Snapshot snapshot) {
        before = null;
        visibleStart = double.NaN;
        Selection.Clear();
        Notes.Clear();
        Notes.AddRange(snapshot.Values.Select(n => n.Copy()));
        foreach (int index in snapshot.Selection) Selection.Add(Notes[index]);
    }

    void Step(List<Snapshot> source, List<Snapshot> destination) {
        if (source.Count == 0 || before != null) return;
        destination.Add(Capture());
        Restore(source[^1]);
        Revision++;
        source.RemoveAt(source.Count - 1);
    }

    public void Undo() => Step(undo, redo);
    public void Redo() => Step(redo, undo);

    public void SelectOnly(UInstrumentNote? note) {
        Selection.Clear();
        if (note != null) Selection.Add(note);
    }

    public void Delete() {
        if (Selection.Count == 0) return;
        Begin();
        Notes.RemoveAll(Selection.Contains);
        Selection.Clear();
        Commit();
    }

    public UInstrumentNote Add(int defaultLength, int channel = 1) {
        var note = Selection.FirstOrDefault(n => n.IsValid())?.Copy() ??
            new UInstrumentNote { Length = defaultLength, Channel = channel, Key = channel == 10 ? 36 : 60 };
        note.Tick = Selection.Count > 0 ? checked(note.Tick + note.Length) : EndTick();
        if (!note.IsValid()) throw new ArgumentOutOfRangeException(nameof(defaultLength));
        Begin();
        Notes.Add(note);
        SelectOnly(note);
        Commit();
        return note;
    }

    int EndTick() => Notes.Where(n => n.IsValid()).Select(n => n.Tick + n.Length).DefaultIfEmpty().Max();

    public void Import(IReadOnlyList<UInstrumentNote> notes, InstrumentImportMode mode) {
        if (notes.Count == 0) return;
        int offset = mode == InstrumentImportMode.Append ? EndTick() : 0;
        var added = notes.Select(n => {
            var copy = n.Copy();
            copy.Tick = checked(copy.Tick + offset);
            if (!copy.IsValid()) throw new ArgumentOutOfRangeException(nameof(notes));
            return copy;
        }).ToArray();
        Begin();
        if (mode == InstrumentImportMode.Replace) Notes.Clear();
        Notes.AddRange(added);
        SelectOnly(added[0]);
        Commit();
    }

    public void Duplicate() {
        if (Selection.Count == 0 || Selection.Any(n => !n.IsValid())) return;
        int end = Selection.Max(n => n.Tick + n.Length);
        int offset = end - Selection.Min(n => n.Tick);
        if (end > int.MaxValue - offset) return;
        var copies = Notes.Where(Selection.Contains).Select(n => n.Copy()).ToArray();
        Begin();
        Selection.Clear();
        foreach (var note in copies) {
            note.Tick += offset;
            Notes.Add(note);
            Selection.Add(note);
        }
        Commit();
    }

    // Delta is always relative to the pressed position, including after dragging against an edge.
    public void Transform(int dx, int dy, bool resize = false, bool velocity = false) {
        if (before == null || before.Selection.Length == 0 || Selection.Any(n => !n.IsValid())) return;
        foreach (int index in before.Selection) {
            var from = before.Values[index];
            dx = Math.Clamp(dx, resize ? 1 - from.Length : -from.Tick, int.MaxValue - from.Tick - from.Length);
            dy = velocity ? Math.Clamp(dy, 1 - from.Velocity, 127 - from.Velocity)
                : Math.Clamp(dy, -from.Key, 127 - from.Key);
        }
        foreach (int index in before.Selection) {
            var from = before.Values[index];
            var note = Notes[index];
            if (velocity) note.Velocity = from.Velocity + dy;
            else if (resize) note.Length = from.Length + dx;
            else {
                note.Tick = from.Tick + dx;
                note.Key = from.Key + dy;
            }
        }
    }
}
