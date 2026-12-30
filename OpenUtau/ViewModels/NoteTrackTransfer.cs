using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.App.Editing;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.ViewModels;

// Both the arrangement drop and the context menu work in project ticks.
// Never round-trip notes through MIDI: it would discard words and singer edits.
internal sealed class NoteTrackTransfer {
    readonly UProject project;
    readonly UVoicePart source;
    readonly List<UNote> notes;

    internal int FirstTick => source.position + notes.Min(n => n.position);

    NoteTrackTransfer(UProject project, UVoicePart part, List<UNote> notes) {
        this.project = project;
        source = part;
        this.notes = notes;
    }

    internal static NoteTrackTransfer? Capture(NotesViewModel roll) =>
        roll.Part is { } part && !roll.Selection.IsEmpty && roll.Project.parts.Contains(part)
            ? new(roll.Project, part, roll.Selection.ToList()) : null;

    internal static bool Accepts(UProject project, UVoicePart part, UTrack track) {
        if (part.trackNo == track.TrackNo || !TrackSoundEditing.Current(project, track)) return false;
        if (track.Sound != null) return track.IsInstrument || track.UsesSinger;
        return !TrackSourceInfo.Read(project, track).RedirectPencil;
    }

    internal bool Move(UTrack track) {
        if (DocManager.Inst.HasOpenUndoGroup) return false;
        using var edit = new DocumentEditGesture(project, "command.note.move", deferValidate: true);
        return Place(track, FirstTick, false, edit.Execute);
    }

    internal bool Place(UTrack track, int tick, bool copy, Func<UCommand, bool> execute) {
        if (!Accepts(project, source, track) || !project.parts.Contains(source) ||
                PlaybackManager.Inst.IsRecording || notes.Any(n => !source.notes.Contains(n)) || tick < 0) return false;
        int first = notes.Min(n => n.position);
        int length = notes.Max(n => n.End) - first;
        if (tick + (long)length + project.resolution * 32L > int.MaxValue) return false;

        var target = project.parts.OfType<UVoicePart>()
            .Where(p => p.trackNo == track.TrackNo && p.position <= tick && tick < p.End)
            .MaxBy(p => p.position);
        var moved = notes.Select(n => {
            var clone = n.Clone();
            clone.position = n.position - first + (tick - (target?.position ?? tick));
            return clone;
        }).ToList();
        // Place before deleting. A rejected destination must leave the source intact.
        if (target == null) {
            var created = new UVoicePart { trackNo = track.TrackNo, position = tick,
                name = source.name, Duration = length };
            created.notes.UnionWith(moved);
            TrackSoundEditing.UniqueName(project, created);
            if (!execute(new AddPartCommand(project, created))) return false;
        } else {
            if (tick + length > target.End && !execute(new ResizeVoicePartCommand(
                    project, target, tick + length - target.End, false))) return false;
            if (!execute(new AddNoteCommand(target, moved))) return false;
        }
        return copy || execute(new RemoveNoteCommand(source, notes));
    }
}
