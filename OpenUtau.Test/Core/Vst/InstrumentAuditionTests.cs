using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Vst;

public class InstrumentAuditionTests {
    sealed class Processor : IVstInstrumentProcessor {
        public readonly List<(long Frame, int Id, int Key, bool On)> Events = new();
        public int Resets;
        public int Blocks;
        public void ResetVoices() => Resets++;
        public void Process(long samplePosition, int frames, ReadOnlySpan<InstrumentEvent> events,
                ReadOnlySpan<InstrumentAudioBus> inputs, ReadOnlySpan<InstrumentAudioBus> outputs) {
            Blocks++;
            foreach (var item in events) Events.Add((samplePosition + item.Offset, item.Id, item.Key, item.On));
            Array.Fill(outputs[0].Channels[0], 4f);
            Array.Fill(outputs[0].Channels[1], float.NaN);
        }
    }

    [Fact]
    public void PrefillOnlyBoostsTheControllerInsideTheRequestEvenOnFailure() {
        if (!OperatingSystem.IsWindows()) return;
        using var ui = new VstThread("Test instrument controller");
        var controller = ui.Invoke(() => Thread.CurrentThread);
        Assert.Equal(ThreadPriority.Normal, controller.Priority);
        Assert.Throws<InvalidOperationException>(() => {
            using var priority = new InstrumentAudition.PrefillPriority(controller);
            using (new InstrumentAudition.PrefillPriority(controller)) {
                Assert.Equal(ThreadPriority.AboveNormal, ui.Invoke(() => Thread.CurrentThread.Priority));
            }
            Assert.Equal(ThreadPriority.AboveNormal, controller.Priority);
            ui.Invoke(() => { throw new InvalidOperationException("Failed latency query"); });
        });
        Assert.Equal(ThreadPriority.Normal, ui.Invoke(() => Thread.CurrentThread.Priority));
    }

    [Fact]
    public void ATransportStopReleasesEveryHeldIdBeforeTheNextSchedule() {
        var processor = new Processor();
        var source = new InstrumentPreviewSource(processor);
        source.Play([new InstrumentNote(0, 0, 8000, 60, .8f), new InstrumentNote(1, 10, 9000, 60, .5f)]);
        source.Press(60, 98);
        source.Read(new float[1024], 0, 1024);
        source.Stop();
        var releases = processor.Events.Where(e => !e.On).ToArray();
        Assert.Equal(3, releases.Length);
        Assert.Equal(3, releases.Select(e => e.Id).Distinct().Count());
        Assert.All(releases, e => Assert.Equal(512, e.Frame));
        source.Stop();
        Assert.Equal(6, processor.Events.Count);
    }

    // Like an instrument with a release envelope that survives reactivation.
    sealed class NaturalRelease : IVstInstrumentProcessor {
        int tail;
        public int Releases;
        public void ResetVoices() { }
        public void Process(long position, int frames, ReadOnlySpan<InstrumentEvent> input,
                ReadOnlySpan<InstrumentAudioBus> ins, ReadOnlySpan<InstrumentAudioBus> outs) {
            foreach (var e in input) {
                if (!e.On) {
                    Releases++;
                    tail = 4;
                }
            }
            float value = tail > 0 ? .2f : 0;
            if (tail > 0) --tail;
            Array.Fill(outs[0].Channels[0], value);
            Array.Fill(outs[0].Channels[1], -value);
        }
    }

    [Fact]
    public void AReleasedNoteCannotLeakItsEnvelopeIntoTheNextScore() {
        var synth = new NaturalRelease();
        var source = new InstrumentPreviewSource(synth);
        var output = new float[1024];
        source.Play([new(1, 0, 511, 60, .7f)]);
        source.Read(output, 0, output.Length);
        Assert.NotEqual(0, output[0]);
        source.Stop();
        source.Play([new(2, 4096, 8192, 61, .7f)]);
        source.Read(output, 0, output.Length);
        Assert.Equal(0, output.Max(Math.Abs));
        Assert.Equal(1, synth.Releases);
    }

    [Fact]
    public void KeyTapsDuringStartupStayAudibleAndDoNotCollideWithTheScore() {
        var processor = new Processor();
        var source = new InstrumentPreviewSource(processor);
        var output = new float[1026];
        source.Play(new[] { new InstrumentNote(0, 0, 256, 60, .8f) });
        source.Press(60, 100);
        source.Release(60);
        source.Press(67, 80);
        Assert.Equal(1024, source.Read(output, 1, 1024));
        Assert.Equal(0, output[0]);
        Assert.Equal(1, output[1]);
        Assert.Equal(0, output[2]);
        Assert.Equal(0, output[^1]);
        Assert.Equal(3, processor.Events.Count(e => e.On));
        Assert.Equal(3, processor.Events.Where(e => e.On).Select(e => e.Id).Distinct().Count());
        Assert.Equal((256L, 0, 60, false), Assert.Single(processor.Events.Where(e => !e.On)));
        for (int i = 0; i < 16; ++i) source.Read(output, 1, 1024);
        var ending = Assert.Single(processor.Events.Where(e => e.Key == 60 && !e.On && e.Id != 0));
        Assert.InRange(ending.Frame, 44100 / 8, 44100 / 8 + 512);
        source.Press(67, 110);
        source.Read(output, 1, 1024);
        Assert.False(processor.Events[^2].On);
        Assert.True(processor.Events[^1].On);
        Assert.Equal(processor.Events[^1].Frame, processor.Events[^2].Frame);
        source.Stop();
        source.Read(output, 1, 1024);
        Assert.Equal(2, processor.Resets);
        Assert.All(output, sample => Assert.Equal(0, sample));
    }

    [Fact]
    public void SnapshotDrainsControllerChangesEvenIfNoKeyWasPressed() {
        var processor = new Processor();
        var source = new InstrumentPreviewSource(processor);
        bool closed = false;
        var state = source.Capture(() => new[] { (byte)processor.Blocks }, () => {
            Assert.Equal(0, processor.Blocks);
            closed = true;
        });
        Assert.True(closed);
        Assert.Equal(new byte[] { 1 }, state);
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Press(128, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Press(64, 0));
    }

    [Fact]
    public async Task RealWorkerCapturesAndRestoresSoundWithoutTouchingTheAudioDevice() {
        string path = Environment.GetEnvironmentVariable("UTVTU_TEST_SYNTH");
        if (string.IsNullOrWhiteSpace(path)) Assert.Skip("No test synth configured.");
        var project = new UProject();
        project.timeAxis.BuildSegments(project);
        var setup = new InstrumentAudition.Setup(Environment.ProcessId, path,
            Environment.GetEnvironmentVariable("UTVTU_TEST_SYNTH_UID"), null,
            InstrumentClock.Capture(project.timeAxis, 0, 44100, project.resolution));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        string state;
        var preview = await InstrumentAudition.LaunchAsync(setup, timeout.Token);
        using var process = Process.GetProcessById(preview.ProcessId);
        _ = process.SafeHandle; // Retain a handle to this process even after the client has disposed its own.
        try {
            Assert.True(preview.IsAlive);
            await preview.StopAsync(timeout.Token);
            state = await preview.CaptureAsync(timeout.Token);
            Assert.NotEmpty(state);
        } finally { await preview.DisposeAsync(); }
        Assert.True(process.HasExited);
        Assert.Equal(0, process.ExitCode);
        Assert.False(preview.IsAlive);
        await preview.DisposeAsync();
        await using var restored = await InstrumentAudition.LaunchAsync(setup with { State = state }, timeout.Token);
        Assert.NotEmpty(await restored.CaptureAsync(timeout.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            InstrumentAudition.LaunchAsync(setup, new CancellationToken(true)));
        await Assert.ThrowsAnyAsync<IOException>(() => InstrumentAudition.LaunchAsync(
            setup with { Uid = "vst3:" + new string('0', 32) }, timeout.Token));
    }
}
