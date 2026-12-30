#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using OpenUtau.Audio;
using OpenUtau.Core;
using OpenUtau.Core.Export;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

[Collection("UtvDesktop")]
public sealed class LiveInstrumentPlaybackTests(ITestOutputHelper log) {
    internal sealed class Device : IAudioOutput {
        public PlaybackState PlaybackState { get; private set; }
        public int DeviceNumber => 0;
        public ISampleProvider Output = null!;
        internal int Stops;
        public readonly SemaphoreSlim Started = new(0);
        public void Init(ISampleProvider sampleProvider) => Output = sampleProvider;
        public void Play() {
            PlaybackState = PlaybackState.Playing;
            Started.Release();
        }
        public void Pause() => PlaybackState = PlaybackState.Paused;
        public void Stop() {
            Stops++;
            PlaybackState = PlaybackState.Stopped;
        }
        internal long Position;
        public long GetPosition() => Position;
        public void SelectDevice(Guid guid, int deviceNumber) { }
        public List<AudioOutputDevice> GetOutputDevices() => new();
    }

    internal static void Load(UProject project, int position = 0) {
        using var ui = DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false);
        DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
        DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(position));
        Assert.Same(project, DocManager.Inst.Project);
    }

#if WINDOWS
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task WindowsFirstDeviceQueueFitsThePreparedEditableInstrument(bool system, bool vst) {
        using var synth = vst ? new LocalSynth() : null;
        var project = SharedScorePlaybackTests.Project(synth?.Entry.Uid ?? BuiltinInstruments.Pad);
        var player = PlaybackManager.Inst;
        var doc = DocManager.Inst;
        var previous = (doc.Project, doc.playPosTick, doc.Recovered, doc.EnableUtvRecovery, player.AudioOutput);
        var device = new Device();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try {
            doc.EnableUtvRecovery = false;
            player.AudioOutput = device;
            Load(project);
            player.Play(project, 0);
            await device.Started.WaitAsync(timeout.Token);
            while (player.StartingToPlay) await Task.Delay(1, timeout.Token);
            // Shared WASAPI fills the endpoint before Start. WaveOut queues
            // both buffers back-to-back before waiting on the first event.
            var output = device.Output;
            var (latency, buffers) = OpenUtau.App.NAudioOutput.OutputQueue(output, system);
            Assert.Equal(system ? (200, 1) : (300, 2), OpenUtau.App.NAudioOutput.OutputQueue(
                new CallbackTrackedSampleProvider(output), system));
            var format = output.WaveFormat;
            int bytes = format.ConvertLatencyToByteSize((latency + buffers - 1) / buffers);
            var samples = new float[bytes / sizeof(float)];
            float peak = 0;
            for (int i = 0; i < buffers; ++i) {
                Assert.Equal(samples.Length, output.Read(samples, 0, samples.Length));
                peak = Math.Max(peak, samples.Max(Math.Abs));
            }
            var status = player.LiveInstruments.Status(LiveSound.ForTrack(project.tracks[0]));
            log.WriteLine($"Initial queue system={system} vst={vst} total={buffers * samples.Length / 2} frames drops={status.Drops} peak={peak:F5}");
            Assert.False(status.Failed);
            Assert.Equal(0, status.Drops);
            Assert.InRange(buffers * samples.Length / 2, 1, 1024);
            Assert.True(peak > .0001f);
        } finally {
            player.StopPlayback();
            await player.ReleaseInstrumentsAsync();
            player.AudioOutput = previous.AudioOutput;
            Load(previous.Project, previous.playPosTick);
            doc.Recovered = previous.Recovered;
            doc.EnableUtvRecovery = previous.EnableUtvRecovery;
        }
    }
#endif

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditingPianoNotesAndUndoKeepTheSamePlayingDeviceAndProcessor(bool vst) {
        using var synth = vst ? new LocalSynth() : null;
        var project = SharedScorePlaybackTests.Project(synth?.Entry.Uid ?? BuiltinInstruments.Piano);
        var track = project.tracks[0];
        var part = (UVoicePart)project.parts.Single();
        var note = part.notes.Single(n => n.tone == 64);
        var player = PlaybackManager.Inst;
        var doc = DocManager.Inst;
        var previous = (doc.Project, doc.playPosTick, doc.Recovered, doc.EnableUtvRecovery, player.AudioOutput);
        var device = new Device();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var key = LiveSound.ForTrack(track);
        async Task Started() {
            await device.Started.WaitAsync(timeout.Token);
            while (player.StartingToPlay) await Task.Delay(1, timeout.Token);
        }
        void Apply(UCommand cmd) {
            doc.StartUndoGroup();
            doc.ExecuteCmd(cmd);
            doc.EndUndoGroup();
        }
        try {
            doc.EnableUtvRecovery = false;
            player.AudioOutput = device;
            Load(project);
            player.Play(project, 0);
            await Started();
            int pid = player.LiveInstruments.Status(key).Pid;
            int stops = device.Stops;
            var master = device.Output;
            var buffer = new float[1024];
            Assert.Equal(buffer.Length, master.Read(buffer, 0, buffer.Length));
            using (DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false)) {
                Apply(new MoveNoteCommand(part, note, 24, 1));
                Apply(new SetNotePerformanceCommand(part, [note], p => p with { Velocity = 123 }));
                // Extend past the old final release, shorten and then extend again.
                var added = project.CreateNote(68, 960, 120);
                Apply(new AddNoteCommand(part, added));
                Apply(new RemoveNoteCommand(part, added));
                doc.Undo();
                Assert.Contains(added, part.notes);
                Assert.Equal((65, 123), (note.tone, note.Playing.Velocity));
            }
            float peak = 0;
            for (int block = 0; block < 36; block++) {
                await Task.Delay(12, timeout.Token);
                Assert.Equal(buffer.Length, master.Read(buffer, 0, buffer.Length));
                peak = Math.Max(peak, buffer.Max(Math.Abs));
            }
            Assert.True(peak > .0001f);
            Assert.Same(master, device.Output);
            Assert.Equal(stops, device.Stops);
            Assert.True(player.PlayingMaster);
            Assert.Equal((pid, 0, false), player.LiveInstruments.Status(key));
            // A new source really does require a different graph.
            using (DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false)) {
                Apply(new SetTrackSoundCommand(project, track, UTrackSound.Instrument(BuiltinInstruments.Pad, "Pad")));
            }
            await Started();
            Assert.NotSame(master, device.Output);
            Assert.True(device.Stops > stops);
            Assert.True(player.PlayingMaster);
        } finally {
            player.StopPlayback();
            await player.ReleaseInstrumentsAsync();
            player.AudioOutput = previous.AudioOutput;
            Load(previous.Project, previous.playPosTick);
            doc.Recovered = previous.Recovered;
            doc.EnableUtvRecovery = previous.EnableUtvRecovery;
        }
    }

    [Fact]
    public async Task DraggingTheRulerRepositionsOnceAndResumesOnlyAnActiveTransport() {
        using var synth = new LocalSynth();
        var project = OpenUtau.Core.Format.Ustx.Create();
        var part = LocalSynth.Clip(project, 0, synth.Entry.Uid);
        project.parts.Add(part);
        var player = PlaybackManager.Inst;
        var doc = DocManager.Inst;
        var previous = (doc.Project, doc.playPosTick, doc.Recovered, doc.EnableUtvRecovery, player.AudioOutput);
        var device = new Device();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var key = LiveSound.For(project, part);
        async Task Started() {
            await device.Started.WaitAsync(timeout.Token);
            while (player.StartingToPlay) await Task.Delay(1, timeout.Token);
        }
        try {
            doc.EnableUtvRecovery = false;
            player.AudioOutput = device;
            Load(project);
            using (DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false)) {
                player.BeginTimelineSeek(-220)!.Finish();
                Assert.Equal(0, doc.playPosTick);
                Assert.False(player.PlayingMaster);
                doc.ExecuteCmd(new SetRangeSelectionNotification(120, 720));
                player.PlayOrPause();
            }
            await Started();
            int pid = player.LiveInstruments.Status(key).Pid;
            Assert.True(pid > 0);
            using (DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false)) {
                int stops = device.Stops;
                var drag = player.BeginTimelineSeek(240)!;
                for (int i = 0; i < 300; ++i) drag.Move(241 + i);
                Assert.Equal(stops + 1, device.Stops);
                Assert.Equal(540, doc.playPosTick);
                Assert.False(player.PlayingMaster);
                drag.Finish();
                drag.Move(0);
                drag.Finish();
            }
            await Started();
            Assert.Equal(540, player.StartTick);
            var buffer = new float[1024];
            Assert.Equal(buffer.Length, device.Output.Read(buffer, 0, buffer.Length));
            Assert.True(buffer.Any(sample => Math.Abs(sample) > .00001f));
            Assert.Equal((pid, 0, false), player.LiveInstruments.Status(key));
            using (DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false)) {
                player.BeginTimelineSeek(900)!.Finish();
            }
            await Started();
            Assert.Equal(120, player.StartTick);
            using (DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false)) {
                var cancel = player.BeginTimelineSeek(400)!;
                player.StopPlayback();
                cancel.Move(460);
                cancel.Finish();
                Assert.Equal(400, doc.playPosTick);
                Assert.False(player.PlayingMaster);
                Assert.Equal(0, device.Started.CurrentCount);
                player.PlayOrPause();
            }
            await Started();
            using (DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false)) {
                player.PausePlayback();
                player.BeginTimelineSeek(250)!.Finish();
                Assert.False(player.PlayingMaster);
                Assert.Equal(250, doc.playPosTick);
                Assert.Equal(0, device.Started.CurrentCount);
            }
        } finally {
            player.StopPlayback();
            await player.ReleaseInstrumentsAsync();
            player.AudioOutput = previous.AudioOutput;
            Load(previous.Project, previous.playPosTick);
            doc.Recovered = previous.Recovered;
            doc.EnableUtvRecovery = previous.EnableUtvRecovery;
        }
    }

    [Fact]
    public async Task MasterTransportKeepsARealInstrumentThroughStopPauseSeekAndDisposesItOnProjectChange() {
        using var synth = new LocalSynth();
        var project = OpenUtau.Core.Format.Ustx.Create();
        var part = LocalSynth.Clip(project, 0, synth.Entry.Uid);
        project.parts.Add(part);
        var player = PlaybackManager.Inst;
        var doc = DocManager.Inst;
        var previous = (doc.Project, doc.playPosTick, doc.Recovered, doc.EnableUtvRecovery, player.AudioOutput);
        var device = new Device();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var key = LiveSound.For(project, part);
        try {
            doc.EnableUtvRecovery = false;
            player.AudioOutput = device;
            Load(project);
            Assert.Equal(0, player.LiveInstruments.Count);
            async Task<double> Play(int tick) {
                var begin = Stopwatch.GetTimestamp();
                player.Play(project, tick);
                await device.Started.WaitAsync(token);
                while (player.StartingToPlay) await Task.Delay(1, token);
                return Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            }
            var buffer = new float[1024];
            void CheckAudio() {
                Assert.Equal(buffer.Length, device.Output.Read(buffer, 0, buffer.Length));
                Assert.True(buffer.All(float.IsFinite));
                Assert.True(buffer.Any(val => Math.Abs(val) > .00001f));
            }
            var cold = await Play(0);
            int pid = player.LiveInstruments.Status(key).Pid;
            Assert.True(pid > 0);
            CheckAudio();
            player.PausePlayback();
            Assert.Equal(PlaybackState.Paused, device.PlaybackState);
            var graph = device.Output;
            await Play(0);
            Assert.Same(graph, device.Output);
            CheckAudio();
            player.StopPlayback();
            Assert.Equal(pid, player.LiveInstruments.Status(key).Pid);
            var warm = await Play(0);
            Assert.NotSame(graph, device.Output);
            CheckAudio();
            // Do not reset the plug-in or recreate its worker for a fader movement.
            player.OnNext(new VolumeChangeNotification(0, -24), false);
            device.Output.Read(buffer, 0, buffer.Length);
            device.Output.Read(buffer, 0, buffer.Length);
            device.Output.Read(buffer, 0, buffer.Length);
            Assert.True(buffer.All(x => Math.Abs(x) < 0.00001f));
            var seek = await Play(480);
            CheckAudio();
            Assert.Equal((pid, 0, false), player.LiveInstruments.Status(key));
            Assert.Empty(part.FilePath);
            Assert.Null(part.Samples);
            log.WriteLine($"Live perf transport cold={cold:F1}ms warm={warm:F1}ms seek={seek:F1}ms, one PID={pid}");
            using var child = Process.GetProcessById(pid);
            Load(OpenUtau.Core.Format.Ustx.Create());
            Assert.Equal(0, player.LiveInstruments.Count);
            await child.WaitForExitAsync(token);
        } finally {
            player.StopPlayback();
            await player.ReleaseInstrumentsAsync();
            player.AudioOutput = previous.AudioOutput;
            Load(previous.Project, previous.playPosTick);
            doc.Recovered = previous.Recovered;
            doc.EnableUtvRecovery = previous.EnableUtvRecovery;
        }
    }

    [Fact]
    public async Task CancelledSeekDoesNotDestroyTheAdoptedSessionOrPlayAnOldSchedule() {
        using var synth = new LocalSynth();
        var project = OpenUtau.Core.Format.Ustx.Create();
        var part = LocalSynth.Clip(project, 0, synth.Entry.Uid);
        project.parts.Add(part);
        var rack = new LiveInstrumentRack();
        var plan = Assert.Single(LiveInstrumentPlan.Capture(project, [part]));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var session = await InstrumentAudition.OpenAsync(part.instrument!, project, 0, token, InstrumentOutput.Resident);
        try {
            await rack.WarmAsync(plan, session);
            using var transport = new CancellationTokenSource();
            var stale = rack.PrepareAsync(plan, 0, transport.Token);
            transport.Cancel();
            try { await stale; } catch (OperationCanceledException) { }
            var before = await rack.PrepareAsync(plan, 0, token);
            var mix = new float[1024];
            Assert.Equal(1024, before.Mix(0, mix, 0, 1024));
            Assert.True(mix.Any(x => x != 0));
            part.instrument!.Notes[0].Tick = 120;
            part.Load(project);
            var edited = Assert.Single(LiveInstrumentPlan.Capture(project, [part]));
            var next = await rack.PrepareAsync(edited, 0, token);
            before.Retire();
            Assert.Equal(session.ProcessId, rack.Status(plan.Sound).Pid);
            Array.Clear(mix);
            Assert.Equal(1024, next.Mix(0, mix, 0, 1024));
            Assert.True(mix.All(x => Math.Abs(x) < .00001f), $"Residual peak: {mix.Max(Math.Abs):F7}");
            Assert.Equal(0, next.Underruns);
            project.parts.Clear();
            await rack.Reconcile(project);
            Assert.Equal(0, rack.Count);
            Assert.False(session.IsAlive);
        } finally { await rack.ClearAsync(); }
    }

    [Fact]
    public async Task NaturalNoteOffNearThePrefetchBoundaryLeavesTheNextPickupSilent() {
        using var synth = new LocalSynth();
        var project = OpenUtau.Core.Format.Ustx.Create();
        var part = LocalSynth.Clip(project, 0, synth.Entry.Uid);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var session = await InstrumentAudition.OpenAsync(part.instrument!, project, 0, token, InstrumentOutput.Resident);
        var ring = session.Stream!;
        var clock = InstrumentClock.Capture(project.timeAxis, 0, 44100, project.resolution);
        int pid = session.ProcessId, generation = 0;
        const int reserve = InstrumentStreamWriter.Reserve;
        var samples = new float[4096];
        float residual = 0;
        foreach (int distance in new[] { 1, 256, 1024, 4096, 5052, 8192 }) {
            // No consumer reads yet, so the last block always ends at reserve.
            // The note is no longer held, but the envelope may still be audible.
            await session.StartStreamAsync(new(++generation, 0, reserve * 2,
                [new(0, 0, reserve - distance, 66, .7f)], clock), token);
            Assert.True(SpinWait.SpinUntil(() => ring.BufferedFrames(generation) >= reserve, 5000));
            if ((generation & 2) != 0) ring.Retire(generation);
            await session.StartStreamAsync(new(++generation, 0, reserve * 2,
                [new(0, 2048, reserve * 2, 62, .7f)], clock), token);
            Assert.Equal(2048, ring.Read(generation, 0, samples));
            var peak = samples.Max(Math.Abs);
            log.WriteLine($"Release distance={distance} silencePeak={peak:F7}");
            residual = Math.Max(peak, residual);
            Assert.Equal(2048, ring.Read(generation, 2048, samples));
            Assert.True(samples.Any(x => Math.Abs(x) > .00001f));
            Assert.Equal(pid, session.ProcessId);
        }
        Assert.True(residual < .00001f, $"Residual peak after note-off: {residual:F7}");
    }

    [Fact]
    public async Task LostWorkerIsReportedAndTheNextPlayRestoresOnlyThatSound() {
        using var synth = new LocalSynth();
        var project = OpenUtau.Core.Format.Ustx.Create();
        var part = LocalSynth.Clip(project, 0, synth.Entry.Uid);
        var plan = Assert.Single(LiveInstrumentPlan.Capture(project, [part]));
        var rack = new LiveInstrumentRack();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        try {
            var source = await rack.PrepareAsync(plan, 0, token);
            var original = rack.Status(plan.Sound).Pid;
            Assert.True(original > 0);
            Assert.Equal(new LiveInstrumentStatus(1, 0, 0, 0, null), rack.Snapshot());
            using var child = Process.GetProcessById(original);
            Assert.Equal(Path.Combine(AppContext.BaseDirectory, "OpenUtau.exe"), child.MainModule!.FileName,
                ignoreCase: true);
            child.Kill(); // only the isolated child created for this test
            await child.WaitForExitAsync(token);
            Assert.True(SpinWait.SpinUntil(() => rack.Snapshot().Failed == 1, 5000));
            Assert.Equal("Synth", rack.Snapshot().Problem);
            var buffer = Enumerable.Repeat(.4f, 1024).ToArray();
            Assert.Equal(2 * 80000 + buffer.Length, source.Mix(80000 * 2, buffer, 0, buffer.Length));
            Assert.True(buffer.All(value => value == .4f));
            var restored = await rack.PrepareAsync(plan, 0, token);
            Assert.NotEqual(original, rack.Status(plan.Sound).Pid);
            Assert.Equal(new LiveInstrumentStatus(1, 0, 0, 0, null), rack.Snapshot());
            Array.Clear(buffer);
            restored.Mix(0, buffer, 0, buffer.Length);
            Assert.True(buffer.Any(value => Math.Abs(value) > .00001f));
        } finally { await rack.ClearAsync(); }
        Assert.Equal(default, rack.Snapshot());
    }

    [Fact]
    public void UnavailableInstrumentIsNotMisreportedAsAnEmptyWaveOrSilentlyExported() {
        using var ui = DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false);
        var project = OpenUtau.Core.Format.Ustx.Create();
        var part = LocalSynth.Clip(project, uid: "unregistered-" + Guid.NewGuid());
        project.parts.Add(part);
        var options = new ExportAudioOptions { EndTick = part.End };
        var problem = Assert.Throws<MessageCustomizableException>(() =>
            RenderEngine.ValidateExportWaves(project, options, default));
        Assert.Contains("Synth", problem.Message);
        CancellationTokenSource handle = null!;
        var rack = new LiveInstrumentRack();
        try {
            using var lifetime = RenderCancellationLease.Replace(ref handle);
            var error = Assert.Throws<MessageCustomizableException>(() =>
                RenderEngine.RenderPlayback(project, lifetime, 0, -1, -1, _ => Assert.Fail("Expected failure"), rack: rack));
            Assert.Contains("Synth", error.Message);
            Assert.IsType<FileNotFoundException>(error.SubstanceException);
            Assert.Equal(new LiveInstrumentStatus(0, 0, 1, 0, "Synth"), rack.Snapshot());
        } finally {
            RenderCancellationLease.Retire(ref handle);
            rack.ClearAsync().GetAwaiter().GetResult();
        }
    }
}
