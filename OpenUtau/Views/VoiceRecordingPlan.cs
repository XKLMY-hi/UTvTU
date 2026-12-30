using System;
using System.IO;
using System.Linq;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Views;

// One pass, one channel, one undo group. Refuse changed or occupied targets.
// Only an untouched placeholder from an empty new session can be removed.
internal sealed class VoiceRecordingPlan {
    internal readonly UProject Project;
    internal readonly UTrack? Target;
    internal readonly int Start, End;
    internal readonly double LengthMs;
    internal readonly bool Selection;
    readonly UTrack? placeholder;
    readonly Core.Pipeline.DocRevision revision;
    readonly int track;

    internal VoiceRecordingPlan(UProject project, UTrack? target, int cursor, int left, int right) {
        Project = project;
        Target = target;
        track = target == null ? project.tracks.Count : project.tracks.IndexOf(target);
        if (track < 0) throw new InvalidOperationException(Text("stale"));
        placeholder = target == null ? TrackSoundEditing.InitialTrack(project) : null;
        revision = DocManager.Inst.Revision;
        Selection = left >= 0 && right > left;
        Start = Selection ? left : Math.Max(0, cursor);
        End = Selection ? right : -1;
        if (target != null) {
            foreach (var part in project.parts.Where(p => p.trackNo == track && p.End > Start)) {
                if (part.position <= Start || (Selection && part.position < End))
                    throw new InvalidOperationException(Text("overlap"));
                if (!Selection && (End < 0 || part.position < End)) End = part.position;
            }
        }
        var axis = project.timeAxis;
        var upper = new RecordClock(project, Start, true, false).LimitTick;
        if (Start >= upper || End > upper) throw new InvalidOperationException(Text("range"));
        LengthMs = End < 0 ? 3600000 : axis.TickPosToMsPos(End) - axis.TickPosToMsPos(Start);
        if (!double.IsFinite(LengthMs) || LengthMs < 1 || LengthMs > 3600000)
            throw new InvalidOperationException(Text("range"));
    }

    internal string Folder => Path.Combine(Core.Format.UtvProject.IsProject(Project.FilePath) ?
        Path.GetDirectoryName(Path.GetFullPath(Project.FilePath))! : PathManager.Inst.DataPath, "Recordings");

    internal string SpanLabel() {
        string Position(int tick) {
            Project.timeAxis.TickPosToBarBeat(tick, out int bar, out int beat, out int fraction);
            return $"{bar + 1}.{beat + 1}.{fraction:D3}";
        }
        return End < 0 ? string.Format(Text("from"), Position(Start)) :
            string.Format(Text(Selection ? "selection" : "until"), Position(Start), Position(End));
    }

    static string Text(string id) => ThemeManager.GetString("voice.record." + id);

    internal UWavePart Draft(string file) {
        var part = new UWavePart { FilePath = file, position = Start, trackNo = track };
        part.Load(Project);
        return part;
    }

    internal void Verify() {
        var doc = DocManager.Inst;
        if (doc.Project != Project || doc.HasOpenUndoGroup || doc.Revision != revision ||
            (Target == null ? Project.tracks.Count : Project.tracks.IndexOf(Target)) != track ||
            placeholder != null && TrackSoundEditing.InitialTrack(Project) != placeholder)
            throw new InvalidOperationException(Text("stale"));
    }

    internal void Commit(UWavePart part, string name) {
        Verify();
        if (part.instrument != null || part.Missing || part.Samples is not { Length: > 0 } ||
                part.trackNo != track || part.position != Start || part.Duration <= 0 ||
                (End >= 0 && part.End > End) || !File.Exists(part.FilePath))
            throw new InvalidOperationException(Text("incomplete"));
        if (Project.parts.Any(p => p.trackNo == track && p.End > Start && p.position < part.End))
            throw new InvalidOperationException(Text("overlap"));
        var doc = DocManager.Inst;
        doc.StartUndoGroup("voice.record.title");
        try {
            if (Target == null) {
                doc.ExecuteCmd(new AddTrackCommand(Project, new UTrack(Project) { TrackName = name, TrackNo = track, Sound = UTrackSound.Sample }));
                if (placeholder != null) {
                    doc.ExecuteCmd(new RemoveTrackCommand(Project, placeholder));
                    part.trackNo = 0;
                }
            }
            doc.ExecuteCmd(new AddPartCommand(Project, part));
        } catch {
            doc.RollBackUndoGroup();
            part.trackNo = track;
            throw;
        } finally {
            doc.EndUndoGroup();
        }
    }
}
