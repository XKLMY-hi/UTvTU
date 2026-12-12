using System;
using System.IO;
using System.Linq;
using OpenUtau.App.Editing;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using UTvTU.Next.Editor;

namespace OpenUtau.App;

internal sealed class NextProjectSession : IProjectSession {
    readonly DocManager doc = DocManager.Inst;
    readonly PlaybackManager player = PlaybackManager.Inst;

    public bool Dirty => !doc.ChangesSaved;

    public void Load(string[]? paths = null, bool demo = false) {
        var project = demo ? NextStartup.CreateDemo() : paths == null ? Ustx.Create() :
            Formats.ReadProject(paths) ?? throw new InvalidDataException(paths.FirstOrDefault());
        if (demo) project.ValidateFull();
        player.StopPlayback();
        doc.ExecuteCmd(new LoadProjectNotification(project));
        doc.Recovered = false;
    }

    public bool Save(string file, bool partial, bool overwrite) {
        var request = new SaveProjectNotification(file) { AllowPartialHistory = partial, Overwrite = overwrite };
        doc.ExecuteCmd(request);
        return request.Succeeded;
    }

    public Arrangement Snapshot() {
        var p = doc.Project;
        var title = string.IsNullOrEmpty(p.FilePath) ? p.name : Path.GetFileName(p.FilePath);
        return new Arrangement(string.IsNullOrWhiteSpace(title) ? ThemeManager.GetString("window.untitled") : title,
            p.tracks.Select(t => new Track(t.TrackName, t.Singer?.Name ?? "", t.Mute, t.Solo)).ToArray(),
            p.parts.Select(c => new Clip(c.trackNo, c.DisplayName, c.position, c.Duration, c is UWavePart)).ToArray(), p.EndTick);
    }

    public void Execute(Edit edit, int track = -1) {
        if (doc.HasOpenUndoGroup) return;
        if (edit == Edit.Undo) { doc.Undo(); return; }
        if (edit == Edit.Redo) { doc.Redo(); return; }
        var p = doc.Project;
        using var gesture = new DocumentEditGesture(p, edit == Edit.AddTrack ? "command.track.add" :
            edit == Edit.Mute ? "tracks.mute" : "tracks.solo");
        gesture.Execute(edit switch {
            Edit.AddTrack => new AddTrackCommand(p, new UTrack(p) { TrackNo = p.tracks.Count }),
            Edit.Mute => TrackMixCommands.Mute(p.tracks[track], !p.tracks[track].Mute),
            Edit.Solo => TrackMixCommands.Solo(p.tracks[track], !p.tracks[track].Solo),
            _ => throw new ArgumentOutOfRangeException(nameof(edit))
        });
    }

    public Transport Position() {
        if (player.PlayingMaster) player.UpdatePlayPos();
        var axis = doc.Project.timeAxis;
        int tick = doc.playPosTick;
        axis.TickPosToBarBeat(tick, out int bar, out int beat, out int remainder);
        var signature = axis.TimeSignatureAtTick(tick);
        return new Transport(tick, axis.TickPosToMsPos(tick), axis.GetBpmAtTick(tick), bar, beat, remainder,
            signature.beatPerBar, signature.beatUnit, player.PlayingMaster || player.StartingToPlay);
    }

    public int BarStart(int bar) => doc.Project.timeAxis.BarBeatToTickPos(bar, 0);
    public void PlayPause() => player.PlayOrPause();
    public void Seek(int tick) => doc.ExecuteCmd(new SeekPlayPosTickNotification(tick));
    public void Stop() => Seek(0);
}
