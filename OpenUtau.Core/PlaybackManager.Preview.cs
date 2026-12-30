using System;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using OpenUtau.Core.Format;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using Serilog;

namespace OpenUtau.Core;

public partial class PlaybackManager {
    readonly PreviewMonitor preview = new();
    public string? PreviewPath => preview.Active?.File;
    public event Action<string?>? PreviewChanged;

    PreviewMonitor.Request BeginPreview(string? path) {
        if (!PlayingMaster && AudioOutput.PlaybackState == PlaybackState.Paused) StopPlayback();
        var request = new PreviewMonitor.Request(path);
        var previous = preview.Replace(request);
        try {
            if (!PlayingMaster && !(editingOutput && OutputActive)) {
                AudioOutput.Stop();
                WaitForCallbackDrain();
                InitOutput(preview);
                AudioOutput.Play();
            }
            if (previous?.File != null || path != null) PreviewChanged?.Invoke(path);
            return request;
        } catch {
            EndPreview(request);
            throw;
        }
    }

    bool Listening(PreviewMonitor.Request request) => !request.Finished &&
        preview.Active == request && (OutputActive || StartingToPlay);

    void EndPreview(PreviewMonitor.Request request) {
        if (preview.Remove(request) && request.File != null) PreviewChanged?.Invoke(null);
    }

    public void StopPreview() {
        if (preview.Replace(null)?.File != null) PreviewChanged?.Invoke(null);
    }

    public void PlayPreview(string file) => _ = PreviewSampleAsync(file);

    internal async Task PreviewSampleAsync(string file) {
        if (IsRecording) return;
        PreviewMonitor.Request? request = null;
        try {
            request = BeginPreview(file);
            await Task.Run(async () => {
                if (!Listening(request)) return;
                using var audio = Wave.OpenFile(file);
                ISampleProvider input = audio.ToSampleProvider();
                if (input.WaveFormat.Channels == 1) input = new MonoToStereoSampleProvider(input);
                else if (input.WaveFormat.Channels > 2) input = new MultiplexingSampleProvider([input], 2);
                if (input.WaveFormat.SampleRate != preview.WaveFormat.SampleRate)
                    input = new WdlResamplingSampleProvider(input, preview.WaveFormat.SampleRate);
                var stream = new SamplePreview();
                stream.Fill(input);
                Volatile.Write(ref request.Input, stream);
                while (Listening(request)) {
                    await Task.Delay(24).ConfigureAwait(false);
                    if (Listening(request)) stream.Fill(input);
                }
            }).ConfigureAwait(false);
        } catch (Exception ex) {
            Log.Error(ex, "Failed to preview {File}", file);
        } finally {
            if (request != null) EndPreview(request);
        }
    }

    // The selected sound is isolated from the arrangement. No temporary
    // document track, voice, PCM file or second output device is needed.
    public async Task PreviewInstrumentAsync(UProject project, UTrackSound sound, InstrumentAudition session,
            CancellationToken cancellation) {
        cancellation.ThrowIfCancellationRequested();
        if (IsRecording || !ReferenceEquals(project, DocManager.Inst.Project) || sound.Role != TrackSoundRole.Instrument)
            return;
        const int rate = InstrumentRender.Rate;
        int key = sound.PluginUid is BuiltinInstruments.Drums or BuiltinInstruments.Bass ? 36 : 60;
        var plan = new LiveInstrumentPlan(new LiveSound(null, sound.PluginUid!, sound.StateBase64, Guid.Empty),
            -1, sound.Name!, 0, rate * 113 / 100, 0, 256,
            [new InstrumentNote(0, 0, rate * 48 / 100, key, 92f / 127)],
            InstrumentClock.Capture(project.timeAxis, 0, rate, project.resolution), false);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var request = BeginPreview(null);
        try {
            var input = await session.PrepareAsync(plan, 0, lifetime.Token).ConfigureAwait(false);
            Volatile.Write(ref request.Input, input);
            while (Listening(request)) {
                if (input.Failed) throw new InvalidOperationException("The preview instrument stopped.");
                await Task.Delay(16, lifetime.Token).ConfigureAwait(false);
            }
        } finally {
            EndPreview(request);
            lifetime.Cancel();
        }
    }
}
