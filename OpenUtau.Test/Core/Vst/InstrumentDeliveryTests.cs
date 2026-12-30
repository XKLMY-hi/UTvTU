#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using OpenUtau.Core;
using OpenUtau.Core.Export;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

[Collection("UtvDesktop")]
public sealed class InstrumentDeliveryTests {
    [Fact]
    public void ReleaseIsAudibleAfterTheCutButNotesBeyondItAreExcluded() {
        using var ui = DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false);
        var project = SharedScorePlaybackTests.Project();
        var score = (UVoicePart)project.parts.Single();
        const int tick = 480;
        int cut = LiveInstrumentPlan.Frame(project.timeAxis, tick);
        int release = InstrumentRender.Rate / 10;
        var plan = Assert.Single(LiveInstrumentPlan.CaptureScores(project, endTick: tick));
        var bounded = plan.ForDelivery(cut, release);
        Assert.Equal(cut + release, bounded.End);
        Assert.Equal((long)cut, bounded.Notes.Max(n => n.End));
        Assert.True(plan.Notes.Max(n => n.End) > cut);
        Assert.False(InstrumentRender.DeliveryRequest(plan, true).Realtime);

        float[] Deliver(double tail) {
            CancellationTokenSource cancellation = null!;
            try {
                var options = new ExportAudioOptions { EndTick = tick, TailSeconds = tail };
                var source = RenderEngine.RenderExport(project, TaskScheduler.Default, ref cancellation, options, default);
                var output = new float[release * 2];
                for (int i = 0; i < output.Length; i += 512)
                    source.Mix(2 * cut + i, output, i, Math.Min(512, output.Length - i));
                return output;
            } finally { RenderCancellationLease.Retire(ref cancellation); }
        }
        var reference = Deliver(.1);
        Assert.Contains(reference, s => Math.Abs(s) > .0001f);
        Assert.True(Deliver(0).All(s => s == 0));
        score.notes.Add(InstrumentScore.CreateNote(project, new() { Key = 72, Tick = tick, Length = 100, Velocity = 127 }));
        project.ValidateFull();
        Assert.True(reference.SequenceEqual(Deliver(.1)));
    }

    [Fact]
    public void PluginEffectsRemainActiveThroughTheLastBarAndIntoALaterExportRange() {
        const int rate = InstrumentRender.Rate;
        var project = SharedScorePlaybackTests.Project("test:long-delay");
        var score = (UVoicePart)project.parts.Single();
        score.Duration = 9600;
        var plan = Assert.Single(LiveInstrumentPlan.CaptureScores(project));
        Assert.Equal(rate, plan.Notes.Max(n => n.End));
        Assert.Equal(10 * rate, plan.End);
        var delivered = plan.ForDelivery(12 * rate, rate / 2);
        Assert.Equal(12 * rate + rate / 2, delivered.End);
        Assert.Same(plan.Notes, delivered.Notes);
        // A seek at 8 seconds cannot reconstruct an echo of the note at
        // zero. Export can, by processing the same input as the whole song.
        Assert.Empty(LiveInstrumentPlan.CaptureScores(project, 7680, 8640));
        var late = Assert.Single(LiveInstrumentPlan.CaptureScores(project, 7680, 8640, delivery: true));
        Assert.Equal(0, late.First);
        Assert.Equal(9 * rate, late.End);
        Assert.Equal(plan.Notes, late.Notes);
        project.tracks[0].Sound = UTrackSound.Instrument(BuiltinInstruments.Piano, "Piano");
        Assert.Empty(LiveInstrumentPlan.CaptureScores(project, 7680, 8640, delivery: true));
    }

    [Fact]
    public async Task RealTimeChoiceReachesTheIsolatedInstrumentEvenWithoutAnInsertOrAudioDevice() {
        using var ui = DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false);
        using var synth = new LocalSynth();
        var project = SharedScorePlaybackTests.Project(synth.Entry.Uid);
        var score = project.parts.Single();
        var voice = Assert.Single(LiveInstrumentPlan.CaptureScores(project));
        Assert.True(InstrumentRender.DeliveryRequest(voice, true).Realtime);
        Assert.False(InstrumentRender.DeliveryRequest(voice, false).Realtime);
        var options = new ExportAudioOptions {
            EndTick = 480, TailSeconds = .1, VstEffects = false, Format = ExportWaveFormat.Float32,
            ProcessingMode = ExportProcessingMode.Realtime
        };
        var directory = Directory.CreateTempSubdirectory("live-delivery-");
        string path = Path.Combine(directory.FullName, "master.wav");
        try {
            var job = new ExportDeliveryPlan(project, path, false, options, project.tracks);
            Assert.False(job.NeedsDevice(job.Audio));
            var timer = Stopwatch.StartNew();
            await new ConfiguredExportSession(job).RunAsync(new Progress<ExportDeliveryProgress>());
            double duration = job.DurationSeconds + options.TailSeconds;
            Assert.True(timer.Elapsed.TotalSeconds > duration * .93);
            using var wav = new WaveFileReader(path);
            Assert.Equal((long)Math.Round(options.SampleRate * duration), wav.SampleCount);
            var samples = new float[wav.SampleCount * 2];
            Assert.Equal(samples.Length, wav.ToSampleProvider().Read(samples, 0, samples.Length));
            Assert.True(samples.All(float.IsFinite));
            Assert.Contains(samples, v => Math.Abs(v) > .0001f);
            Assert.Same(score, Assert.Single(project.parts));
            Assert.Empty(project.parts.OfType<UWavePart>());
            project.tracks[0].Sound = UTrackSound.Singer;
            Assert.Throws<OperationCanceledException>(() => job.ValidateTargets());
        } finally { directory.Delete(true); }
    }

    [Fact]
    public async Task PacedWorkerUsesTheSampleClockAndCancellationCleansItsPrivateOutput() {
        using var synth = new LocalSynth();
        var project = SharedScorePlaybackTests.Project(synth.Entry.Uid);
        var plan = Assert.Single(LiveInstrumentPlan.CaptureScores(project));
        var request = InstrumentRender.DeliveryRequest(plan.ForDelivery(InstrumentRender.Rate / 2, 0), true);
        var temp = Directory.CreateTempSubdirectory("paced-worker-");
        try {
            var result = await InstrumentRender.RunWorker(request, temp.FullName, default);
            Assert.True(result.Stats.RenderMs >= result.Stats.AudioSeconds * 960);
            Assert.True(result.Stats.Peak > 0);
            File.Delete(result.Wave);
            Directory.Delete(Path.GetDirectoryName(result.Wave)!);
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                InstrumentRender.RunWorker(request, temp.FullName, cancel.Token));
            Assert.Empty(temp.GetFileSystemInfos());
        } finally { temp.Delete(true); }
    }
}
