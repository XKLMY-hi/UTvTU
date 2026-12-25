using System;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;

namespace OpenUtau.App.ViewModels {
    public class TimeAxisChangedEvent { }
    public class PlaybackViewModel : ViewModelBase, ICmdSubscriber, IDisposable {
        public void Dispose() => DocManager.Inst.RemoveSubscriber(this);
        UProject Project => DocManager.Inst.Project;
        public int BeatPerBar => Project.timeSignatures[0].beatPerBar;
        public int BeatUnit => Project.timeSignatures[0].beatUnit;
        public double Bpm => Project.tempos[0].bpm;
        public int Key => Project.key;
        public string KeyName => MusicMath.KeysInOctave[Key].Item1;
        public int Resolution => Project.resolution;
        public int PlayPosTick => DocManager.Inst.playPosTick;
        public TimeSpan PlayPosTime => TimeSpan.FromMilliseconds((int)Project.timeAxis.TickPosToMsPos(DocManager.Inst.playPosTick));
        public string MusicalPosition {
            get {
                Project.timeAxis.TickPosToBarBeat(PlayPosTick, out int bar, out int beat, out int ticks);
                return $"{bar + 1:000}.{beat + 1:00}.{ticks:000}";
            }
        }
        public string ElapsedTime => PlayPosTime.ToString(PlayPosTime.TotalHours >= 1 ? @"hh\:mm\:ss\.fff" : @"mm\:ss\.fff");
        public bool Metronome {
            get => PlaybackManager.Inst.Metronome;
            set {
                if (PlaybackManager.Inst.Metronome != value) {
                    PlaybackManager.Inst.Metronome = value;
                    this.RaisePropertyChanged(nameof(Metronome));
                }
            }
        }
        public bool HasRangeSelection => DocManager.Inst.rangeEndTick > DocManager.Inst.rangeStartTick;
        public bool IsPlaying => PlaybackManager.Inst.PlayingMaster;
        public bool ShowPlayPosHighlight => !IsPlaying || HasRangeSelection;

        public PlaybackViewModel() {
            DocManager.Inst.AddSubscriber(this);
        }

        void NotifyPosition() {
            this.RaisePropertyChanged(nameof(PlayPosTick));
            this.RaisePropertyChanged(nameof(PlayPosTime));
            this.RaisePropertyChanged(nameof(MusicalPosition));
            this.RaisePropertyChanged(nameof(ElapsedTime));
        }

        public void SeekStart() {
            Pause();
            DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(0));
        }
        public void SeekEnd() {
            Pause();
            DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(Project.EndTick));
        }
        public void PlayOrPause(int tick = -1, int endTick = -1, int trackNo = -1) {
            PlaybackManager.Inst.PlayOrPause(tick: tick, endTick: endTick, trackNo: trackNo);
            var lockStartTime = Convert.ToBoolean(Preferences.Default.LockStartTime);
            if (!PlaybackManager.Inst.OutputActive && !PlaybackManager.Inst.StartingToPlay && lockStartTime) {
                DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(PlaybackManager.Inst.StartTick, true));
            }
        }
        public void Stop() {
            if (PlaybackManager.Inst.IsRecording) return;
            PlaybackManager.Inst.StopPlayback();
            this.RaisePropertyChanged(nameof(IsPlaying));
            this.RaisePropertyChanged(nameof(ShowPlayPosHighlight));
        }

        public void ToggleLoop() {
            // Playback uses the selected timeline range as its loop.
            if (PlaybackManager.Inst.IsRecording || PlaybackManager.Inst.StartingToPlay) return;
            bool resume = IsPlaying;
            if (resume) Stop();
            DocManager.Inst.ExecuteCmd(new SetRangeSelectionNotification(0, HasRangeSelection ? 0 : Project.EndTick));
            if (resume) PlayOrPause();
        }

        public void Pause() {
            PlaybackManager.Inst.PausePlayback();
        }

        public void MovePlayPos(int tick) {
            if (DocManager.Inst.playPosTick != tick) {
                DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(Math.Max(0, tick)));
            }
        }

        public void SetTimeSignature(int beatPerBar, int beatUnit) {
            if (beatPerBar > 1 && (beatUnit == 2 || beatUnit == 4 || beatUnit == 8 || beatUnit == 16)) {
                DocManager.Inst.StartUndoGroup("command.project.timesignature");
                DocManager.Inst.ExecuteCmd(new TimeSignatureCommand(Project, beatPerBar, beatUnit));
                DocManager.Inst.EndUndoGroup();
            }
        }

        public void SetBpm(double bpm) {
            if (bpm == DocManager.Inst.Project.tempos[0].bpm) {
                return;
            }
            DocManager.Inst.StartUndoGroup("command.project.tempo");
            DocManager.Inst.ExecuteCmd(new BpmCommand(Project, bpm));
            DocManager.Inst.EndUndoGroup();
        }

        public void SetKey(int key) {
            if (key == DocManager.Inst.Project.key) {
                return;
            }
            DocManager.Inst.StartUndoGroup("command.project.key");
            DocManager.Inst.ExecuteCmd(new KeyCommand(Project, key));
            DocManager.Inst.EndUndoGroup();
        }

        public void OnNext(UCommand cmd, bool isUndo) {
            if (cmd is BpmCommand ||
                cmd is TimeSignatureCommand ||
                cmd is AddTempoChangeCommand ||
                cmd is DelTempoChangeCommand ||
                cmd is AddTimeSigCommand ||
                cmd is DelTimeSigCommand ||
                cmd is KeyCommand ||
                cmd is LoadProjectNotification) {
                this.RaisePropertyChanged(nameof(BeatPerBar));
                this.RaisePropertyChanged(nameof(BeatUnit));
                this.RaisePropertyChanged(nameof(Bpm));
                this.RaisePropertyChanged(nameof(KeyName));
                NotifyPosition();
                MessageBus.Current.SendMessage(new TimeAxisChangedEvent());
                if (cmd is LoadProjectNotification) {
                    DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(0));
                    this.RaisePropertyChanged(nameof(HasRangeSelection));
                    this.RaisePropertyChanged(nameof(ShowPlayPosHighlight));
                    this.RaisePropertyChanged(nameof(IsPlaying));
                }
            } else if (cmd is SeekPlayPosTickNotification ||
                cmd is SetPlayPosTickNotification) {
                NotifyPosition();
            } else if (cmd is SetRangeSelectionNotification) {
                this.RaisePropertyChanged(nameof(HasRangeSelection));
                this.RaisePropertyChanged(nameof(ShowPlayPosHighlight));
            }
        }
    }
}
