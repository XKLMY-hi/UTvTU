#nullable enable
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Render;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

[Collection("UtvDesktop")]
public sealed class LiveInstrumentPerformanceTests(ITestOutputHelper log) {
    // Simulated device with an independent clock. We never open or change the user's
    // audio device. A host scheduling stall is logged separately from the callback;
    // the unbounded catch-up stress test is in InstrumentStreamTests.
    sealed class ClockedOutput(MasterAdapter mix, int frames, int count) {
        readonly float[] samples = new float[frames * 2];
        internal readonly double[] Microseconds = new double[count];
        internal long Allocated;
        internal int Resyncs, Short, Late;
        internal double SkewMs;
        internal float Peak;
        Exception? failure;

        internal void Run() {
            var thread = new Thread(Read) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
            thread.Start();
            if (!thread.Join(TimeSpan.FromSeconds(45))) throw new TimeoutException("Output did not drain.");
            if (failure != null) throw failure;
            Array.Sort(Microseconds);
        }

        void Read() {
            try {
                var elapsed = Stopwatch.StartNew();
                double period = frames * 1000d / 44100;
                double adjust = 0;
                for (int i = 0; i < count; ++i) {
                    double due = i * period + adjust;
                    if (due > elapsed.Elapsed.TotalMilliseconds)
                        Thread.Sleep(Math.Max(0, (int)(due - elapsed.Elapsed.TotalMilliseconds)));
                    double skew = elapsed.Elapsed.TotalMilliseconds - due;
                    SkewMs = Math.Max(SkewMs, skew);
                    // No real backend can play missed audio after a suspended thread
                    // wakes. Report the missed period instead of fabricating a burst.
                    if (skew > Math.Max(40, period * 3)) { adjust += skew; Resyncs++; }
                    long bytes = GC.GetAllocatedBytesForCurrentThread();
                    long begin = Stopwatch.GetTimestamp();
                    int read = mix.Read(samples, 0, samples.Length);
                    var us = Stopwatch.GetElapsedTime(begin).TotalMicroseconds;
                    // Keep cold callback costs in the distribution. Only the
                    // allocation counter excludes the first four JIT warmup calls.
                    if (i >= 4) Allocated += GC.GetAllocatedBytesForCurrentThread() - bytes;
                    if (read != samples.Length || mix.IsWaiting) Short++;
                    Microseconds[i] = us;
                    if (us > period * 1000) Late++;
                    foreach (float value in samples) Peak = Math.Max(Peak, Math.Abs(value));
                }
            } catch (Exception ex) { failure = ex; }
        }
    }

    [Fact]
    public async Task RepeatedLargeScoreSeeksHonorEditsInTheSameInstrumentProcess() {
        using var synth = new LocalSynth();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        var clock = new InstrumentClock(44100, 0, [new(0, 0, 120, 4, 4)]);
        var setup = new InstrumentAudition.Setup(Environment.ProcessId, synth.Entry.Path,
            synth.Entry.Uid, null, clock, InstrumentOutput.Resident);
        await using var session = await InstrumentAudition.LaunchAsync(setup, token);
        // The first 24,000 event pairs are before the seek, so this isolates the
        // cost of sending, preparing and finding the cursor in a dense score.
        const int count = 24000;
        var notes = Enumerable.Range(0, count).Select(i => new InstrumentNote(i, i * 1024,
            i * 1024 + 256, 63, .7f)).ToArray();
        int first = count * 1024;
        var job = new InstrumentStreamRequest(1, first, first + 44100, notes, clock);
        var timer = Stopwatch.StartNew();
        await session.StartStreamAsync(job, token);
        double init = timer.Elapsed.TotalMilliseconds;
        int pid = session.ProcessId;
        var costs = new double[7];
        var samples = new float[1024];
        var copy = notes.ToArray();
        var ring = session.Stream!;
        long before = GC.GetTotalAllocatedBytes(false);
        for (int i = 0; i < costs.Length; i++) {
            timer.Restart();
            var seek = job with { Generation = i + 2, First = first + i * 512, Notes = copy };
            await session.StartStreamAsync(seek, token);
            costs[i] = timer.Elapsed.TotalMilliseconds;
            Assert.Equal(512, ring.Read(seek.Generation, seek.First, samples));
            Assert.True(samples.All(x => Math.Abs(x) < .00001f));
        }
        long bytes = GC.GetTotalAllocatedBytes(false) - before;
        Array.Sort(costs);
        log.WriteLine($"Live perf score={notes.Length} initial={init:F1}ms seekMedian={costs[3]:F1}ms seekMax={costs[^1]:F1}ms hostAllocated={bytes / 1024}KiB");
        Assert.Equal(1, session.ScoreUploads);
        copy[^1] = copy[^1] with { Start = first, End = first + 1200 };
        await session.StartStreamAsync(job with { Generation = 10, Notes = copy }, token);
        Assert.Equal(2, session.ScoreUploads);
        Assert.Equal(512, ring.Read(10, first, samples));
        Assert.True(samples.Any(x => Math.Abs(x) > .00001f));
        Assert.Equal(pid, session.ProcessId);
    }

    [Fact]
    public async Task PacedMasterMixWithConcurrentNativeInstruments() {
        using var synth = new LocalSynth();
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false);
        int Setting(string name, int fallback, int min, int max) =>
            int.TryParse(Environment.GetEnvironmentVariable("UTVTU_PERF_" + name), out int v) ?
                Math.Clamp(v, min, max) : fallback;
        int voices = Setting("TRACKS", 2, 1, 8);
        int frames = Setting("FRAMES", 512, 64, 2048);
        int blocks = Setting("BLOCKS", 128, 64, 2000);
        var project = OpenUtau.Core.Format.Ustx.Create();
        for (int i = 0; i < voices; i++) {
            if (i > 0) project.tracks.Add(new UTrack(project) { TrackNo = i });
            project.tracks[i].Volume = -12;
            var part = LocalSynth.Clip(project, uid: synth.Entry.Uid);
            part.trackNo = i;
            part.instrument!.Notes[0].Length = 480 * 80;
            part.Load(project);
            project.parts.Add(part);
        }
        var keys = project.parts.OfType<UWavePart>().Select(p => LiveSound.For(project, p)).ToArray();
        var rack = new LiveInstrumentRack();
        CancellationTokenSource active = null!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try {
            (MasterAdapter Master, double Ms) Prepare(int tick) {
                long started = Stopwatch.GetTimestamp();
                using var lease = RenderCancellationLease.Replace(ref active, timeout.Token);
                var result = RenderEngine.RenderPlayback(project, lease, tick, -1, -1,
                    error => throw error, rack: rack);
                return (result!.Item1, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            var cold = Prepare(0);
            var workers = keys.Select(key => Process.GetProcessById(rack.Status(key).Pid)).ToArray();
            try {
                Assert.Equal(voices, workers.Select(worker => worker.Id).Distinct().Count());
                var preview = new float[1024];
                cold.Master.Read(preview, 0, preview.Length);
                var warm = Prepare(120);
                var device = new ClockedOutput(warm.Master, frames, blocks);
                double cpu = workers.Sum(p => p.TotalProcessorTime.TotalSeconds);
                var wall = Stopwatch.StartNew();
                device.Run();
                wall.Stop();
                foreach (var w in workers) w.Refresh();
                double cores = (workers.Sum(p => p.TotalProcessorTime.TotalSeconds) - cpu) / wall.Elapsed.TotalSeconds;
                long memory = workers.Sum(p => p.PrivateMemorySize64);
                var costs = device.Microseconds;
                var status = keys.Select(key => rack.Status(key)).ToArray();
                int drops = status.Sum(s => s.Drops);
                log.WriteLine($"Live perf tracks={voices} frames={frames} blocks={blocks} cold={cold.Ms:F1}ms warm={warm.Ms:F1}ms " +
                    $"p50={costs[blocks / 2]:F1}us p95={costs[(int)Math.Ceiling(blocks * .95) - 1]:F1}us max={costs[^1]:F1}us " +
                    $"alloc={device.Allocated}B late={device.Late} drops={drops} short={device.Short} peak={device.Peak:F5} " +
                    $"skew={device.SkewMs:F1}ms resyncs={device.Resyncs} pluginCores={cores:F2} private={memory / 1048576}MiB");
                Assert.Equal(0, device.Short);
                Assert.True(device.Peak > .0001f && float.IsFinite(device.Peak));
                Assert.Equal(workers.Select(p => p.Id), status.Select(s => s.Pid));
                Assert.All(status, s => Assert.False(s.Failed));
                if (Environment.GetEnvironmentVariable("UTVTU_PERF_STRICT") == "1") {
                    Assert.Equal(0, drops);
                    Assert.Equal(0, device.Late);
                    Assert.Equal(0, device.Allocated);
                }
            } finally { foreach (var worker in workers) worker.Dispose(); }
        } finally {
            RenderCancellationLease.Retire(ref active);
            await rack.ClearAsync();
        }
    }
}
