#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using OpenUtau.Core;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

[Collection("UtvDesktop")]
public sealed class PickerPreviewTests {
    sealed class Samples(float[] input) : ISampleProvider {
        int read;
        public WaveFormat WaveFormat => WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);
        public int Read(float[] buffer, int offset, int count) {
            int take = Math.Min(Math.Min(count, 1702), input.Length - read);
            Array.Copy(input, read, buffer, offset, take);
            read += take;
            return take;
        }
    }

    [Fact]
    public void StreamingPreviewPreservesEverySampleAcrossWrapAndPartialReads() {
        var data = Enumerable.Range(0, 205102).Select(i => (i % 127 - 63) / 128f).ToArray();
        data[70000] = float.NaN;
        var input = new Samples(data);
        var monitor = new PreviewMonitor();
        var ring = new SamplePreview();
        var clip = new PreviewMonitor.Request("sample") { Input = ring };
        monitor.Replace(clip);
        float[] buffer = new float[744];
        int total = 0;
        while (!clip.Finished) {
            ring.Fill(input);
            Array.Fill(buffer, .25f);
            int read = monitor.Mix(0, buffer, 3, 737);
            Assert.Equal(.25f, buffer[2]);
            Assert.Equal(.25f, buffer[740]);
            for (int i = 0; i < read; i++, total++) {
                float expected = float.IsFinite(data[total]) ? data[total] : 0;
                Assert.Equal(.25f + expected, buffer[i + 3]);
            }
        }
        Assert.Equal(data.Length, total);
        Assert.True(monitor.Remove(clip));
        Assert.Equal(0, monitor.Read(buffer, 0, 644));
        Assert.All(buffer.Take(644), sample => Assert.Equal(0, sample));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SoundAndSamplePreviewUseTheSelectedOutputWithoutRewindingPlayback(bool vst) {
        using var synth = vst ? new LocalSynth() : null;
        var sound = UTrackSound.Instrument(synth?.Entry.Uid ?? BuiltinInstruments.Piano, "Preview");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var project = SharedScorePlaybackTests.Project();
        project.parts[0].position = 12000; // The original backing starts after all preview assertions.
        var player = PlaybackManager.Inst;
        var doc = DocManager.Inst;
        var previous = (doc.Project, doc.playPosTick, doc.Recovered, doc.EnableUtvRecovery, player.AudioOutput);
        var device = new LiveInstrumentPlaybackTests.Device();
        var temp = Directory.CreateTempSubdirectory();
        var path = Path.Combine(temp.FullName, "monitor.wav");
        var second = Path.Combine(temp.FullName, "other.wav");
        using (var writer = new WaveFileWriter(path, new WaveFormat(48000, 16, 1))) {
            writer.WriteSamples(Enumerable.Repeat(.23f, 72000).ToArray(), 0, 72000);
        }
        File.Copy(path, second);
        Task? pending = null;
        var buffer = new float[1024];
        async Task Audible(bool mono = false) {
            for (int i = 0; i < 128; i++) {
                await Task.Delay(12, token);
                Assert.Equal(buffer.Length, device.Output.Read(buffer, 0, buffer.Length));
                if (mono ? buffer[456] > .18 && buffer[457] > .18 : buffer.Any(x => Math.Abs(x) > .0001f)) return;
            }
            Assert.Fail("The selected playback device did not receive preview audio.");
        }
        try {
            doc.EnableUtvRecovery = false;
            player.AudioOutput = device;
            LiveInstrumentPlaybackTests.Load(project);
            var revision = doc.Revision;
            pending = player.PreviewSampleAsync(path);
            await device.Started.WaitAsync(token);
            Assert.Equal(path, player.PreviewPath);
            await Audible(mono: true);
            var replacing = player.PreviewSampleAsync(second);
            await device.Started.WaitAsync(token);
            await pending.WaitAsync(token);
            pending = replacing;
            Assert.Equal(second, player.PreviewPath);
            player.StopPreview();
            await pending.WaitAsync(token);
            Assert.Null(player.PreviewPath);
            player.Play(project, 0);
            await device.Started.WaitAsync(token);
            while (player.StartingToPlay) await Task.Delay(1, token);
            int stops = device.Stops;
            var master = device.Output;
            pending = player.PreviewSampleAsync(path);
            await Audible(mono: true);
            player.StopPreview();
            await pending.WaitAsync(token);
            var clip = new UInstrumentClip { Live = true, PluginUid = sound.PluginUid!, PluginName = sound.Name! };
            await using var session = await InstrumentAudition.OpenAsync(clip, project, 0, token, InstrumentOutput.Resident);
            int pid = session.ProcessId;
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var playing = player.PreviewInstrumentAsync(project, sound, session, cancel.Token);
            await Audible();
            cancel.Cancel();
            try { await playing.WaitAsync(token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            Assert.True(session.IsAlive);
            Assert.Equal(pid, session.ProcessId);
            Assert.Equal(stops, device.Stops);
            Assert.Same(master, device.Output);
            Assert.True(player.PlayingMaster);
            Assert.Equal(revision, doc.Revision);
            Assert.IsType<UVoicePart>(Assert.Single(project.parts));
            Assert.Single(project.tracks);
        } finally {
            player.StopPlayback();
            if (pending != null) await pending.WaitAsync(token);
            await player.ReleaseInstrumentsAsync();
            player.AudioOutput = previous.AudioOutput;
            LiveInstrumentPlaybackTests.Load(previous.Project, previous.playPosTick);
            doc.Recovered = previous.Recovered;
            doc.EnableUtvRecovery = previous.EnableUtvRecovery;
            temp.Delete(recursive: true);
        }
    }
}
