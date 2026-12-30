using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.App.Editing;
using OpenUtau.Core;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using ReactiveUI;

namespace OpenUtau.App.ViewModels;

// Capture the intended destination before a picker, take or native editor can
// yield. A project change, move, undo or another gesture invalidates the target.
internal sealed record InstrumentEditTarget(NotesViewModel Roll, UProject Project, UTrack Track,
        UVoicePart Part, UTrackSound Sound, DocRevision Revision) {
    internal static InstrumentEditTarget? Capture(NotesViewModel roll) {
        var doc = DocManager.Inst;
        if (roll.Part is not { } part || roll.SourceTrack is not { IsInstrument: true } track ||
                !doc.Project.parts.Contains(part) || doc.HasOpenUndoGroup) return null;
        return new(roll, doc.Project, track, part, track.Sound!, doc.Revision);
    }

    internal bool Current => ReferenceEquals(Roll.Part, Part) && Roll.SourceTrack == Track &&
        TrackSoundEditing.Current(Project, Track) && Track.Sound == Sound && Project.parts.Contains(Part) &&
        !DocManager.Inst.HasOpenUndoGroup && DocManager.Inst.Revision == Revision;

    internal bool Write(IReadOnlyList<UInstrumentNote> notes, InstrumentImportMode mode, string name) {
        if (!Current || notes.Count == 0) return false;
        int offset = mode == InstrumentImportMode.Append ? Part.notes.Select(n => n.End).DefaultIfEmpty().Max() : 0;
        var added = notes.Select(input => {
            var copy = input.Copy();
            copy.Tick = checked(copy.Tick + offset);
            if ((long)Part.position + copy.Tick + copy.Length + 2L * Project.resolution * 16 > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(notes));
            return InstrumentScore.CreateNote(Project, copy);
        }).OrderBy(n => n.position).ThenBy(n => n.tone).ToList();
        var add = new AddNoteCommand(Part, added);
        using (var gesture = new DocumentEditGesture(Project, name, deferValidate: true)) {
            if (mode == InstrumentImportMode.Replace && Part.notes.Count > 0 &&
                    !gesture.Execute(new RemoveNoteCommand(Part, Part.notes.ToList()))) return false;
            if (!gesture.Execute(add)) return false;
        }
        if (Roll.Part == Part) {
            Roll.Selection.Select(added);
            MessageBus.Current.SendMessage(new NotesSelectionEvent(Roll.Selection));
            int first = added[0].position;
            if (first < Roll.TickOffset || first >= Roll.TickOffset + Roll.ViewportTicks)
                Roll.TickOffset = Roll.ClampTickOffset(first - Roll.ViewportTicks * .15);
        }
        return true;
    }
}
