using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using NWaves.Signals;
using OpenUtau.Audio;
using OpenUtau.Core;
using OpenUtau.Core.Export;
using OpenUtau.Core.Render;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Render;

[Collection("WorkspaceSession")]
public sealed class WavePreparationTests : IDisposable {
    readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("utv-wave-load-");
    readonly ManualResetEventSlim gate = new(false);
    readonly TaskCompletionSource decoding = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly UProject project = new();
    readonly UWavePart wave;
    readonly IDisposable dispatcher = DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false);
    int opens;

    public WavePreparationTests() {
        project.timeAxis.BuildSegments(project);
        wave = new UWavePart {
            FilePath = WriteWave("clip.wav", .25f),
            instrument = new UInstrumentClip {
                PluginUid = "uninstalled", PluginName = "Frozen", Notes = { new UInstrumentNote() },
            },
        };
        project.parts.Add(wave);
    }

    string WriteWave(string name, float level) {
        string path = Path.Combine(folder.FullName, name);
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(44100, 2));
        var samples = Enumerable.Repeat(level, 88200).ToArray();
        writer.WriteSamples(samples, 0, samples.Length);
        return path;
    }

    WaveStream OpenDelayed(string path) {
        if (Interlocked.Increment(ref opens) > 1) {
            decoding.TrySetResult();
            if (!gate.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Wave test failed to release its decoder.");
        }
        return new WaveFileReader(path);
    }

    static ExportAudioOptions Options => new() {
        BuiltInEffects = false, VstEffects = false, EndTick = 480,
    };

    float RenderFirstSample(string route, CancellationToken token = default) {
        CancellationTokenSource slot = null!;
        try {
            ISampleProvider source = route switch {
                "playback" => RenderEngine.RenderProject(project, TaskScheduler.Default, ref slot, token)!.Item1,
                "mix" => new ExportAdapter(RenderEngine.RenderMixdown(project, TaskScheduler.Default,
                    ref slot, token, wait: true, applyMixFx: false).Item1),
                "stems" => new ExportAdapter(RenderEngine.RenderTracks(project, TaskScheduler.Default, ref slot, token)[0]),
                "export" => new ExportAdapter(RenderEngine.RenderExport(project, TaskScheduler.Default, ref slot, Options, token)),
                _ => throw new ArgumentException(nameof(route)),
            };
            var data = new float[128];
            Assert.Equal(data.Length, source.Read(data, 0, data.Length));
            return data.Max();
        } finally { RenderCancellationLease.Retire(ref slot); }
    }

    [Theory]
    [InlineData("playback")]
    [InlineData("mix")]
    [InlineData("stems")]
    [InlineData("export")]
    public async Task ImmediateRenderIncludesAStillDecodingFreeze(string route) {
        wave.Load(project, OpenDelayed);
        await decoding.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var peaks = wave.Peaks;
        wave.Load(project, OpenDelayed);
        Assert.Same(peaks, wave.Peaks);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = Task.Factory.StartNew(() => {
            started.SetResult();
            return RenderFirstSample(route);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(60);
            Assert.False(result.IsCompleted);
            Assert.True(Monitor.TryEnter(project, TimeSpan.FromSeconds(2)));
            Monitor.Exit(project);
        } finally { gate.Set(); }
        Assert.InRange(await result.WaitAsync(TimeSpan.FromSeconds(10)), .05f, .3f);
        Assert.Equal(2, opens);
        Assert.NotNull(await peaks);
        // A pending waveform rebuild must not stall playback of an already decoded file.
        wave.Peaks = new TaskCompletionSource<DiscreteSignal[]>().Task;
        try {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            Assert.True(RenderFirstSample(route, timeout.Token) > 0);
        } finally { wave.Peaks = peaks; }
    }

    [Fact]
    public async Task AudioEditAuditionReplacesExactlyOneSourceAndLeavesTheDocumentAlone() {
        wave.instrument = null;
        wave.Load(project);
        var backing = new UWavePart { FilePath = WriteWave("backing.wav", .3f), trackNo = 1 };
        project.parts.Add(backing);
        project.tracks[0].Pan = -100;
        project.tracks.Add(new UTrack(project) { TrackNo = 1, Pan = 100 });
        backing.Load(project);
        await Task.WhenAll(wave.Peaks, backing.Peaks);
        var draft = await wave.PrepareAudioEditAsync(project, -6, false, 1.25, 4);
        CancellationTokenSource slot = null!;
        try {
            using var lifetime = RenderCancellationLease.Replace(ref slot);
            var graph = RenderEngine.RenderPlayback(project, lifetime, 0, draft.End, -1,
                _ => Assert.Fail("Unexpected missing media"), new InstrumentMixDraft(wave, draft, DryTake: true));
            var samples = new float[128];
            Assert.Equal(samples.Length, graph!.Item1.Read(samples, 0, samples.Length));
            Assert.Equal(.25 * Math.Pow(10, -.3), samples[0], 5);
            Assert.Equal(.3f, samples[1], 5);
            Assert.Same(wave, project.parts[0]);
            Assert.Equal(2, project.parts.Count);
            Assert.Null(wave.audio);
        } finally { RenderCancellationLease.Retire(ref slot); }
    }

    [Fact]
    public async Task CancellingOneConsumerLeavesTheSourceAvailableForAnother() {
        wave.Load(project, OpenDelayed);
        await decoding.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var stop = new CancellationTokenSource();
        var worker = Task.Run(() => RenderFirstSample("export", stop.Token));
        try {
            stop.CancelAfter(50);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(wave.Missing);
        } finally { gate.Set(); }
        Assert.True(RenderFirstSample("stems") > 0);
    }

    [Fact]
    public async Task ReplacingAReadingSourceNeverPublishesSamplesFromTheOldPath() {
        wave.Load(project, OpenDelayed);
        await decoding.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var old = wave.Peaks;
        try {
            wave.FilePath = WriteWave("new.wav", .5f);
            wave.Load(project);
            Assert.Null(wave.WaitForSamples(default));
            Assert.Equal(.5f, wave.Samples[0]);
        } finally { gate.Set(); }
        await old;
        Assert.Equal(.5f, wave.Samples[0]);
        Assert.False(wave.Missing);
    }

    [Fact]
    public async Task ADecodeFailureCanBeReportedAndRetriedWithoutFaultingPeaks() {
        wave.Load(project, path => Interlocked.Increment(ref opens) == 1
            ? new WaveFileReader(path) : throw new InvalidDataException("broken payload"));
        Assert.Null(await wave.Peaks);
        Assert.True(wave.Missing);
        var error = Assert.Throws<MessageCustomizableException>(() => RenderFirstSample("mix"));
        Assert.Equal("broken payload", error.SubstanceException.Message);
        Assert.Contains(wave.FilePath, error.Message);
        wave.Load(project);
        Assert.True(RenderFirstSample("mix") > 0);
        Assert.False(wave.Missing);
    }

    [Fact]
    public async Task MissingAudioWarnsForPreviewButFailsAllSelectedStemsBeforeReplacingFiles() {
        wave.Load(project);
        var missing = new UWavePart { trackNo = 1, FilePath = Path.Combine(folder.FullName, "lost.wav") };
        project.tracks.Add(new UTrack(project) { TrackNo = 1, TrackName = "Missing" });
        project.parts.Add(missing);
        missing.Load(project);
        var warnings = new List<MessageCustomizableException>();
        CancellationTokenSource slot = null!;
        try {
            using var lifetime = RenderCancellationLease.Replace(ref slot);
            var preview = RenderEngine.RenderPlayback(project, lifetime, 0, -1, -1, warnings.Add);
            var signal = new float[256];
            Assert.Equal(signal.Length, preview!.Item1.Read(signal, 0, signal.Length));
            Assert.True(signal.Max() > 0);
            Assert.Contains("lost.wav", Assert.Single(warnings).Message);
        } finally { RenderCancellationLease.Retire(ref slot); }
        foreach (string route in new[] { "playback", "mix", "stems", "export" }) {
            var error = Assert.Throws<MessageCustomizableException>(() => RenderFirstSample(route));
            Assert.Equal("<translate:errors.audio.unavailable>", error.TranslatableMessage);
            Assert.Contains("lost.wav", Assert.IsType<string>(Assert.Single(error.Replaces!)));
        }
        var plan = new ExportDeliveryPlan(project, Path.Combine(folder.FullName, "stems.wav"), true, Options, project.tracks);
        byte[] previous = { 4, 3, 2, 1 };
        File.WriteAllBytes(plan.Targets[0].Path, previous);
        await Assert.ThrowsAsync<MessageCustomizableException>(() => new ConfiguredExportSession(plan)
            .RunAsync(new Progress<ExportDeliveryProgress>()));
        Assert.Equal(previous, File.ReadAllBytes(plan.Targets[0].Path));
        Assert.False(File.Exists(plan.Targets[1].Path));
        try {
            var selected = Options with { TrackIndices = new[] { 0 } };
            var mix = RenderEngine.RenderExport(project, TaskScheduler.Default, ref slot, selected, default);
            Assert.True(new ExportAdapter(mix).Read(new float[16], 0, 16) > 0);
            var stems = RenderEngine.RenderSelectedTracks(project, ref slot, default, 0, -1, new[] { 0 });
            Assert.NotNull(stems[0]);
            Assert.Null(stems[1]);
        } finally { RenderCancellationLease.Retire(ref slot); }
        missing.position = 480;
        Assert.True(RenderFirstSample("export") > 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MixAuditionReplacesExactlyOneFreezeOrAddsAPrivateChannel(bool replace) {
        wave.Load(project);
        var backing = new UWavePart { FilePath = WriteWave("back.wav", .3f), trackNo = 1 };
        var draft = new UWavePart {
            FilePath = WriteWave("new.wav", .125f), trackNo = replace ? 0 : 2,
            instrument = new UInstrumentClip { Notes = { new UInstrumentNote() } },
        };
        project.parts.Add(backing);
        project.tracks[0].Pan = -100;
        project.tracks.Add(new UTrack(project) { TrackNo = 1, Pan = 100 });
        backing.Load(project);
        draft.Load(project);
        await Task.WhenAll(wave.Peaks, draft.Peaks, backing.Peaks);
        var active = project.parts.ToArray();
        var original = RenderFirstSample("playback");
        CancellationTokenSource slot = null!;
        try {
            using var lifetime = RenderCancellationLease.Replace(ref slot);
            var graph = RenderEngine.RenderPlayback(project, lifetime, 0, draft.End, -1,
                _ => Assert.Fail("Unexpected missing media"), new InstrumentMixDraft(replace ? wave : null, draft));
            var samples = new float[128];
            Assert.Equal(samples.Length, graph!.Item1.Read(samples, 0, samples.Length));
            float center = .125f * MathF.Sqrt(.5f);
            Assert.Equal(replace ? .125f : .25f + center, samples[0], 4);
            Assert.Equal(replace ? .3f : .3f + center, samples[1], 4);
            Assert.Equal(active, project.parts);
            Assert.Equal(2, project.tracks.Count);
            Assert.Equal(original, RenderFirstSample("playback"));
        } finally { RenderCancellationLease.Retire(ref slot); }
    }

    sealed class ProbeOutput : IAudioOutput {
        public PlaybackState PlaybackState { get; private set; }
        public int DeviceNumber => 0;
        public ISampleProvider Source = null!;
        public int Samples;
        public int Starts;
        public float Peak;
        public bool Hold;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Init(ISampleProvider sampleProvider) => Source = sampleProvider;
        public void Play() {
            PlaybackState = PlaybackState.Playing;
            Starts++;
            Started.TrySetResult();
            if (Hold) return;
            var block = new float[2048];
            while (Samples < 500000) {
                int n = Source.Read(block, 0, block.Length);
                if (n == 0) break;
                Samples += n;
                Peak = Math.Max(Peak, block.Take(n).Max());
            }
            Stop();
        }
        public void Pause() => PlaybackState = PlaybackState.Paused;
        public void Stop() => PlaybackState = PlaybackState.Stopped;
        public long GetPosition() => 0;
        public void SelectDevice(Guid guid, int deviceNumber) { }
        public List<AudioOutputDevice> GetOutputDevices() => new();
    }

    [Fact]
    public async Task DryTakePreviewPlaysAnUncommittedNewTrackWithoutTouchingTheSession() {
        var doc = DocManager.Inst;
        var player = PlaybackManager.Inst;
        var previous = (player.AudioOutput, doc.Project, doc.playPosTick, doc.Recovered);
        var empty = OpenUtau.Core.Format.Ustx.Create();
        var draft = new UWavePart { FilePath = WriteWave("test-take.wav", .24f),
            position = 480, trackNo = empty.tracks.Count };
        await draft.LoadForAuditionAsync(empty);
        using var ui = DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try {
            var output = new ProbeOutput();
            player.AudioOutput = output;
            doc.ExecuteCmd(new LoadProjectNotification(empty));
            var counts = doc.GetUtvCopyCounts();
            await player.AuditionTakeAsync(empty, draft, _ => { }, stop.Token);
            Assert.Equal(1, output.Starts);
            Assert.InRange(output.Peak, .01f, .25f);
            Assert.Empty(empty.parts);
            Assert.Single(empty.tracks);
            Assert.Equal(counts, doc.GetUtvCopyCounts());
        } finally {
            player.StopPlayback();
            player.AudioOutput = previous.AudioOutput;
            using var restore = DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false);
            doc.ExecuteCmd(new LoadProjectNotification(previous.Project));
            doc.ExecuteCmd(new SetPlayPosTickNotification(previous.playPosTick));
            doc.Recovered = previous.Recovered;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyBackingKeepsTimeAndReleasesExclusiveTransport(bool cancel) {
        var player = PlaybackManager.Inst;
        var doc = DocManager.Inst;
        var previous = (player.AudioOutput, doc.Project, doc.playPosTick, doc.Recovered);
        var empty = OpenUtau.Core.Format.Ustx.Create();
        var output = new ProbeOutput { Hold = cancel };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try {
            player.AudioOutput = output;
            doc.ExecuteCmd(new LoadProjectNotification(empty));
            doc.ExecuteCmd(new SetPlayPosTickNotification(73));
            var counts = doc.GetUtvCopyCounts();
            var clock = new RecordClock(empty, 480, false, false);
            var task = player.RecordBackingAsync(empty, clock, 960, _ => { }, stop.Token);
            await Task.WhenAny(output.Started.Task, task).WaitAsync(TimeSpan.FromSeconds(10));
            if (cancel) {
                Assert.True(player.IsRecording);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    player.RecordBackingAsync(empty, clock, 960, _ => { }, stop.Token));
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            } else {
                await task;
                Assert.Equal(44100, output.Samples);
                Assert.Equal(0, output.Peak);
            }
            Assert.Equal(1, output.Starts);
            Assert.False(player.IsRecording || player.PlayingMaster || player.OutputActive || player.StartingToPlay);
            Assert.Empty(empty.parts);
            Assert.Equal(73, doc.playPosTick);
            Assert.Equal(counts, doc.GetUtvCopyCounts());
        } finally {
            player.StopPlayback();
            player.AudioOutput = previous.AudioOutput;
            using var ui = DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false);
            doc.ExecuteCmd(new LoadProjectNotification(previous.Project));
            doc.ExecuteCmd(new SetPlayPosTickNotification(previous.playPosTick));
            doc.Recovered = previous.Recovered;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AuditionIsBoundedCanBeCancelledAndNeverTouchesHistoryOrCursor(bool cancel) {
        var player = PlaybackManager.Inst;
        var previous = player.AudioOutput;
        var doc = DocManager.Inst;
        var previousProject = doc.Project;
        var previousPosition = doc.playPosTick;
        var recovered = doc.Recovered;
        // Continuations may be running on a different xUnit worker after audio decoding.
        // Execute each synchronous document transaction on the current test dispatcher.
        void Load(UProject value, int position) {
            using var ui = DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false);
            doc.ExecuteCmd(new LoadProjectNotification(value));
            doc.ExecuteCmd(new SetPlayPosTickNotification(position));
            Assert.Same(value, doc.Project);
        }
        var output = new ProbeOutput { Hold = cancel };
        wave.Load(project);
        var draft = new UWavePart {
            FilePath = WriteWave("mix.wav", .2f), position = 240, trim = 480,
            instrument = new UInstrumentClip { Notes = { new UInstrumentNote() } },
        };
        await draft.LoadForAuditionAsync(project);
        File.Delete(draft.FilePath);
        Assert.Null(await draft.Peaks);
        await wave.Peaks;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try {
            player.AudioOutput = output;
            Load(project, 73);
            var counts = doc.GetUtvCopyCounts();
            var revision = doc.Revision;
            var audition = player.AuditionInstrumentAsync(project, wave, draft, _ => { }, stop.Token);
            await Task.WhenAny(output.Started.Task, audition).WaitAsync(TimeSpan.FromSeconds(10));
            if (cancel) {
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => audition);
            } else {
                await audition;
                Assert.Equal(44100, output.Samples); // exactly half a second of stereo
                Assert.InRange(output.Peak, .01f, .2f);
            }
            Assert.Equal(1, output.Starts);
            Assert.False(player.PlayingMaster || player.OutputActive || player.StartingToPlay);
            Assert.Same(wave, Assert.Single(project.parts));
            Assert.Equal(73, doc.playPosTick);
            Assert.Equal(revision, doc.Revision);
            Assert.Equal(counts, doc.GetUtvCopyCounts());
        } finally {
            player.StopPlayback();
            player.AudioOutput = previous;
            Load(previousProject, previousPosition);
            doc.Recovered = recovered;
        }
    }

    sealed class TestOutput(Action duringInit = null) : IAudioOutput {
        public int Starts;
        public PlaybackState PlaybackState => PlaybackState.Stopped;
        public int DeviceNumber => 0;
        public void Init(ISampleProvider sampleProvider) => duringInit?.Invoke();
        public void Play() => Interlocked.Increment(ref Starts);
        public void Pause() { }
        public void Stop() { }
        public long GetPosition() => 0;
        public void SelectDevice(Guid guid, int deviceNumber) { }
        public List<AudioOutputDevice> GetOutputDevices() => new();
    }

    [Fact]
    public async Task StopWhileSettingUpTheDeviceCannotStartThePreparedBlock() {
        wave.Load(project);
        await wave.Peaks;
        var player = PlaybackManager.Inst;
        var previous = player.AudioOutput;
        var initialized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new TestOutput(() => {
            player.StopPlayback();
            initialized.TrySetResult();
        });
        try {
            player.AudioOutput = output;
            player.Play(project, 0);
            await initialized.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(60);
            Assert.False(player.StartingToPlay || player.PlayingMaster);
            Assert.Equal(0, output.Starts);
        } finally {
            player.StopPlayback();
            player.AudioOutput = previous;
        }
    }

    [Fact]
    public async Task StopWhileWaitingForAudioCannotStartLatePlayback() {
        wave.Load(project, OpenDelayed);
        await decoding.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var player = PlaybackManager.Inst;
        var previous = player.AudioOutput;
        var output = new TestOutput();
        try {
            player.AudioOutput = output;
            player.Play(project, 0);
            await Task.Delay(60);
            Assert.True(player.StartingToPlay);
            player.StopPlayback();
            gate.Set();
            await wave.Peaks;
            await Task.Delay(60);
            Assert.False(player.StartingToPlay);
            Assert.Equal(0, output.Starts);
        } finally {
            gate.Set();
            player.StopPlayback();
            player.AudioOutput = previous;
        }
    }

    public void Dispose() {
        gate.Set();
        wave.Peaks?.GetAwaiter().GetResult();
        gate.Dispose();
        dispatcher.Dispose();
        folder.Delete(true);
    }
}
