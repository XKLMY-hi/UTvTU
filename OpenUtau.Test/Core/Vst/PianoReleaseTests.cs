#nullable enable
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Audio;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

[Collection("UtvDesktop")]
public sealed class PianoReleaseTests(ITestOutputHelper log) {
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LastKeyAndScoreReleaseIntoSilenceAndEndTheDeviceRead(bool playing) {
        var doc = DocManager.Inst;
        var player = PlaybackManager.Inst;
        var previous = (doc.Project, doc.playPosTick, doc.Recovered, doc.EnableUtvRecovery, player.AudioOutput);
        var device = new LiveInstrumentPlaybackTests.Device();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        var project = OpenUtau.Core.Format.Ustx.Create();
        var track = project.tracks[0];
        track.Sound = UTrackSound.Instrument(BuiltinInstruments.Piano, "Studio Piano");
        project.parts.Add(InstrumentScore.CreatePart(project, 0, 0, "Piano", [
            new() { Key = 57, Tick = 0, Length = 240, Velocity = 99, Channel = 1 }
        ]));
        try {
            doc.EnableUtvRecovery = false;
            player.AudioOutput = device;
            LiveInstrumentPlaybackTests.Load(project);
            await player.LiveInstruments.WarmAsync(LiveInstrumentPlan.ForAssignment(project, track)).WaitAsync(token);
            if (playing) {
                player.Play(project, 0);
                await device.Started.WaitAsync(token);
                while (player.StartingToPlay) await Task.Delay(1, token);
            }
            // Press and release within the same device period, then play a chord
            // and retrigger one key. A late release of its old handle must be safe.
            var first = player.PressInstrumentKey(project, track, 60, 112)!;
            first.Dispose();
            if (!playing) await device.Started.WaitAsync(token);
            await player.LiveInstruments.PendingKeys.WaitAsync(token);
            var output = new DeviceWaveProvider(device.Output);
            const int frames = 441;
            var bytes = new byte[(frames * 2 + 6) * sizeof(float)];
            var samples = new float[frames * 2 + 6];
            int lastAudible = -1, lastRead = -1;
            float maximum = 0, tail = 0;
            IDisposable? left = null, right = null;
            var timer = Stopwatch.StartNew();
            for (int block = 0; block < 435; ++block) {
                if (block == 16) {
                    left = player.PressInstrumentKey(project, track, 60, 98);
                    right = player.PressInstrumentKey(project, track, 67, 96);
                } else if (block == 24) {
                    var old = left!;
                    left = player.PressInstrumentKey(project, track, 60, 99);
                    old.Dispose();
                } else if (block == 30) {
                    left!.Dispose();
                    right!.Dispose();
                    await player.LiveInstruments.PendingKeys.WaitAsync(token);
                }
                // Windows reuses one byte array across callbacks.
                int n = output.Read(bytes, 8, frames * 2 * sizeof(float)) / sizeof(float);
                Buffer.BlockCopy(bytes, 0, samples, 0, bytes.Length);
                if (n == 0) break;
                lastRead = block;
                float peak = 0;
                for (int i = 2; i < n + 2; i++) peak = Math.Max(peak, Math.Abs(samples[i]));
                Assert.True(float.IsFinite(peak));
                maximum = Math.Max(peak, maximum);
                if (block > 160) tail = Math.Max(peak, tail);
                if (peak > .00001f) lastAudible = block;
                var wait = (block + 1) * 10 - (int)timer.ElapsedMilliseconds;
                if (wait > 0) await Task.Delay(wait, token);
            }
            log.WriteLine($"play={playing} peak={maximum:G6} last nonzero={lastAudible}0ms tail={tail:G6} last device read={lastRead}0ms");
            Assert.InRange(maximum, .01f, .99f);
            Assert.InRange(lastAudible, 30, 160);
            Assert.Equal(0f, tail);
            Assert.InRange(lastRead, lastAudible, 420);
        } finally {
            player.StopPlayback();
            await player.ReleaseInstrumentsAsync();
            player.AudioOutput = previous.AudioOutput;
            LiveInstrumentPlaybackTests.Load(previous.Project, previous.playPosTick);
            doc.Recovered = previous.Recovered;
            doc.EnableUtvRecovery = previous.EnableUtvRecovery;
        }
    }
}
