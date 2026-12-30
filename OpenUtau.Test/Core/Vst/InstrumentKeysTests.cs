#nullable enable
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

[Collection("UtvDesktop")]
public sealed class InstrumentKeysTests(ITestOutputHelper log) {
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeysUseTheSelectedOutputAndKeepTheResidentTimelineThroughOverdub(bool native) {
        using var synth = native ? new LocalSynth() : null;
        var project = OpenUtau.Core.Format.Ustx.Create();
        var track = project.tracks[0];
        track.Sound = UTrackSound.Instrument(synth?.Entry.Uid ?? BuiltinInstruments.Piano, "Keys");
        var part = InstrumentScore.CreatePart(project, 0, 0, "Chord", [
            new() { Key = 47, Tick = 3840, Length = 960, Velocity = 90, Channel = 1 }
        ]);
        project.parts.Add(part);
        var player = PlaybackManager.Inst;
        var doc = DocManager.Inst;
        var previous = (doc.Project, doc.playPosTick, doc.Recovered, doc.EnableUtvRecovery, player.AudioOutput);
        var device = new LiveInstrumentPlaybackTests.Device();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var sound = LiveSound.ForTrack(track);
        var buffer = new float[512];
        void Load(UProject p, int tick) {
            using var ui = DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false);
            doc.ExecuteCmd(new LoadProjectNotification(p));
            doc.ExecuteCmd(new SetPlayPosTickNotification(tick));
        }
        async Task<int> Listen() {
            await player.LiveInstruments.PendingKeys.WaitAsync(token);
            for (int i = 0; i < 60; ++i) {
                Assert.Equal(buffer.Length, device.Output.Read(buffer, 0, buffer.Length));
                Assert.True(buffer.All(float.IsFinite));
                if (buffer.Any(x => Math.Abs(x) > 1e-5)) return i * (buffer.Length / 2);
                await Task.Delay(6, token);
            }
            throw new InvalidOperationException("No keyboard audio reached the chosen output.");
        }
        try {
            doc.EnableUtvRecovery = false;
            player.AudioOutput = device;
            Load(project, 0);
            var revision = doc.Revision;
            await player.LiveInstruments.WarmAsync(LiveInstrumentPlan.ForAssignment(project, track)).WaitAsync(token);
            var pid = player.LiveInstruments.Status(sound).Pid;
            Assert.True(pid > 0);
            var watch = Stopwatch.StartNew();
            var down = player.PressInstrumentKey(project, track, 67, 94, 1);
            Assert.NotNull(down);
            Assert.True(Assert.IsType<OpenUtau.Audio.CallbackTrackedSampleProvider>(device.Output).NeedsShortBuffer);
            // Releasing before the producer launches must still produce a short audition.
            down.Dispose();
            await device.Started.WaitAsync(token);
            var frame = await Listen();
            log.WriteLine($"First keyboard block, native={native}: frame {frame}, elapsed {watch.Elapsed.TotalMilliseconds:F1}ms");
            Assert.InRange(frame, 0, 768);
            Assert.False(player.PlayingMaster);
            Assert.Equal(pid, player.LiveInstruments.Status(sound).Pid);
            Assert.Equal(1, player.LiveInstruments.Count);
            using (DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false)) player.Play(project, 0);
            await device.Started.WaitAsync(token);
            while (player.StartingToPlay) await Task.Delay(1, token);
            var output = device.Output;
            Assert.True(Assert.IsType<OpenUtau.Audio.CallbackTrackedSampleProvider>(output).NeedsShortBuffer);
            var stops = device.Stops;
            Assert.True(player.PlayingMaster);
            Assert.Equal(buffer.Length, output.Read(buffer, 0, buffer.Length));
            Assert.DoesNotContain(buffer, x => Math.Abs(x) > 1e-5);
            using var key = player.PressInstrumentKey(project, track, 60, 112, 1);
            using var second = player.PressInstrumentKey(project, track, 64, 80, 1);
            Assert.NotNull(key);
            Assert.NotNull(second);
            frame = await Listen();
            log.WriteLine($"Keyboard alongside the transport, native={native}: frame {frame}");
            Assert.Equal(2, player.LiveInstruments.Count);
            Assert.True(player.PlayingMaster);
            Assert.Equal(stops, device.Stops);
            Assert.Same(output, device.Output);
            Assert.Equal(pid, player.LiveInstruments.Status(sound).Pid);
            Assert.Equal(revision, doc.Revision);
            Assert.Single(part.notes);
            player.StopPlayback();
            Assert.Equal(1, player.LiveInstruments.Count);
            Assert.Equal(pid, player.LiveInstruments.Status(sound).Pid);
            Load(OpenUtau.Core.Format.Ustx.Create(), 0);
            Assert.Null(player.PressInstrumentKey(project, track, 60));
            Assert.Equal(0, player.LiveInstruments.Count);
        } finally {
            player.StopPlayback();
            await player.ReleaseInstrumentsAsync();
            player.AudioOutput = previous.AudioOutput;
            Load(previous.Project, previous.playPosTick);
            doc.Recovered = previous.Recovered;
            doc.EnableUtvRecovery = previous.EnableUtvRecovery;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordingAnEmptyTrackCanStartWithARestAndNeverTakesOverTheDevice(bool native) {
        using var synth = native ? new LocalSynth() : null;
        var project = OpenUtau.Core.Format.Ustx.Create();
        var track = project.tracks[0];
        track.Sound = UTrackSound.Instrument(synth?.Entry.Uid ?? BuiltinInstruments.Piano, "Armed");
        var part = InstrumentScore.CreatePart(project, 0, 0, "Empty", []);
        project.parts.Add(part);
        var other = new UTrack(project) { TrackNo = 1, Sound = UTrackSound.Instrument(BuiltinInstruments.Pad, "Other") };
        project.tracks.Add(other);
        var doc = DocManager.Inst;
        var player = PlaybackManager.Inst;
        var previous = (doc.Project, doc.playPosTick, doc.Recovered, doc.EnableUtvRecovery, player.AudioOutput);
        var device = new LiveInstrumentPlaybackTests.Device();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var request = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        Task? recording = null;
        void Load(UProject p, int tick) {
            using var ui = DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false);
            doc.ExecuteCmd(new LoadProjectNotification(p));
            doc.ExecuteCmd(new SetPlayPosTickNotification(tick));
        }
        try {
            doc.EnableUtvRecovery = false;
            player.AudioOutput = device;
            Load(project, 0);
            var revision = doc.Revision;
            var clock = new RecordClock(project, 0, false, false);
            recording = player.RecordInstrumentAsync(project, track, clock, _ => { }, request.Token);
            await Task.WhenAny(recording, device.Started.WaitAsync(timeout.Token));
            if (recording.IsCompleted) await recording;
            timeout.Token.ThrowIfCancellationRequested();
            var output = device.Output;
            Assert.True(Assert.IsType<OpenUtau.Audio.CallbackTrackedSampleProvider>(output).NeedsShortBuffer);
            var buffer = new float[512];
            Assert.True(player.IsRecording);
            Assert.Null(player.PressInstrumentKey(project, other, 60));
            for (int i = 0; i < 400; i++) {
                Assert.Equal(buffer.Length, output.Read(buffer, 0, buffer.Length));
                device.Position += buffer.Length * sizeof(float);
                Assert.DoesNotContain(buffer, s => s != 0);
            }
            int stops = device.Stops;
            player.Play(project, 480);
            using var key = player.PressInstrumentKey(project, track, 65, 98);
            Assert.NotNull(key);
            await player.LiveInstruments.PendingKeys.WaitAsync(timeout.Token);
            Assert.Equal(buffer.Length, output.Read(buffer, 0, buffer.Length));
            Assert.Contains(buffer, s => Math.Abs(s) > 1e-5);
            Assert.Equal(stops, device.Stops);
            Assert.Same(output, device.Output);
            Assert.Empty(part.notes);
            Assert.Equal(revision, doc.Revision);
            request.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => recording);
            Assert.False(player.IsRecording);
            Assert.Equal(0, player.LiveInstruments.Count);
        } finally {
            request.Cancel();
            if (recording != null) try { await recording; } catch (OperationCanceledException) { }
            player.StopPlayback();
            await player.ReleaseInstrumentsAsync();
            player.AudioOutput = previous.AudioOutput;
            Load(previous.Project, previous.playPosTick);
            doc.Recovered = previous.Recovered;
            doc.EnableUtvRecovery = previous.EnableUtvRecovery;
        }
    }
}
