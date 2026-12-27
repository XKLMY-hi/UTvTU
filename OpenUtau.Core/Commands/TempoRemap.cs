using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core;

/// <summary>Build the entire edit against the old clock before touching the document.
/// A regular tempo edit follows beats. This operation keeps elapsed time instead.</summary>
public static class TempoRemap {
    public static bool Apply(DocManager manager, UProject project, double bpm) {
        if (!ReferenceEquals(project, manager.Project) || manager.HasOpenUndoGroup ||
            !double.IsFinite(bpm) || bpm is < 10 or > 1000 ||
            (project.tempos.Count == 1 && project.tempos[0].bpm == bpm)) return false;
        var commands = Plan(project, bpm);
        manager.StartUndoGroup("command.project.tempo", deferValidate: true);
        try {
            foreach (var command in commands) manager.ExecuteCmd(command);
        } catch {
            manager.RollBackUndoGroup();
            throw;
        } finally {
            manager.EndUndoGroup();
        }
        return true;
    }

    static List<UCommand> Plan(UProject project, double bpm) {
        var before = ImportSettings.Read(project);
        before.Validate();
        var after = before with { Tempos = [new ImportSettings.Tempo(0, bpm)] };
        var target = new UProject();
        after.Apply(target);
        target.timeAxis.BuildSegments(target);
        var old = project.timeAxis;
        var next = target.timeAxis;
        int At(double tick) => checked((int)Math.Round(next.MsPosToNonExactTickPos(old.TickPosToMsPos(tick))));
        var edits = new List<UCommand> {
            new ImportSettingsCommand(project, new ImportEdit(before, after, []))
        };
        foreach (var part in project.parts) {
            int start = At(part.position);
            int Relative(int tick) => checked(At((long)part.position + tick) - start);
            if (part is UVoicePart voice) {
                if (start != voice.position) edits.Add(new MovePartCommand(project, voice, start, voice.trackNo));
                var timing = new RemapNotesCommand(voice, Relative, next, start);
                if (timing.Changed) edits.Add(timing);
                // Insert an anchor where a tempo change crosses a line between two control points.
                foreach (var curve in voice.curves.Where(c => c.xs.Count > 0)) {
                    var xs = curve.xs.Concat(project.tempos.Skip(1).Select(t => t.position - part.position)
                        .Where(x => x > curve.xs[0] && x < curve.xs[^1])).Distinct().OrderBy(x => x);
                    var points = new SortedDictionary<int, int>();
                    foreach (int x in xs) points[UMaskedCurve.Snap(Relative(x))] = curve.Sample(x);
                    if (!points.Keys.SequenceEqual(curve.xs) || !points.Values.SequenceEqual(curve.ys))
                        edits.Add(new MergedSetCurveCommand(project, voice, curve.abbr, curve.xs.ToArray(),
                            curve.ys.ToArray(), points.Keys.ToArray(), points.Values.ToArray()));
                }
                double OldTick(int x) => old.MsPosToNonExactTickPos(next.TickPosToMsPos((long)start + x)) - part.position;
                foreach (var curve in voice.maskedCurves.Where(c => !c.IsEmpty)) {
                    var points = new SortedDictionary<int, float>();
                    foreach (var run in curve.runs.Where(r => r.ys.Length > 0)) {
                        int left = UMaskedCurve.Snap(Relative(run.x));
                        int right = UMaskedCurve.Snap(Relative(run.End));
                        for (int x = left; x <= right; x = checked(x + UMaskedCurve.interval)) {
                            if (curve.TrySample(Math.Clamp(OldTick(x), run.x, run.End), out float value))
                                points[x] = value;
                        }
                    }
                    var mapped = new UMaskedCurve(curve.abbr);
                    mapped.SetSteps(points);
                    edits.Add(new ReplaceMaskedCurveCommand(voice, curve.abbr, mapped));
                }
            } else if (part is UWavePart wave) {
                int origin = checked(wave.position - wave.skip);
                int mappedOrigin = At(origin);
                int end = checked(wave.position + wave.Duration);
                int mappedEnd = At(end);
                var copy = wave.CopyForTiming(project);
                checked {
                    copy.position = start;
                    copy.skip = start - mappedOrigin;
                    copy.trim = At((long)end + wave.trim) - mappedEnd;
                    copy.fadein = Relative(wave.fadein);
                    copy.fadeout = mappedEnd - At((long)end - wave.fadeout);
                    if (copy.instrument != null) {
                        foreach (var note in copy.instrument.Notes) {
                            if (!note.IsValid()) throw new InvalidDataException("Invalid instrument note.");
                            int tick = At((long)origin + note.Tick) - mappedOrigin;
                            int length = At((long)origin + note.Tick + note.Length) - mappedOrigin - tick;
                            note.Tick = tick;
                            note.Length = Math.Max(length, 1);
                            if (!note.IsValid()) throw new InvalidDataException("Instrument timing is out of range.");
                        }
                    }
                }
                // Keep the original freeze and clock stamp. Tempo-synchronised plug-ins can
                // change sound even if the note times match, so the user can refresh it explicitly.
                if (copy.instrument != null || copy.position != wave.position || copy.skip != wave.skip ||
                    copy.trim != wave.trim || copy.fadein != wave.fadein || copy.fadeout != wave.fadeout)
                    edits.Add(new ReplacePartCommand(project, wave, copy));
            }
        }
        return edits;
    }
}

/// <summary>Move and size the note set together. Individual piano edits extend the part
/// to whole bars, which would change the part boundaries during this operation.</summary>
internal sealed class RemapNotesCommand : NoteCommand {
    readonly record struct Timing(int Tick, int Duration);
    readonly Timing[] before, after;
    readonly int oldLength, newLength;
    internal bool Changed => oldLength != newLength || !before.SequenceEqual(after);

    internal RemapNotesCommand(UVoicePart part, Func<int, int> map, TimeAxis axis, int start) : base(part, part.notes) {
        oldLength = part.Duration;
        newLength = Math.Max(1, map(oldLength));
        before = Notes.Select(n => new Timing(n.position, n.duration)).ToArray();
        after = Notes.Select(n => {
            int tick = map(n.position);
            int duration = checked(map(checked(n.position + n.duration)) - tick);
            // UNote.Validate enforces ten ticks. Letting it lengthen a note after the
            // command is captured would change its end and break cross-session replay.
            if (duration < 10) throw new InvalidDataException("A vocal note would be shorter than ten ticks.");
            return new Timing(tick, duration);
        }).ToArray();
        // UVoicePart.AfterLoad also extends to the next beat. Store that boundary now so
        // the identity table and the reloaded clip agree even for a very short final note.
        int last = after.Length == 0 ? 1 : checked(after[^1].Tick + after[^1].Duration);
        axis.TickPosToBarBeat(checked(start + last), out int bar, out int beat, out _);
        newLength = Math.Max(newLength, checked(axis.BarBeatToTickPos(bar, beat + 1) - start));
    }

    void Apply(Timing[] values, int length) {
        lock (Part) {
            foreach (var note in Notes) Part.notes.Remove(note);
            for (int i = 0; i < Notes.Length; i++) {
                Notes[i].position = values[i].Tick;
                Notes[i].duration = values[i].Duration;
                Part.notes.Add(Notes[i]);
            }
            Part.Duration = length;
        }
    }

    public override void Execute() => Apply(after, newLength);
    public override void Unexecute() => Apply(before, oldLength);
    public override string ToString() => "Preserve note timing";
}
