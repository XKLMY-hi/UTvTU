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
    // null until a command affects synthesis. -1 for structural or multi-track changes.
    int? changedScoreTrack;
    int playingTrack = -1, playingEnd = -1;
    UTrack? midiMonitor;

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

    // Warm only in response to an explicit choice, never just by opening a file.
    public bool AttachInstrument(UProject project, UTrack track, InstrumentAudition? session = null) {
        if (!ReferenceEquals(project, DocManager.Inst.Project) || !track.IsInstrument ||
                !project.tracks.Contains(track) || session != null && (!session.IsAlive || session.Stream == null))
            return false;
        _ = LiveInstruments.WarmAsync(LiveInstrumentPlan.ForAssignment(project, track), session);
        return true;
    }

    /// <summary>Press a piano-roll key. The returned note owns its own key-up.
    /// Playback and editor previews always use the selected output device.</summary>
    public IDisposable? PressInstrumentKey(UProject project, UTrack track, int key, int velocity = 100, int channel = 1) {
        if (!ReferenceEquals(project, DocManager.Inst.Project) || !track.IsInstrument ||
                (uint)track.TrackNo >= project.tracks.Count || project.tracks[track.TrackNo] != track ||
                key is < 0 or > 127) return null;
        if (IsRecording) return Volatile.Read(ref midiMonitor) == track && OutputActive
            ? LiveInstruments.Press(project, track, true, key, velocity, channel) : null;
        if (!PlayingMaster && AudioOutput.PlaybackState == PlaybackState.Paused) StopPlayback();
        bool playing = PlayingMaster;
        var handle = LiveInstruments.Press(project, track, playing, key, velocity, channel);
        try {
            // Publish the pending key before a device can request its first buffer.
            if (!playing) EnsureEditingOutput();
            return handle;
        } catch {
            handle.Dispose();
            throw;
        }
    }

    public LiveInstrumentStatus InstrumentStatus => LiveInstruments.Snapshot();

    public Task ReleaseInstrumentsAsync() => LiveInstruments.ClearAsync();

    static bool ChangesInstrumentScore(UCommand command) {
        var tracks = DocManager.Inst.Project.tracks;
        bool Plays(int index) => (uint)index < tracks.Count && tracks[index].IsInstrument;
        return command switch {
            SetTrackSoundCommand => true,
            NoteCommand note => Plays(note.Part.trackNo),
            MovePartCommand { part: UVoicePart } move => Plays(move.oldTrackNo) || Plays(move.newTrackNo),
            ReplacePartCommand { newPart: UVoicePart next } replace => Plays(next.trackNo) || Plays(replace.part.trackNo),
            PartCommand { part: UVoicePart score } => Plays(score.trackNo),
            _ => false,
        };
    }

    void UpdateInstruments(UCommand command) {
        if (command is LoadProjectNotification) {
            instrumentArrangementChanged = false;
            changedScoreTrack = null;
            _ = ReleaseInstrumentsAsync();
        } else if (command is PreRenderNotification) {
            // Validation, a whole undo group and any track renumbering have now finished.
            int single = changedScoreTrack ?? -1;
            changedScoreTrack = null;
            if (!instrumentArrangementChanged) return;
            instrumentArrangementChanged = false;
            var project = DocManager.Inst.Project;
            if (!IsRecording && PlayingMaster) {
                if (single < 0 || !TryUpdateRunningScore(project, single))
                    RestartInstruments(project);
            } else if (AudioOutput?.PlaybackState == PlaybackState.Paused) {
                // A paused graph contains its previous note schedule.
                StopPlayback();
            }
            _ = LiveInstruments.Reconcile(project);
        } else if (command is not UNotification && command.AffectsSynthesis) {
            int index = command is NoteCommand note ? note.Part.trackNo : -1;
            changedScoreTrack = changedScoreTrack == null || changedScoreTrack == index ? index : -1;
            instrumentArrangementChanged |= ChangesInstrumentScore(command) ||
                command is PartCommand { part: UWavePart { IsLiveInstrument: true } } ||
                command is ReplacePartCommand { newPart: UWavePart { IsLiveInstrument: true } } ||
                command is TrackCommand or ProjectCommand { ChangesTiming: true } && LiveInstruments.Count != 0;
        }
    }

    void RestartInstruments(UProject project) => Play(project, DocManager.Inst.playPosTick, playingEnd,
        playingTrack < project.tracks.Count ? playingTrack : -1);

    bool TryUpdateRunningScore(UProject project, int track) {
        if (StartingToPlay || renderCancellation is not { IsCancellationRequested: false } lifetime)
            return false;
        if (playingTrack >= 0 && playingTrack != track) return true;
        int epoch = Volatile.Read(ref renderEpoch);
        try {
            var token = lifetime.Token;
            var revision = LiveInstruments.ReviseScore(project, track, playingEnd, token);
            if (revision == null) return false;
            _ = WatchRevision(revision, token);
            return true;
        } catch (Exception error) {
            Serilog.Log.Warning(error, "Could not prepare the current instrument score");
            return false;
        }

        async Task WatchRevision(Task revision, CancellationToken token) {
            try { await revision.ConfigureAwait(false); }
            catch (Exception error) {
                // Do not let an old rejection interrupt a seek or the next project.
                if (token.IsCancellationRequested) return;
                Serilog.Log.Warning(error, "The instrument stream could not accept an edit");
                var doc = DocManager.Inst;
                doc.PostOnUIThread?.Invoke(() => {
                    if (token.IsCancellationRequested || epoch != Volatile.Read(ref renderEpoch) ||
                            !ReferenceEquals(doc.Project, project) || IsRecording) return;
                    if (PlayingMaster) RestartInstruments(project);
                    else if (AudioOutput?.PlaybackState == PlaybackState.Paused) StopPlayback();
                });
            }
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
            draft = draft.ForRecording(recording.LimitTick);
        }
        if (IsRecording || draft.Duration <= 0 || !ReferenceEquals(project, DocManager.Inst.Project))
            throw new InvalidOperationException("The project is not available for audition.");
        int end = repeat && !wholeRange && draft.IsLiveInstrument ? RepeatEnd(project, draft) : draft.End;
        await PlayRangeAsync(project, draft.position, end, reportTick, cancellation,
            new InstrumentMixDraft(previous, draft, session), repeat, recording);
    }

    /// <summary>Try a patch against the arrangement. The selected track is
    /// driven once by the editor session, never also by the saved patch.</summary>
    public Task AuditionPatchAsync(UProject project, UTrack track, UVoicePart part, InstrumentAudition session,
            CancellationToken token) {
        token.ThrowIfCancellationRequested();
        if (IsRecording || project != DocManager.Inst.Project || !track.IsInstrument ||
                !project.parts.Contains(part) || !project.tracks.Contains(track) || part.trackNo != track.TrackNo ||
                part.Duration <= 0 || !session.IsAlive || session.Stream == null)
            throw new InvalidOperationException("The instrument patch target has changed.");
        return PlayRangeAsync(project, part.position, part.End, _ => { }, token, null, false, null,
            patch: new InstrumentPatchPreview(track, session));
    }

    /// <summary>Preview a processed clip in place, keeping the other tracks and the undo cursor intact.</summary>
    public Task AuditionAudioEditAsync(UProject project, UWavePart original, UWavePart preview, CancellationToken cancellation) {
        cancellation.ThrowIfCancellationRequested();
        if (IsRecording || original.instrument != null || preview.instrument != null ||
                !project.parts.Contains(original) || project.parts.Contains(preview) ||
                original.trackNo != preview.trackNo || preview.Duration <= 0 ||
                !ReferenceEquals(project, DocManager.Inst.Project))
            throw new InvalidOperationException("This audio edit is no longer available for audition.");
        return PlayRangeAsync(project, preview.position, preview.End, _ => { }, cancellation,
            new InstrumentMixDraft(original, preview, DryTake: true), false, null);
    }

    /// <summary>Audition a recorded take with its backing before committing it.</summary>
    public Task AuditionTakeAsync(UProject project, UWavePart take, Action<double> reportTick, CancellationToken cancellation) {
        cancellation.ThrowIfCancellationRequested();
        if (IsRecording || take.instrument != null || take.Duration <= 0 ||
                project.parts.Contains(take) || !ReferenceEquals(project, DocManager.Inst.Project))
            throw new InvalidOperationException("This take is not available for audition.");
        return PlayRangeAsync(project, take.position, take.End, reportTick, cancellation,
            new InstrumentMixDraft(null, take, DryTake: true), false, null);
    }

    /// <summary>Play the current backing for a dry microphone take. The recording
    /// is never mixed into the speakers. Empty bars keep the same sample clock.</summary>
    public Task RecordBackingAsync(UProject project, RecordClock clock, int endTick,
            Action<double> reportTick, CancellationToken cancellation) =>
        RecordBackingAsync(project, clock, endTick, reportTick, cancellation, null);

    public Task RecordInstrumentAsync(UProject project, UTrack track, RecordClock clock,
            Action<double> reportTick, CancellationToken cancellation) {
        if (!track.IsInstrument || !project.tracks.Contains(track)) throw new ArgumentException(nameof(track));
        return RecordBackingAsync(project, clock, -1, reportTick, cancellation, track);
    }

    async Task RecordBackingAsync(UProject project, RecordClock clock, int endTick,
            Action<double> reportTick, CancellationToken cancellation, UTrack? monitor) {
        cancellation.ThrowIfCancellationRequested();
        int end = endTick < 0 ? clock.LimitTick : Math.Min(endTick, clock.LimitTick);
        if (clock.Axis != project.timeAxis || end <= clock.Start || !ReferenceEquals(project, DocManager.Inst.Project))
            throw new ArgumentException(nameof(clock));
        if (Interlocked.CompareExchange(ref recordingSession, 2, 0) != 0)
            throw new InvalidOperationException("Another recording is active.");
        try {
            await PlayRangeAsync(project, clock.Start, end, reportTick, cancellation, null, false, clock, monitor: monitor);
        } finally {
            Volatile.Write(ref midiMonitor, null);
            Volatile.Write(ref recordingSession, 0);
        }
    }

    async Task PlayRangeAsync(UProject project, int startTick, int end,
            Action<double> reportTick, CancellationToken cancellation, InstrumentMixDraft? draft,
            bool repeat, RecordClock? recording, VocalMixDraft? voice = null, InstrumentPatchPreview? patch = null,
            UTrack? monitor = null) {
        bool backing = draft == null && recording != null;
        var revision = DocManager.Inst.Revision;
        using var hold = HoldPreRender();
        StopPreview();
        StopPlayback();
        int epoch = Interlocked.Increment(ref renderEpoch);
        using var lifetime = RenderCancellationLease.Replace(ref renderCancellation, cancellation);
        var token = lifetime.Source.Token;
        bool OwnsOutput() => epoch == Volatile.Read(ref renderEpoch);
        bool IsCurrent() => OwnsOutput() && (backing || !IsRecording) && revision == DocManager.Inst.Revision &&
            ReferenceEquals(project, DocManager.Inst.Project);
        try {
            var result = await Task.Run(() => RenderEngine.RenderPlayback(project, lifetime, startTick,
                end, -1, error => RenderNotificationPublisher.Queue(project, token, new ErrorMessageNotification(error)),
                draft, LiveInstruments, repeat ? startTick : null, voice, patch), token);
            token.ThrowIfCancellationRequested();
            if (result == null || !IsCurrent()) return;
            var mix = result.Item1;
            mix.BeginMetering();
            mix.Scale = project.Master.Gain;
            double start = project.timeAxis.TickPosToMsPos(startTick);
            double duration = project.timeAxis.TickPosToMsPos(end) - start;
            var provider = new TakeRange(mix, duration, backing);
            toneGenerator.EndAllTones();
            masterMix = mix;
            faders = result.Item2;
            var input = recording == null ? null : new RecordOutput(provider, mix, recording);
            InitOutput((ISampleProvider?)input ?? provider, token,
                liveInstruments: mix.HasLiveInstruments || monitor != null || patch != null || draft != null);
            if (monitor != null) {
                await LiveInstruments.ArmKeyboard(project, monitor, token);
                if (!IsCurrent()) return;
                Volatile.Write(ref midiMonitor, monitor);
            }
            token.ThrowIfCancellationRequested();
            AudioOutput.Play();
            while (IsCurrent()) {
                token.ThrowIfCancellationRequested();
                if (patch?.Session.IsAlive == false || draft?.Audio.IsLiveInstrument == true && draft.Session is not { IsAlive: true })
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
    internal sealed class TakeRange : ISampleProvider {
        readonly MasterAdapter master;
        readonly int length;
        int played;
        public WaveFormat WaveFormat => master.WaveFormat;
        public double ElapsedMs => Volatile.Read(ref played) * 1000d / (WaveFormat.SampleRate * WaveFormat.Channels);

        readonly bool extendSilence;
        bool tail;
        public TakeRange(MasterAdapter master, double milliseconds, bool extendSilence) {
            this.extendSilence = extendSilence;
            this.master = master;
            // A punch range must round to the same frame as the input writer.
            // TimeAxis can return 500.00000000000006 ms for a single beat.
            double frames = milliseconds * WaveFormat.SampleRate / 1000;
            length = checked((int)(extendSilence ? Math.Round(frames) : Math.Ceiling(frames)) * WaveFormat.Channels);
        }

        public int Read(float[] buffer, int offset, int count) {
            if (master.Loop is { } loop) {
                int n = master.Read(buffer, offset, count);
                Volatile.Write(ref played, master.Position - loop.First * 2);
                return n;
            }
            if (played >= length) return 0;
            int request = Math.Min(count, length - played);
            int samples;
            if (tail) {
                Array.Clear(buffer, offset, request);
                samples = request;
            } else {
                samples = master.Read(buffer, offset, request);
                // A recording continues after the last backing sample. Never ask an
                // exhausted source to restart at position zero for the next block.
                if (extendSilence && samples < request && !master.IsWaiting) {
                    tail = true;
                    samples = request;
                }
            }
            if (!master.IsWaiting) Volatile.Write(ref played, played + samples);
            return samples;
        }
    }
}
