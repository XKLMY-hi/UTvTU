using System;
using System.Threading;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core;

public partial class PlaybackManager {
    // One pointer gesture = one transport stop and at most one final restart.
    // Moving the pointer only publishes the cursor. No intermediate audio graphs,
    // plug-in seeks, or repeated device resets while a user drags the ruler.
    public TimelineSeek? BeginTimelineSeek(int tick) {
        if (IsRecording) return null;
        var seek = new TimelineSeek(this);
        seek.Move(tick);
        return seek;
    }

    public sealed class TimelineSeek {
        readonly PlaybackManager player;
        readonly UProject project;
        readonly UTrack? track;
        readonly bool resume;
        readonly int epoch, end;
        bool finished;
        int last = -1;

        internal TimelineSeek(PlaybackManager player) {
            this.player = player;
            project = DocManager.Inst.Project;
            resume = player.PlayingMaster && (player.StartingToPlay || player.OutputActive);
            if (resume && player.playingTrack >= 0 && player.playingTrack < project.tracks.Count)
                track = project.tracks[player.playingTrack];
            // The active loop is resolved again at release. An explicit audition
            // end or solo track must not turn into unrestricted project playback.
            end = player.loopEndTick > player.loopStartTick ? -1 : player.playingEnd;
            player.StopPlayback();
            epoch = Volatile.Read(ref player.renderEpoch);
        }

        bool Current => !finished && !player.IsRecording && !player.PlayingMaster &&
            epoch == Volatile.Read(ref player.renderEpoch) && ReferenceEquals(project, DocManager.Inst.Project);

        public void Move(int tick) {
            if (!Current) return;
            tick = Math.Max(0, tick);
            if (tick == last) return;
            last = tick;
            DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(tick, false));
        }

        public void Finish() {
            if (!Current) return;
            finished = true;
            if (!resume || player.OutputActive) return;
            int trackNo = track == null ? -1 : project.tracks.IndexOf(track);
            if (track != null && trackNo < 0) return;
            var doc = DocManager.Inst;
            if (end >= 0 && doc.playPosTick >= end) return;
            if (doc.rangeEndTick <= doc.rangeStartTick && doc.playPosTick >= project.EndTick) return;
            player.PlayOrPause(endTick: end, trackNo: trackNo);
        }
    }
}
