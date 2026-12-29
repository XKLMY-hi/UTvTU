using System;
using System.Linq;
using OpenUtau.Core.Vst;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using OpenUtau.Core.Render;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core;

public partial class PlaybackManager {
    internal LiveInstrumentRack LiveInstruments { get; } = new();
    bool instrumentArrangementChanged;
    int playingTrack = -1, playingEnd = -1;

    // Takes ownership of the preview session only on success. A warmed session
    // stays with the track after the editor has closed.
    public bool AttachInstrument(UProject project, UWavePart part, InstrumentAudition? session) {
        if (!ReferenceEquals(project, DocManager.Inst.Project) || !part.IsLiveInstrument ||
                !project.parts.Contains(part) || session != null && (!session.IsAlive || session.Stream == null))
            return false;
        var plan = LiveInstrumentPlan.Capture(project, [part]).SingleOrDefault();
        if (plan == null) return false;
        _ = LiveInstruments.WarmAsync(plan, session);
        return true;
    }

    public LiveInstrumentStatus InstrumentStatus => LiveInstruments.Snapshot();

    public Task ReleaseInstrumentsAsync() => LiveInstruments.ClearAsync();

    void UpdateInstruments(UCommand command) {
        if (command is LoadProjectNotification) {
            instrumentArrangementChanged = false;
            _ = ReleaseInstrumentsAsync();
        } else if (command is PartCommand { part: UWavePart { IsLiveInstrument: true } } ||
                command is ReplacePartCommand { newPart: UWavePart { IsLiveInstrument: true } } ||
                command is TrackCommand { AffectsSynthesis: true } or ProjectCommand { ChangesTiming: true } &&
                    LiveInstruments.Count != 0) {
            instrumentArrangementChanged = true;
        } else if (command is PreRenderNotification && instrumentArrangementChanged) {
            // Validation, a whole undo group and any track renumbering have now finished.
            instrumentArrangementChanged = false;
            var doc = DocManager.Inst;
            if (!IsRecording && PlayingMaster) {
                Play(doc.Project, doc.playPosTick, playingEnd, playingTrack < doc.Project.tracks.Count ? playingTrack : -1);
            } else if (AudioOutput.PlaybackState == PlaybackState.Paused) {
                // A paused graph contains its previous note schedule.
                StopPlayback();
            }
            _ = LiveInstruments.Reconcile(doc.Project);
        }
    }

    /// <summary>Play the draft through its real channel and the project master.
    /// The edit transport owns this request. It does not move the project cursor or loop.</summary>
    public async Task AuditionInstrumentAsync(UProject project, UWavePart? previous, UWavePart draft,
            Action<double> reportTick, CancellationToken cancellation, InstrumentAudition? session = null,
            bool repeat = false, RecordClock? recording = null, bool wholeRange = false) {
        cancellation.ThrowIfCancellationRequested();
        if (recording != null) {
            if (repeat || recording.Axis != project.timeAxis || recording.Start != draft.position)
                throw new ArgumentException(nameof(recording));
            // Stream lazily. This upper bound keeps stereo sample positions representable
            // and does not insert a dummy note or pad a saved clip to the recording length.
            var axis = project.timeAxis;
            double limit = Math.Min(axis.TickPosToMsPos(draft.position) + 3600000,
                (int.MaxValue / recording.Channels - recording.LeadFrames - recording.Rate) * 1000d / recording.Rate);
            draft = draft.ForRecording(axis.MsPosToTickPos(limit));
        }
        if (IsRecording || draft.Duration <= 0 || !ReferenceEquals(project, DocManager.Inst.Project))
            throw new InvalidOperationException("The project is not available for audition.");
        var revision = DocManager.Inst.Revision;
        using var hold = HoldPreRender();
        StopPreview();
        StopPlayback();
        int epoch = Interlocked.Increment(ref renderEpoch);
        using var lifetime = RenderCancellationLease.Replace(ref renderCancellation, cancellation);
        var token = lifetime.Source.Token;
        bool OwnsOutput() => epoch == Volatile.Read(ref renderEpoch);
        bool IsCurrent() => OwnsOutput() && !IsRecording && revision == DocManager.Inst.Revision &&
            ReferenceEquals(project, DocManager.Inst.Project);
        try {
            int end = draft.End;
            if (repeat && !wholeRange && draft.IsLiveInstrument) end = RepeatEnd(project, draft);
            var result = await Task.Run(() => RenderEngine.RenderPlayback(project, lifetime, draft.position,
                end, -1, error => RenderNotificationPublisher.Queue(project, token, new ErrorMessageNotification(error)),
                new InstrumentMixDraft(previous, draft, session), LiveInstruments,
                repeat ? draft.position : null), token);
            token.ThrowIfCancellationRequested();
            if (result == null || !IsCurrent()) return;
            var mix = result.Item1;
            mix.Scale = MasterMuted ? 0 : DecibelToVolume(masterVolumeDb);
            double start = project.timeAxis.TickPosToMsPos(draft.position);
            double duration = project.timeAxis.TickPosToMsPos(end) - start;
            var provider = new InstrumentRange(mix, duration);
            toneGenerator.EndAllTones();
            masterMix = mix;
            faders = result.Item2;
            var input = recording == null ? null : new RecordOutput(provider, mix, recording);
            InitOutput((ISampleProvider?)input ?? provider);
            token.ThrowIfCancellationRequested();
            AudioOutput.Play();
            while (IsCurrent()) {
                token.ThrowIfCancellationRequested();
                if (draft.IsLiveInstrument && session is not { IsAlive: true })
                    throw new InvalidOperationException("Instrument worker disconnected.");
                // Some backends observe end-of-stream only when the position is polled.
                if (AudioOutput.TryGetPlaybackPosition(out var state, out var position)) {
                    if (state == PlaybackState.Stopped) break;
                    if (state == PlaybackState.Playing) input?.Poll(position);
                }
                double elapsed = recording == null ? provider.ElapsedMs : Math.Max(0, recording.Now ?? 0);
                reportTick(project.timeAxis.MsPosToNonExactTickPos(start + elapsed));
                await Task.Delay(recording == null ? 33 : 15, token);
            }
        } finally {
            if (OwnsOutput()) {
                StopPlayback();
                masterMix = null!;
            }
        }
    }

    internal static int RepeatEnd(UProject project, UWavePart draft) {
        // Do not include the frozen-audio release allowance in a rhythmic loop.
        int tick = checked(draft.position - draft.skip + draft.instrument!.Notes.Max(n => n.Tick + n.Length));
        if (tick <= draft.position || tick >= draft.End) return draft.End;
        var axis = project.timeAxis;
        axis.TickPosToBarBeat(tick, out int bar, out int beat, out int fraction);
        if (fraction == 0) return tick;
        axis.NextBarBeat(bar, beat, out bar, out beat);
        return Math.Min(draft.End, axis.BarBeatToTickPos(bar, beat));
    }

    // Count rendered frames, not callback time. Silence inserted while the singer is
    // rendering must not consume the user's audition interval.
    sealed class InstrumentRange : ISampleProvider {
        readonly MasterAdapter master;
        readonly int length;
        int played;
        public WaveFormat WaveFormat => master.WaveFormat;
        public double ElapsedMs => Volatile.Read(ref played) * 1000d / (WaveFormat.SampleRate * WaveFormat.Channels);

        public InstrumentRange(MasterAdapter master, double milliseconds) {
            this.master = master;
            length = checked((int)Math.Ceiling(milliseconds * WaveFormat.SampleRate / 1000) * WaveFormat.Channels);
        }

        public int Read(float[] buffer, int offset, int count) {
            if (master.Loop is { } loop) {
                int n = master.Read(buffer, offset, count);
                Volatile.Write(ref played, master.Position - loop.First * 2);
                return n;
            }
            if (played >= length) return 0;
            int samples = master.Read(buffer, offset, Math.Min(count, length - played));
            if (!master.IsWaiting) Volatile.Write(ref played, played + samples);
            return samples;
        }
    }
}
