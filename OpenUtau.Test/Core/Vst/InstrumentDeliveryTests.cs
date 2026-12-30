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
    public void LongSelectionKeepsLateEchoesAndSkipsOnlyExactSilenceAndPreroll() {
        const int page = InstrumentSnapshot.PageSamples;
        const int count = page * 128 + 82;
        const int skip = page + 20;
        var samples = new float[count];
        // Non-silent pre-roll and a long gap, then an extremely quiet
        // left/right echo across a page boundary and a partial final page.
        Array.Fill(samples, .5f, 0, skip);
        samples[skip] = .125f;
        samples[page * 100 - 1] = 1e-20f;
        samples[page * 100] = -1e-22f;
        samples[^2] = .25f;
        samples[^1] = .75f;
        var bytes = new byte[count * sizeof(float)];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        using var input = new MemoryStream(bytes);
        long initial = GC.GetAllocatedBytesForCurrentThread();
        var snapshot = new InstrumentSnapshot(input, count, skip, default);
        long stored = GC.GetAllocatedBytesForCurrentThread() - initial;
        TestContext.Current.TestOutputHelper!.WriteLine($"Instrument snapshot raw={bytes.Length} allocated={stored}");
        Assert.InRange(stored, 4L * page * sizeof(float), bytes.Length / 8);
        Assert.Equal(input.Length, input.Position);
        var plan = Assert.Single(LiveInstrumentPlan.CaptureScores(SharedScorePlaybackTests.Project()))
            with { First = 17, End = 17 + count / 2 };
        var source = new LiveInstrumentSource(plan, snapshot);
        Array.Clear(samples, 0, skip);
        var actual = new float[count];
        // Include a non-zero origin, irregular callbacks, odd halves of a
        // stereo pair, and reads that cross more than one stored page.
        for (int i = 0; i < actual.Length; i += page * 2 - 3) {
            int take = Math.Min(page * 2 - 3, actual.Length - i);
            Assert.Equal(34 + i + take, source.Mix(34 + i, actual, i, take));
        }
        Assert.True(samples.AsSpan().SequenceEqual(actual));
        input.Position = 0;
        Assert.Throws<OperationCanceledException>(() =>
            new InstrumentSnapshot(input, count, 0, new CancellationToken(true)));
        Assert.Throws<EndOfStreamException>(() => new InstrumentSnapshot(input, count + 2, 0, default));
    }

    [Fact]
    public async Task BoundedSnapshotRunsTheSynthBeforeTheSelectedStartButKeepsOnlyTheRange() {
        var project = SharedScorePlaybackTests.Project();
        var plan = Assert.Single(LiveInstrumentPlan.CaptureScores(project));
        var reference = await InstrumentRender.RenderSnapshot(plan, default);
        const int start = 12345;
        var selected = await InstrumentRender.RenderSnapshot(plan, default, startFrame: start);
        var samples = new float[40000];
        var original = new float[samples.Length];
        reference.Mix(0, original, 0, original.Length);
        selected.Mix(0, samples, 0, samples.Length);
        Assert.Contains(original.Take(2 * start), x => x != 0);
        Assert.All(samples.Take(2 * start), x => Assert.Equal(0, x));
        Assert.Contains(samples.Skip(2 * start), x => x != 0);
        Assert.True(original.AsSpan(2 * start).SequenceEqual(samples.AsSpan(2 * start)));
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

    sealed class ExportProgress : IProgress<ExportDeliveryProgress> {
        internal readonly System.Collections.Generic.List<ExportDeliveryProgress> Stages = new();
        public void Report(ExportDeliveryProgress update) {
            lock (Stages) Stages.Add(update);
        }
    }

    [Fact]
    public async Task SimultaneousPluginWorkersReportActualFramesBeforeTheFinalMixIsWritten() {
        using var ui = DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false);
        using var synth = new LocalSynth();
        var project = SharedScorePlaybackTests.Project(synth.Entry.Uid);
        project.tracks.Add(project.tracks[0].CopyChannel(1, "Second"));
        project.parts.Add(InstrumentScore.CreatePart(project, 1, 0, "Second", [
            new() { Tick = 120, Key = 45, Length = 360 }
        ]));
        project.ValidateFull();
        var directory = Directory.CreateTempSubdirectory("progress-export-");
        var audio = new ExportAudioOptions { EndTick = 1440, ProcessingMode = ExportProcessingMode.Realtime };
        try {
            var path = Path.Combine(directory.FullName, "out.wav");
            var progress = new ExportProgress();
            var job = new ExportDeliveryPlan(project, path, false, audio, project.tracks);
            await new ConfiguredExportSession(job).RunAsync(progress);
            var stages = progress.Stages;
            Assert.True(stages.Zip(stages.Skip(1), (a, b) => a.Fraction <= b.Fraction).All(x => x));
            Assert.Equal("preparing", stages.First().Phase);
            Assert.Contains(stages, s => s.Phase == "instruments" && s.Fraction is > 0 and < .3);
            Assert.Contains(stages, s => s.Phase == "instruments" && s.Fraction is > .4 and < .7);
            Assert.Contains(stages, s => s.Phase == "writing");
            Assert.Equal("done", stages.Last().Phase);
            Assert.Equal(1, stages.Last().Fraction);
            Assert.True(File.Exists(path));
        } finally { directory.Delete(true); }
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkerCleanupWaitsForLockedOutputAndKeepsUnrelatedFiles(bool keepWave) {
        var directory = Directory.CreateTempSubdirectory("worker-cleanup-");
        try {
            string wave = Path.Combine(directory.FullName, "instrument.wav");
            string report = Path.Combine(directory.FullName, "result.json");
            string unrelated = Path.Combine(directory.FullName, "unrelated.txt");
            File.WriteAllText(unrelated, "untouched");
            File.WriteAllText(wave, "output");
            File.WriteAllText(report, "{}");
            Task cleanup;
            using (File.OpenRead(keepWave ? report : wave)) {
                cleanup = InstrumentRender.ReleaseWorkerFiles(directory.FullName, keepWave);
                Assert.False(cleanup.IsCompleted);
            }
            await cleanup;
            Assert.Equal(keepWave, File.Exists(wave));
            Assert.False(File.Exists(report));
            Assert.Equal("untouched", File.ReadAllText(unrelated));
            File.Delete(unrelated);
            await InstrumentRender.ReleaseWorkerFiles(directory.FullName);
            Assert.False(Directory.Exists(directory.FullName));
        } finally {
            if (Directory.Exists(directory.FullName)) directory.Delete(true);
        }
    }

    [Fact]
    public async Task CancellingAfterTheFirstOutputBlockWaitsForTheWorkerAndCleansItsFiles() {
        using var synth = new LocalSynth();
        var project = SharedScorePlaybackTests.Project(synth.Entry.Uid);
        var plan = Assert.Single(LiveInstrumentPlan.CaptureScores(project));
        var request = InstrumentRender.DeliveryRequest(plan.ForDelivery(InstrumentRender.Rate * 5, 0), true);
        var temp = Directory.CreateTempSubdirectory("playing-worker-");
        try {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            int written = 0;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                InstrumentRender.RunWorker(request, temp.FullName, cancel.Token, frames => {
                    written = frames;
                    cancel.Cancel();
                }));
            Assert.InRange(written, 1, request.End!.Value - 1);
            Assert.Empty(temp.GetFileSystemInfos());
        } finally { temp.Delete(true); }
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
            await InstrumentRender.ReleaseWorkerFiles(Path.GetDirectoryName(result.Wave)!);
            Assert.Empty(temp.GetFileSystemInfos());
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                InstrumentRender.RunWorker(request, temp.FullName, cancel.Token));
            Assert.Empty(temp.GetFileSystemInfos());
        } finally { temp.Delete(true); }
    }
}
