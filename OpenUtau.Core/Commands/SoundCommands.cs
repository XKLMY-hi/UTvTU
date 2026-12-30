using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core;

/// <summary>Change how the channel plays notes. No clips are replaced or rendered.</summary>
public sealed class SetTrackSoundCommand : TrackCommand {
    readonly UTrackSound? before, after;
    public SetTrackSoundCommand(UProject project, UTrack track, UTrackSound? sound)
        : this(project, track, track.Sound, sound) { }

    internal SetTrackSoundCommand(UProject project, UTrack track, UTrackSound? before, UTrackSound? after) {
        this.project = project;
        this.track = track;
        this.before = before?.Checked();
        this.after = after?.Checked();
    }

    public override void Execute() => track.Sound = after;
    public override void Unexecute() => track.Sound = before;
    public override string ToString() => "Change track sound";
}

public sealed class SetNotePerformanceCommand : NoteCommand {
    readonly NotePerformance?[] before, after;

    public SetNotePerformanceCommand(UVoicePart part, IEnumerable<UNote> notes,
            Func<NotePerformance, NotePerformance> change) : base(part, notes.Distinct()) {
        before = Notes.Select(n => n.Performance).ToArray();
        after = Notes.Select(n => change(n.Playing).Checked()).ToArray();
    }

    void Apply(NotePerformance?[] values) {
        lock (Part) {
            for (int i = 0; i < Notes.Length; i++) Notes[i].Performance = values[i];
        }
    }

    public override void Execute() => Apply(after);
    public override void Unexecute() => Apply(before);
    public override string ToString() => "Change note performance";
}
