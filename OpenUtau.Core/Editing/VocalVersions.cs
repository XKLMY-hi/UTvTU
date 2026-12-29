using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Editing;

public readonly record struct VocalRange(int Start, int End, int Count);

// The anchor is local to the clip. Versions never include the singer, mixer,
// track identity, other takes, or generated render data.
public static partial class VocalVersions {
    public static VocalRange Range(UVoicePart part, IEnumerable<UNote> selection) {
        var notes = part.notes.ToArray();
        if (notes.Length == 0) throw new InvalidOperationException("takes.empty");
        var chosen = selection.ToHashSet();
        if (chosen.Count == 0) return new(0, part.Duration, notes.Length);
        int first = Array.FindIndex(notes, chosen.Contains);
        int last = Array.FindLastIndex(notes, chosen.Contains);
        if (first < 0 || !chosen.IsSubsetOf(notes)) throw new InvalidOperationException("takes.stale");
        for (int i = first; i <= last; i++)
            if (!chosen.Contains(notes[i])) throw new InvalidOperationException("takes.disjoint");
        bool Joined(int i) => i > 0 && i < notes.Length && notes[i - 1].End == notes[i].position &&
            notes[i].lyric.StartsWith('+');
        while (Joined(first)) first--;
        while (Joined(last + 1)) last++;
        return new(notes[first].position, notes[last].End, last - first + 1);
    }

    static UTrack Track(UProject project, UVoicePart part) {
        if (!project.parts.Contains(part) || (uint)part.trackNo >= project.tracks.Count)
            throw new InvalidOperationException("takes.stale");
        return project.tracks[part.trackNo];
    }

    static UNote[] Inside(UVoicePart part, int start, int end) {
        if (start < 0 || end > part.Duration || start >= end)
            throw new InvalidOperationException("takes.outside");
        var notes = part.notes.Where(n => n.position < end && n.End > start).ToArray();
        int previous = start;
        foreach (var note in notes) {
            if (note.position < previous || note.duration < 10 || (long)note.position + note.duration > end)
                throw new InvalidOperationException("takes.crossing");
            previous = note.End;
        }
        if (part.notes.Any(n => n.position == end && n.lyric.StartsWith('+')) ||
                (notes.Length > 0 && notes[0].lyric.StartsWith('+') && notes[0].position == start &&
                    part.notes.Any(n => n.End == start)))
            throw new InvalidOperationException("takes.crossing");
        return notes;
    }

    static TakeImage Image(UProject project, UVoicePart part, UTrack track, int start, int end, UNote[] notes) {
        var saved = notes.Select(original => {
            var note = original.Clone();
            note.position -= start;
            note.BeforeSave(project, track, part);
            string yaml = UstxYaml.SerializeTree(UtvHistory.NoteTree(note));
            return new TakeNote(note.position, note.duration, note.tone, note.lyric, yaml);
        }).ToArray();
        return new TakeImage(Guid.NewGuid(), end - start, saved, CopyCurves(part, start, end), CopyMasks(part, start, end));
    }

    public static VocalTake Capture(UProject project, UVoicePart part, IEnumerable<UNote> selected, string name) {
        var range = Range(part, selected);
        var notes = Inside(part, range.Start, range.End);
        if (notes.Length != range.Count) throw new InvalidOperationException("takes.crossing");
        var image = Image(project, part, Track(project, part), range.Start, range.End, notes);
        image.Validate();
        return new VocalTake(image, name, range.Start);
    }

    static VocalTake Find(UVoicePart part, Guid id) =>
        part.VocalTakes.FirstOrDefault(t => t.Id == id) ?? throw new InvalidOperationException("takes.stale");

    public static UCommand Store(UProject project, UVoicePart part, IEnumerable<UNote> selection, string name) {
        var take = Capture(project, part, selection, name);
        return new SetVocalTakesCommand(part, part.VocalTakes, part.VocalTakes.Add(take));
    }

    public static UCommand Rename(UVoicePart part, Guid id, string name) {
        var old = Find(part, id);
        var next = new VocalTake(old.Image, name, old.Start);
        return new SetVocalTakesCommand(part, part.VocalTakes, part.VocalTakes.Replace(old, next));
    }

    public static UCommand Remove(UVoicePart part, Guid id) =>
        new SetVocalTakesCommand(part, part.VocalTakes, part.VocalTakes.Remove(Find(part, id)));

    public sealed record RestorePlan(ImmutableArray<UCommand> Commands, ImmutableArray<UNote> Notes,
        int Replaced, VocalTake? Backup);

    // Build and validate the entire replacement before beginning an undo group.
    // The caller submits it as one deferred-validation gesture.
    public static RestorePlan Restore(UProject project, UVoicePart part, Guid id, string backupName) {
        return RestoreCore(project, part, Track(project, part), Find(part, id), backupName);
    }

    internal static UVoicePart Preview(UProject project, UVoicePart part, VocalTake take, bool current) {
        var track = Track(project, part);
        if (!part.VocalTakes.Contains(take) || take.Start < 0 || take.End > part.Duration)
            throw new InvalidOperationException("takes.stale");
        var copy = (UVoicePart)part.Clone();
        if (!current) {
            var plan = RestoreCore(project, copy, track, take, null);
            foreach (var change in plan.Commands) change.Execute();
        }
        return copy;
    }

    static RestorePlan RestoreCore(UProject project, UVoicePart part, UTrack track, VocalTake take, string? backupName) {
        var current = Inside(part, take.Start, take.End);
        var before = Image(project, part, track, take.Start, take.End, current);
        if (take.Image.Same(before)) return new([], current.ToImmutableArray(), current.Length, null);
        var restored = new List<UNote>(take.Count);
        foreach (var saved in take.Image.Notes) {
            var note = UtvHistory.ReadDetachedNote(saved.Yaml, project, track, part);
            if (note.position != saved.Tick || note.duration != saved.Length || note.tone != saved.Tone ||
                    note.lyric != saved.Lyric || note.pitch == null || note.vibrato == null)
                throw new InvalidDataException("Invalid vocal take payload.");
            note.position += take.Start;
            restored.Add(note);
        }
        var commands = ImmutableArray.CreateBuilder<UCommand>();
        VocalTake? backup = null;
        if (backupName != null && current.Length > 0 && !part.VocalTakes.Any(t => t.Start == take.Start && t.Image.Same(before))) {
            before.Validate();
            backup = new VocalTake(before, backupName, take.Start);
            commands.Add(new SetVocalTakesCommand(part, part.VocalTakes, part.VocalTakes.Add(backup)));
        }
        if (!take.Image.Notes.SequenceEqual(before.Notes)) {
            if (current.Length > 0) commands.Add(new RemoveNoteCommand(part, current.ToList()));
            commands.Add(new AddNoteCommand(part, restored, preserveBounds: true));
        } else {
            restored = current.ToList();
        }
        commands.AddRange(ReplaceCurves(project, part, before, take));
        commands.AddRange(ReplaceMasks(part, before, take));
        return new(commands.ToImmutable(), restored.ToImmutableArray(), current.Length, backup);
    }
}
