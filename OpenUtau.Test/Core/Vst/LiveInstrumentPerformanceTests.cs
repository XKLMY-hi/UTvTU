#nullable enable
using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Audio;
using OpenUtau.Core.Render;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

[Collection("UtvDesktop")]
public sealed class LiveInstrumentPerformanceTests(ITestOutputHelper log) {
    // Ordinary Sleep can wake up a full 15 ms late on Windows. A local
    // one-shot timer avoids issuing several device reads in one burst.
    sealed class DeviceClock : WaitHandle {
        const uint HighResolution = 2, SynchronizeAndModify = 0x00100002;

        [DllImport("kernel32.dll", ExactSpelling = true)]
        static extern SafeWaitHandle CreateWaitableTimerExW(IntPtr attributes, IntPtr name, uint flags, uint access);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period,
            IntPtr routine, IntPtr data, bool resume);

        public DeviceClock() {
            if (OperatingSystem.IsWindows()) {
                SafeWaitHandle = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, HighResolution, SynchronizeAndModify);
            }
        }

        public void Delay(double ms) {
            if (ms <= 0) return;
            long due = -Math.Max(1, (long)(ms * TimeSpan.TicksPerMillisecond));
            if (!SafeWaitHandle.IsInvalid && SetWaitableTimer(SafeWaitHandle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false)) {
                if (!WaitOne(1000)) throw new TimeoutException("Audio simulation clock stalled.");
            } else Thread.Sleep((int)ms);
        }
    }

    // Optional per-stream traces distinguish producer starvation from a
    // long device read. Capture once before the run, avoid locking the rack
    // or allocating on the clock thread, format only after the last block.
    sealed class StreamTrace(LiveInstrumentSource[] sources, int count) {
        readonly int[,] queued = new int[sources.Length, count];
        readonly int[,] missed = new int[sources.Length, count];
        readonly double[] skew = new double[count];

        internal void Sample(int block, double skewMs) {
            skew[block] = skewMs;
            for (int track = 0; track < sources.Length; ++track) {
                queued[track, block] = sources[track].BufferedFrames;
                missed[track, block] = sources[track].Underruns;
            }
        }

        internal void Report(ITestOutputHelper log) {
            for (int track = 0; track < sources.Length; ++track) {
                var order = Enumerable.Range(0, count).OrderBy(i => queued[track, i]).ToArray();
                int min = order[0];
                var failures = Enumerable.Range(0, count).Where(i =>
                    missed[track, i] != (i == 0 ? 0 : missed[track, i - 1])).ToArray();
                int center = failures.FirstOrDefault(min);
                int start = Math.Max(0, center - 6);
                int end = Math.Min(count, center + 5);
                string window = string.Join(" ", Enumerable.Range(start, end - start)
                    .Select(i => $"{queued[track, i]}/{skew[i]:F1}"));
                log.WriteLine($"Stream track={track + 1} remainingFrames min={queued[track, min]} at={min} " +
                    $"p01={queued[track, order[count / 100]]} p50={queued[track, order[count / 2]]} " +
                    $"max={queued[track, order[^1]]} drops={missed[track, count - 1]} " +
                    $"blocks={string.Join(",", failures.Take(15))} from={start} frames/skewMs {window}");
            }
        }
    }

    // Simulated device with an independent clock. We never open or change the user's
    // audio device. A host scheduling stall is logged separately from the callback;
    // the unbounded catch-up stress test is in InstrumentStreamTests.
    sealed class ClockedOutput(MasterAdapter mix, int frames, int count, int rate,
                               MetronomeEngine metronome, double startMs) {
        readonly NAudio.Wave.ISampleProvider provider = PrepareOutput(mix, metronome, startMs, rate);

        static NAudio.Wave.ISampleProvider PrepareOutput(MasterAdapter master, MetronomeEngine click, double start, int rate) {
            var tracked = new CallbackTrackedSampleProvider(new OpenUtau.Core.PlaybackOverlay(master, click, start));
            tracked.PreparePlayback();
            return MiniAudioOutput.ForOutputRate(tracked, rate);
        }

        readonly float[] samples = new float[frames * 2];
        internal readonly double[] Microseconds = new double[count];

        // Optional diagnostics on the simulated device thread. Keep the wall
        // clock deadline authoritative, even if a slow block used few CPU cycles.
        readonly ulong[]? cycles = Environment.GetEnvironmentVariable("UTVTU_PERF_CYCLES") == "1"
            ? new ulong[count] : null;
        internal string? CycleSummary { get; private set; }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        static extern IntPtr GetCurrentThread();

        [DllImport("kernel32.dll", ExactSpelling = true)]
        static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycleTime);

        static ulong ThreadCycles(IntPtr thread) => QueryThreadCycleTime(thread, out ulong value)
            ? value : throw new InvalidOperationException("Device thread cycle counter unavailable.");

        internal StreamTrace? Trace { get; init; }
        internal long Allocated, StartupBytes;
        internal double FirstUs;
        internal int Resyncs, Short, Late, SlowestIndex, Collections;
        internal double SkewMs;
        internal float Peak;
        Exception? failure;

        internal void Run() {
            var thread = new Thread(Read) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
            thread.Start();
            if (!thread.Join(TimeSpan.FromSeconds(45))) throw new TimeoutException("Output did not drain.");
            if (failure != null) throw failure;
            if (cycles != null) {
                var slow = Enumerable.Range(0, count).OrderByDescending(i => Microseconds[i]).Take(6)
                    .Select(i => $"{i}/{Microseconds[i]:F1}/{cycles[i]}");
                var ordered = cycles.Order().ToArray();
                CycleSummary = $"Device cycles median={ordered[count / 2]} p99={ordered[(int)Math.Ceiling(count * .99) - 1]} " +
                    $"max={ordered[^1]} slowest(index/us/cycles)={string.Join(" ", slow)}";
            }
            Array.Sort(Microseconds);
        }

        void Read() {
            try {
                using var timer = new DeviceClock();
                IntPtr thread = cycles == null ? IntPtr.Zero : GetCurrentThread();
                if (cycles != null) ThreadCycles(thread);
                timer.Delay(.5);
                var elapsed = Stopwatch.StartNew();
                int initial = GC.CollectionCount(0);
                double period = frames * 1000d / rate;
                double adjust = 0;
                for (int i = 0; i < count; ++i) {
                    double due = i * period + adjust;
                    timer.Delay(due - elapsed.Elapsed.TotalMilliseconds);
                    double skew = elapsed.Elapsed.TotalMilliseconds - due;
                    SkewMs = Math.Max(SkewMs, skew);
                    // No real backend can play missed audio after a suspended thread
                    // wakes. Report the missed period instead of fabricating a burst.
                    if (skew > Math.Max(40, period * 3)) { adjust += skew; Resyncs++; }
                    ulong cpuStart = cycles == null ? 0 : ThreadCycles(thread);
                    long bytes = GC.GetAllocatedBytesForCurrentThread();
                    long begin = Stopwatch.GetTimestamp();
                    int read = provider.Read(samples, 0, samples.Length);
                    var us = Stopwatch.GetElapsedTime(begin).TotalMicroseconds;
                    // Keep cold callback costs in the distribution. Only the
                    // allocation counter excludes the first four JIT warmup calls.
                    if (i == 0) FirstUs = us;
                    if (i >= 4) Allocated += GC.GetAllocatedBytesForCurrentThread() - bytes;
                    else StartupBytes += GC.GetAllocatedBytesForCurrentThread() - bytes;
                    if (cycles != null) cycles[i] = ThreadCycles(thread) - cpuStart;
                    Trace?.Sample(i, skew);
                    if (read != samples.Length || mix.IsWaiting) Short++;
                    Microseconds[i] = us;
                    if (us > Microseconds[SlowestIndex]) SlowestIndex = i;
                    if (us > period * 1000) Late++;
                    foreach (float value in samples) Peak = Math.Max(Peak, Math.Abs(value));
                }
                Collections = GC.CollectionCount(0) - initial;
            } catch (Exception ex) { failure = ex; }
        }
    }

    [Fact]
    public void DenseSharedScoreReusesOnlyUnchangedPerformanceAndRebuildsEveryExport() {
        var project = OpenUtau.Core.Format.Ustx.Create();
        var track = project.tracks[0];
        track.Sound = UTrackSound.Instrument(BuiltinInstruments.Piano, "Piano");
        UVoicePart PartAt(int origin) => InstrumentScore.CreatePart(project, 0, origin, "Keys",
            Enumerable.Range(0, 12000).Select(i => new UInstrumentNote {
                Tick = i * 24, Length = 12, Key = 60 + i % 12
            }));
        var first = PartAt(0);
        var last = PartAt(12000 * 24);
        project.parts.Add(first);
        project.parts.Add(last);
        var cache = new InstrumentScoreCache();
        LiveInstrumentPlan Capture(bool playback, int start = 0) =>
            LiveInstrumentPlan.CaptureScores(project, start, cache: playback ? cache : null).Single();
        var baseline = Capture(false);
        Assert.Equal(24000, baseline.Notes.Length);
        var original = Capture(true);
        Assert.Equal(baseline.Notes, original.Notes);
        (double Ms, long Bytes) Measure(bool playback) {
            long before = GC.GetAllocatedBytesForCurrentThread();
            long started = Stopwatch.GetTimestamp();
            for (int i = 0; i < 16; i++) {
                var next = Capture(playback, start: i * 120);
                if (playback) Assert.Same(original.Notes, next.Notes);
                else Assert.NotSame(baseline.Notes, next.Notes);
            }
            return (Stopwatch.GetElapsedTime(started).TotalMilliseconds, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        var fresh = Measure(false);
        var cached = Measure(true);
        log.WriteLine($"Live perf shared projection notes=24000 passes=16 fresh={fresh.Ms:F2}ms/{fresh.Bytes / 1024}KiB " +
            $"reuse={cached.Ms:F2}ms/{cached.Bytes / 1024}KiB");
        Assert.True(cached.Bytes < 256 * 1024, $"allocated {cached.Bytes} B");
        var held = last.notes.Max!;
        held.lyric = "la";
        Assert.Same(original.Notes, Capture(true).Notes);
        held.Performance = held.Playing with { Velocity = 72, Channel = 8 };
        var edited = Capture(true);
        Assert.NotSame(original.Notes, edited.Notes);
        Assert.Equal((72 / 127f, 7), (edited.Notes[^1].Velocity, edited.Notes[^1].Channel));
        held.Performance = held.Playing with { FadeOutTicks = 5 };
        var fading = Capture(true);
        Assert.True(fading.VoiceFades![^1].Release > 0);
        Assert.Same(fading.VoiceFades, Capture(true).VoiceFades);
        var range = LiveInstrumentPlan.CaptureScores(project, endTick: 240, cache: cache).Single();
        Assert.Equal(10, range.Notes.Length);
        Assert.Equal(24000, Capture(true).Notes.Length);
        var previous = Capture(true);
        last.position += 960;
        var moved = Capture(true);
        Assert.True(previous.Notes[^1].Start < moved.Notes[^1].Start);
        project.tempos.Add(new UTempo(480, 60));
        project.timeAxis.BuildSegments(project);
        var slow = Capture(true);
        Assert.True(moved.Notes[^1].Start < slow.Notes[^1].Start);
        Assert.Equal(Capture(false).Notes, slow.Notes);
        track.Sound = UTrackSound.Instrument("test:synth", "Synth");
        var hosted = Capture(true);
        Assert.Equal("test:synth", hosted.Sound.Uid);
        Assert.NotNull(hosted.OutputFades);
        Assert.Null(hosted.VoiceFades);
        var silent = LiveInstrumentPlan.CaptureScores(project, startTick: last.End + 20000, cache: cache);
        Assert.Empty(silent);
        cache.Clear();
        Assert.NotSame(hosted.Notes, Capture(true).Notes);
    }

    [Fact]
    public void RebuildingDenseArrangementChecksEveryNoteAndFollowsTempoChanges() {
        var project = OpenUtau.Core.Format.Ustx.Create();
        var parts = new[] { LocalSynth.Clip(project), LocalSynth.Clip(project, 12000 * 24) };
        foreach (var part in parts) {
            part.instrument!.Notes = Enumerable.Range(0, 12000)
                .Select(i => new UInstrumentNote { Tick = i * 24, Length = 12, Key = 60 + i % 12 }).ToList();
            part.Load(project);
            project.parts.Add(part);
        }
        var cache = new InstrumentScoreCache();
        LiveInstrumentPlan ProjectScore() => LiveInstrumentPlan.Capture(project, parts, cache: cache)[0];
        var original = ProjectScore();
        Assert.Equal(24000, original.Notes.Length);
        var projected = original;
        long before = GC.GetAllocatedBytesForCurrentThread();
        long started = Stopwatch.GetTimestamp();
        for (int i = 0; i < 16; ++i) projected = ProjectScore();
        var elapsed = Stopwatch.GetElapsedTime(started);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        log.WriteLine($"Live perf score projection notes=24000 passes=16 elapsed={elapsed.TotalMilliseconds:F2}ms allocated={bytes / 1024}KiB");
        Assert.Same(original.Notes, projected.Notes);
        Assert.True(bytes < 256 * 1024);
        var last = parts[1].instrument!.Notes[^1];
        last.Velocity = 110;
        var edited = ProjectScore();
        Assert.Equal(110 / 127f, edited.Notes[^1].Velocity);
        Assert.Equal(100 / 127f, original.Notes[^1].Velocity);
        last.Tick--;
        last.Key = 83;
        last.Length = 30;
        last.Channel = 12;
        var displaced = ProjectScore();
        Assert.Equal(11, displaced.Notes[^1].Channel);
        Assert.Equal(83, displaced.Notes[^1].Key);
        Assert.True(edited.Notes[^1].Start > displaced.Notes[^1].Start);
        Assert.True(edited.Notes[^1].End < displaced.Notes[^1].End);
        project.tempos[0].bpm = 60;
        project.ValidateFull();
        var slow = ProjectScore();
        Assert.True(slow.Notes[^1].Start > displaced.Notes[^1].Start);
        parts[1].position += 960;
        var shifted = ProjectScore();
        Assert.Equal(slow.Notes[^1].Start + 88200, shifted.Notes[^1].Start);
        parts[1].skip += 240;
        // The cropped clip now needs its own envelope and leaves the shared voice.
        var layers = LiveInstrumentPlan.Capture(project, parts, cache: cache);
        Assert.Equal(2, layers.Length);
        var cropped = layers.Single(p => p.Sound.Layer == parts[1].instrument!.InstanceId);
        Assert.Equal(shifted.Notes[^1].Start - 22050, cropped.Notes[^1].Start);
        parts[1].skip = 0;
        var subset = LiveInstrumentPlan.Capture(project, [parts[0]], cache: cache)[0];
        Assert.Equal(12000, subset.Notes.Length);
        Assert.Equal(24000, ProjectScore().Notes.Length);
        var prior = ProjectScore().Notes;
        cache.Clear();
        Assert.NotSame(prior, ProjectScore().Notes);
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
        before = GC.GetTotalAllocatedBytes(false);
        timer.Restart();
        await session.StartStreamAsync(job with { Generation = 10, Notes = copy }, token);
        log.WriteLine($"Live perf score update={timer.Elapsed.TotalMilliseconds:F1}ms hostAllocated={(GC.GetTotalAllocatedBytes(false) - before) / 1024}KiB");
        Assert.Equal(2, session.ScoreUploads);
        Assert.Equal(512, ring.Read(10, first, samples));
        Assert.True(samples.Any(x => Math.Abs(x) > .00001f));
        Assert.Equal(pid, session.ProcessId);
    }

    [Fact]
    public Task PacedMasterMixWithConcurrentNativeInstruments() => PacedMaster(false);

    [Fact]
    public Task PacedMasterMixWithConcurrentBuiltinInstruments() => PacedMaster(true);

    [Fact]
    public Task PacedBuiltinMixWithAutomationGroupAndTwoSends() => PacedMaster(true, routed: true);

    [Fact]
    public Task PacedSharedNativeScore() => PacedMaster(false, shared: true);

    [Fact]
    public Task PacedSharedRoutedNativeScore() => PacedMaster(false, routed: true, shared: true);

    [Fact]
    public Task PacedSharedRoutedBuiltinScore() => PacedMaster(true, routed: true, shared: true);

    async Task PacedMaster(bool builtin, bool routed = false, bool shared = false) {
        using var synth = builtin ? null : new LocalSynth();
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false);
        int Setting(string name, int fallback, int min, int max) =>
            int.TryParse(Environment.GetEnvironmentVariable("UTVTU_PERF_" + name), out int v) ?
                Math.Clamp(v, min, max) : fallback;
        int voices = Setting("TRACKS", 2, 1, 8);
        int notesPerTrack = Setting("NOTES", 1, 1, 8);
        // The track fader is nonlinear below -16 and -24 is its mute stop.
        int fader = Setting("FADER", -12, -23, 0);
        float gain = OpenUtau.Core.PlaybackManager.DecibelToVolume(fader);
        int frames = Setting("FRAMES", 512, 64, 2048);
        int outputRate = Setting("RATE", 44100, 44100, 96000);
        bool click = Setting("METRONOME", 0, 0, 1) != 0;
        bool firstPlay = Setting("COLD", 0, 0, 1) != 0;
        int blocks = Setting("BLOCKS", 128, 64, 2000);
        var project = OpenUtau.Core.Format.Ustx.Create();
        for (int i = 0; i < voices; i++) {
            if (i > 0) project.tracks.Add(new UTrack(project) { TrackNo = i });
            project.tracks[i].Volume = fader;
            var part = LocalSynth.Clip(project, uid: synth?.Entry.Uid ?? BuiltinInstruments.Pad);
            part.trackNo = i;
            // A sustained cluster stresses the synth independently of the
            // number of isolated instances. This is MIDI load, not proof of
            // the number of internal voices a particular preset actually uses.
            var notes = part.instrument!.Notes;
            notes[0].Length = 480 * 80;
            for (int key = 1; key < notesPerTrack; key++) {
                var note = notes[0].Copy();
                note.Key += key;
                notes.Add(note);
            }
            if (shared) {
                project.tracks[i].Sound = UTrackSound.Instrument(part.instrument.PluginUid, part.instrument.PluginName);
                project.parts.Add(InstrumentScore.CreatePart(project, i, 0, "Live", notes));
            } else {
                part.Load(project);
                project.parts.Add(part);
            }
        }
        if (routed) {
            var group = UMixBus.Create("Band", MixBusKind.Group) with { GainDb = -1.5, Pan = -12 };
            var room = UMixBus.Create("Room", MixBusKind.Reverb);
            var echo = UMixBus.Create("Delay", MixBusKind.Delay) with { DelayMs = 180, Feedback = .25 };
            project.MixBuses = new([group, room, echo]);
            for (int i = 0; i < voices; ++i) {
                int pan = (i & 1) == 0 ? -40 : 40;
                project.tracks[i].Routing = TrackRouting.Direct.Output(group.Id).Send(room.Id, -12).Send(echo.Id, -16);
                project.tracks[i].Automation = new(
                    [new(0, -6), new(3600, 0), new(38400, -6)],
                    [new(0, pan), new(3600, -pan), new(38400, pan)]);
            }
        }
        var keys = shared ? project.tracks.Select(t => LiveSound.ForTrack(t)).ToArray() :
            project.parts.OfType<UWavePart>().Select(p => LiveSound.For(project, p)).ToArray();
        var rack = new LiveInstrumentRack();
        CancellationTokenSource active = null!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try {
            (MasterAdapter Master, double Ms) Prepare(int tick) {
                long started = Stopwatch.GetTimestamp();
                using var lease = RenderCancellationLease.Replace(ref active, timeout.Token);
                var result = RenderEngine.RenderPlayback(project, lease, tick, -1, -1,
                    error => throw error, rack: rack);
                result!.Item1.BeginMetering();
                return (result.Item1, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            var cold = Prepare(0);
            var workers = keys.Select(key => Process.GetProcessById(rack.Status(key).Pid)).ToArray();
            try {
                Assert.Equal(builtin ? 1 : voices, workers.Select(worker => worker.Id).Distinct().Count());
                if (builtin) Assert.All(workers, worker => Assert.Equal(Environment.ProcessId, worker.Id));
                var processes = workers.DistinctBy(worker => worker.Id).ToArray();
                var preview = new float[1024];
                // A seek exercises the retained rack. Measure first play in a
                // fresh process without first warming the mix on this thread.
                int startTick = firstPlay ? 0 : 120;
                var mix = cold.Master;
                double seekMs = 0;
                if (!firstPlay) {
                    Assert.Equal(preview.Length, mix.Read(preview, 0, preview.Length));
                    (mix, seekMs) = Prepare(startTick);
                }
                var metronome = new MetronomeEngine();
                metronome.SetEnabled(click);
                metronome.StartPlayback(project.timeAxis, startTick);
                var trace = Environment.GetEnvironmentVariable("UTVTU_PERF_STREAMS") == "1"
                    ? new StreamTrace(keys.Select(k => Assert.IsType<LiveInstrumentSource>(rack.CurrentSource(k))).ToArray(), blocks)
                    : null;
                long prepare = Stopwatch.GetTimestamp();
                var device = new ClockedOutput(mix, frames, blocks, outputRate, metronome,
                    project.timeAxis.TickPosToMsPos(startTick)) { Trace = trace };
                double setupMs = Stopwatch.GetElapsedTime(prepare).TotalMilliseconds;
                double cpu = processes.Sum(p => p.TotalProcessorTime.TotalSeconds);
                var wall = Stopwatch.StartNew();
                device.Run();
                wall.Stop();
                foreach (var w in workers) w.Refresh();
                double cores = (processes.Sum(p => p.TotalProcessorTime.TotalSeconds) - cpu) / wall.Elapsed.TotalSeconds;
                long memory = processes.Sum(p => p.PrivateMemorySize64);
                mix.EndMetering();
                var levels = mix.Levels;
                var costs = device.Microseconds;
                var status = keys.Select(key => rack.Status(key)).ToArray();
                int drops = status.Sum(s => s.Drops);
                log.WriteLine($"Live perf builtin={builtin} tracks={voices} frames={frames} blocks={blocks} cold={cold.Ms:F1}ms warm={seekMs:F1}ms firstPlay={firstPlay} shared={shared} " +
                    $"p50={costs[blocks / 2]:F1}us p95={costs[(int)Math.Ceiling(blocks * .95) - 1]:F1}us max={costs[^1]:F1}us " +
                    $"alloc={device.Allocated}B late={device.Late} drops={drops} short={device.Short} peak={device.Peak:F5} " +
                    $"skew={device.SkewMs:F1}ms resyncs={device.Resyncs} processCores={cores:F2} private={memory / 1048576}MiB " +
                    $"slowestIndex={device.SlowestIndex} gen0={device.Collections} notesPerTrack={notesPerTrack} fader={fader} gain={gain:F6} routed={routed} " +
                    $"outputSetup={setupMs:F2}ms first={device.FirstUs:F1}us startupBytes={device.StartupBytes}B " +
                    $"p99={costs[(int)Math.Ceiling(blocks * .99) - 1]:F1}us rate={outputRate} click={click} integrated={levels.Integrated:F2}LUFS tp={levels.TruePeak:F2}dBTP");
                if (device.CycleSummary != null) log.WriteLine(device.CycleSummary);
                trace?.Report(log);
                Assert.NotNull(levels.TruePeak);
                Assert.Equal(0, device.Short);
                Assert.True(device.Peak > .0001f && float.IsFinite(device.Peak));
                Assert.Equal(workers.Select(p => p.Id), status.Select(s => s.Pid));
                Assert.All(status, s => Assert.False(s.Failed));
                if (Environment.GetEnvironmentVariable("UTVTU_PERF_STRICT") == "1") {
                    Assert.Equal(0, drops);
                    Assert.Equal(0, device.Late);
                    Assert.Equal(0, device.Allocated);
                }
                // Measure the next Play after a real Stop separately from the
                // immediate jump above. Keep the same plug-ins and audible notes.
                int restarts = Setting("RESTARTS", 0, 0, 9);
                for (int i = 0; i < restarts; ++i) {
                    long stop = Stopwatch.GetTimestamp();
                    RenderCancellationLease.Retire(ref active);
                    double ms = Stopwatch.GetElapsedTime(stop).TotalMilliseconds;
                    await Task.Delay(600, timeout.Token);
                    var replay = Prepare(240 + 120 * i);
                    Assert.Equal(preview.Length, replay.Master.Read(preview, 0, preview.Length));
                    Assert.True(preview.All(float.IsFinite) && preview.Any(x => Math.Abs(x) > .00001f));
                    Assert.Equal(workers.Select(p => p.Id), keys.Select(key => rack.Status(key).Pid));
                    Assert.All(keys, key => {
                        var state = rack.Status(key);
                        Assert.False(state.Failed);
                        Assert.Equal(0, state.Drops);
                    });
                    log.WriteLine($"Live perf restart tracks={voices} run={i + 1} stop={ms:F2}ms replay={replay.Ms:F2}ms");
                }
            } finally { foreach (var worker in workers) worker.Dispose(); }
        } finally {
            RenderCancellationLease.Retire(ref active);
            await rack.ClearAsync();
        }
    }
}
