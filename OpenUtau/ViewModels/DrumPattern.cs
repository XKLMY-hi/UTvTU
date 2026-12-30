using System;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.ViewModels;

// A window on ordinary MIDI channel 10. Page boundaries are four quarter notes
// relative to the clip, independent of time signature. Keep other voices intact.
internal sealed class DrumPattern {
    public const int Steps = 16;
    public const int Channel = 10;
    public static readonly int[] Keys = { 36, 38, 39, 42, 46, 45, 50, 49, 51 };
    readonly InstrumentDraft draft;
    readonly UInstrumentNote?[,] cells = new UInstrumentNote?[Keys.Length, Steps];

    public int Step { get; }
    public int Page { get; private set; }
    public int Length => Steps * Step;
    public int Start => checked(Page * Length);
    public int End => checked(Start + Length);
    public int Swing { get; private set; } = 50;
    public bool CanCopy { get; private set; }
    public UInstrumentNote? this[int row, int column] => cells[row, column];

    public DrumPattern(InstrumentDraft draft, int resolution, int page = 0, int swing = 50) {
        this.draft = draft;
        Step = Math.Max(1, resolution / 4);
        if (!CanNavigate(page)) throw new ArgumentOutOfRangeException(nameof(page));
        Page = page;
        Swing = Math.Clamp(swing, 50, 70);
        Refresh();
    }

    public bool CanNavigate(int page) => page >= 0 && page < int.MaxValue / Length;
    public void Navigate(int page) {
        if (!CanNavigate(page)) return;
        Page = page;
        Refresh();
    }

    public void Refresh() {
        Array.Clear(cells);
        int start = Start, end = End;
        bool any = false, free = CanNavigate(Page + 1);
        int? timing = null;
        foreach (var note in draft.Notes) {
            if (note.Channel != Channel || note.Tick < start || !note.IsValid()) continue;
            int row = Array.IndexOf(Keys, note.Key);
            if (row < 0) continue;
            if (note.Tick >= end) {
                if (note.Tick - end < Length) free = false;
                continue;
            }
            if ((long)note.Tick + note.Length + Length > int.MaxValue) free = false;
            // Never collapse flams or overwrite a second hit in the same cell.
            int col = (note.Tick - start) / Step;
            cells[row, col] ??= note;
            if (col % 2 == 1) {
                int offset = (int)Math.Round((note.Tick - start - col * Step) * 50d / Step);
                timing = timing == null || timing == offset ? offset : -1;
            }
            any = true;
        }
        if (timing.HasValue) Swing = timing.Value is >= 0 and <= 20 ? 50 + timing.Value : 50;
        CanCopy = any && free;
    }

    int Tick(int column) => Start + column * Step + (column % 2) *
        (int)Math.Round(Step * (Swing - 50) / 50d);

    // The gesture owner groups a whole stroke into a single local undo step.
    public void Set(int row, int column, int velocity) {
        var hit = cells[row, column];
        if (velocity <= 0) {
            if (hit == null) return;
            draft.Selection.Remove(hit);
            draft.Notes.Remove(hit);
            cells[row, column] = null;
        } else if (hit != null) hit.Velocity = Math.Min(127, velocity);
        else {
            hit = new UInstrumentNote {
                Key = Keys[row], Channel = Channel, Tick = Tick(column),
                Length = Math.Max(1, Step / 2), Velocity = Math.Min(127, velocity),
            };
            draft.Notes.Add(hit);
            cells[row, column] = hit;
        }
    }

    public void SetSwing(int percent) {
        Swing = Math.Clamp(percent, 50, 70);
        draft.Begin();
        for (int row = 0; row < Keys.Length; row++) {
            for (int col = 1; col < Steps; col += 2) {
                if (cells[row, col] is { } hit && Tick(col) <= int.MaxValue - hit.Length) hit.Tick = Tick(col);
            }
        }
        draft.Commit();
        Refresh();
    }

    public void Duplicate() {
        Refresh();
        if (!CanCopy) return;
        var copy = draft.Notes.Where(n => n.Channel == Channel && n.Tick >= Start && n.Tick < End &&
                n.IsValid() && Array.IndexOf(Keys, n.Key) >= 0)
            .Select(n => { var next = n.Copy(); next.Tick += Length; return next; }).ToArray();
        draft.Import(copy, InstrumentImportMode.Layer);
        Navigate(Page + 1);
    }
}
