using System;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using OpenUtau.Core.Render;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core;

public partial class PlaybackManager {
    /// <summary>Play the rendered draft through its real channel and the project master.
    /// The edit transport owns this request. It does not move the project cursor or loop.</summary>
    public async Task AuditionInstrumentAsync(UProject project, UWavePart? previous, UWavePart draft,
            Action<double> reportTick, CancellationToken cancellation) {
        cancellation.ThrowIfCancellationRequested();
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
            var result = await Task.Run(() => RenderEngine.RenderPlayback(project, lifetime, draft.position,
                draft.End, -1, error => RenderNotificationPublisher.Queue(project, token, new ErrorMessageNotification(error)),
                new InstrumentMixDraft(previous, draft)), token);
            token.ThrowIfCancellationRequested();
            if (result == null || !IsCurrent()) return;
            var mix = result.Item1;
            mix.Scale = MasterMuted ? 0 : DecibelToVolume(masterVolumeDb);
            double start = project.timeAxis.TickPosToMsPos(draft.position);
            double duration = project.timeAxis.TickPosToMsPos(draft.End) - start;
            var provider = new InstrumentRange(mix, duration);
            toneGenerator.EndAllTones();
            masterMix = mix;
            faders = result.Item2;
            InitOutput(provider);
            token.ThrowIfCancellationRequested();
            AudioOutput.Play();
            while (IsCurrent()) {
                token.ThrowIfCancellationRequested();
                // Some backends observe end-of-stream only when the position is polled.
                if (AudioOutput.TryGetPlaybackPosition(out var state, out _) && state == PlaybackState.Stopped) break;
                reportTick(project.timeAxis.MsPosToNonExactTickPos(start + provider.ElapsedMs));
                await Task.Delay(33, token);
            }
        } finally {
            if (OwnsOutput()) {
                StopPlayback();
                masterMix = null!;
            }
        }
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
            if (played >= length) return 0;
            int samples = master.Read(buffer, offset, Math.Min(count, length - played));
            if (!master.IsWaiting) Volatile.Write(ref played, played + samples);
            return samples;
        }
    }
}
