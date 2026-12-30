using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.App.Editing;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;

namespace OpenUtau.App.ViewModels;

// A view of the current 16 steps plus the copy destination. At the end of a
// stroke we write only the changed hits, never replace the whole score from
// MIDI. The original UNote carries lyrics, tuning, envelopes and expressions.
internal sealed class DrumScore {
    internal readonly InstrumentEditTarget Target;
    internal readonly InstrumentDraft Draft = new(null);
    internal readonly DrumPattern Pattern;
    readonly Dictionary<UInstrumentNote, UNote> originals = new();

    internal DrumScore(InstrumentEditTarget target, int page, int swing = 50) {
        Target = target;
        Pattern = new(Draft, target.Project.resolution, page, swing);
        bool kit = target.Sound.PluginUid == BuiltinInstruments.Drums;
        foreach (var note in target.Part.notes) {
            if (note.position >= (long)Pattern.End + Pattern.Length) break;
            if (note.position < Pattern.Start || !DrumPattern.Keys.Contains(note.tone) ||
                    !kit && note.Playing.Channel != DrumPattern.Channel) continue;
            var hit = InstrumentScore.ToMidi(note);
            // A built-in kit sounds on every channel. Show imported channel 1
            // hits as well, while keeping their actual MIDI channel untouched.
            hit.Channel = DrumPattern.Channel;
            originals.Add(hit, note);
            Draft.Notes.Add(hit);
        }
        Pattern.Refresh();
    }

    bool InRange(long end) => end + Target.Part.position + 32L * Target.Project.resolution < int.MaxValue;

    internal bool Commit() {
        if (!Target.Current || Draft.IsEditing || Draft.Notes.Any(n => !n.IsValid() || !InRange((long)n.Tick + n.Length)))
            return false;
        var hits = Draft.Notes.ToHashSet();
        var removed = originals.Where(x => !hits.Contains(x.Key)).Select(x => x.Value).ToList();
        var added = hits.Where(n => !originals.ContainsKey(n)).Select(n => InstrumentScore.CreateNote(Target.Project, n)).ToList();
        var retained = originals.Where(x => hits.Contains(x.Key)).ToArray();
        var part = Target.Part;
        using var edit = new DocumentEditGesture(Target.Project, "command.note.edit", deferValidate: true);
        if (removed.Count > 0 && !edit.Execute(new RemoveNoteCommand(part, removed))) return false;
        foreach (var group in retained.GroupBy(x => x.Key.Tick - x.Value.position)) {
            if (group.Key != 0 && !edit.Execute(new MoveNoteCommand(part, group.Select(x => x.Value).ToList(), group.Key, 0)))
                return false;
        }
        foreach (var group in retained.Where(x => x.Key.Velocity != x.Value.Playing.Velocity).GroupBy(x => x.Key.Velocity)) {
            if (!edit.Execute(new SetNotePerformanceCommand(part, group.Select(x => x.Value),
                    p => p with { Velocity = group.Key }))) return false;
        }
        return added.Count == 0 || edit.Execute(new AddNoteCommand(part, added));
    }

    internal bool CopyPage() {
        if (!Target.Current || !Pattern.CanCopy || Draft.IsEditing) return false;
        var clones = originals.Values.Where(n => n.position < Pattern.End).Select(n => n.Clone()).ToList();
        if (clones.Count == 0 || clones.Any(n => !InRange((long)n.End + Pattern.Length))) return false;
        foreach (var n in clones) n.position += Pattern.Length;
        using var edit = new DocumentEditGesture(Target.Project, "command.note.duplicate", deferValidate: true);
        return edit.Execute(new AddNoteCommand(Target.Part, clones));
    }
}
