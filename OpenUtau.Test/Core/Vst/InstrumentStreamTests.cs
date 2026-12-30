#nullable enable
using System;
using OpenUtau.Core.SignalChain;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Vst;

public class InstrumentStreamTests(ITestOutputHelper log) {
    static string Key() => "utvtu-test-" + Guid.NewGuid().ToString("N");
    static InstrumentClock Clock() => new(44100, 0, [new(0, 0, 120, 4, 4)]);

    [Fact]
    public void OpeningAWriterPreservesAudioAlreadyPublishedInTheHostMapping() {
        if (!OperatingSystem.IsWindows()) return;
        var name = Key();
        using var host = new InstrumentStream(name, false);
        int first = InstrumentStream.Capacity - 64;
        var data = Enumerable.Range(0, 512).Select(i => i / 512f).ToArray();
        using (var writer = new InstrumentStream(name, true)) {
            writer.Begin(1, first);
            writer.Write(1, first, data);
        }
        using var next = new InstrumentStream(name, true);
        var result = new float[data.Length];
        Assert.Equal(256, host.Read(1, first, result));
        Assert.Equal(data, result);
        Assert.Equal(first + 256, next.Requested(1));
    }

    [Fact]
    public void QueuedAudioWrapsAndCannotCrossTransportGenerations() {
        if (!OperatingSystem.IsWindows()) return;
        string name = Key();
        using var consumer = new InstrumentStream(name, false);
        using var producer = new InstrumentStream(name, true);
        int start = InstrumentStream.Capacity - 17;
        producer.Begin(1, start);
        var signal = Enumerable.Range(0, 2 * 513).Select(i => (float)i).ToArray();
        var output = new float[1024 * 2];
        producer.Write(1, start, signal);
        Assert.Equal(513, consumer.Read(1, start, output));
        Assert.Equal(signal, output[..signal.Length]);
        Assert.Equal(start + 1024, producer.Requested(1));
        Assert.Equal(0, consumer.Read(1, start, output));
        producer.Begin(2, 130);
        producer.Write(2, 130, signal);
        consumer.Retire(1);
        Assert.Equal(0, consumer.Read(1, start + 1024, output));
        Assert.Equal(130, producer.Requested(2));
        Assert.Equal(513, consumer.Read(2, 130, output));
        Assert.Equal(signal, output[..signal.Length]);
        consumer.Retire(2);
        Assert.Equal(int.MaxValue, producer.Requested(2));
        consumer.Dispose();
        Assert.Equal(0, consumer.Read(2, 130, output));
    }

    [Fact]
    public void RepeatedConsumerReadsHaveNoManagedAllocation() {
        if (!OperatingSystem.IsWindows()) return;
        string name = Key();
        using var consumer = new InstrumentStream(name, false);
        using var producer = new InstrumentStream(name, true);
        producer.Begin(1, 0);
        var input = Enumerable.Range(0, 1024).Select(i => (float)i).ToArray();
        var output = new float[1024];
        for (int i = 0; i < 64; i++) {
            producer.Write(1, i * 512, input);
            consumer.Read(1, i * 512, output);
        }
        long start = Stopwatch.GetTimestamp();
        long before = GC.GetAllocatedBytesForCurrentThread();
        int frames = 0;
        for (int i = 64; i < 64 + 4096; i++) {
            producer.Write(1, i * 512, input);
            frames += consumer.Read(1, i * 512, output);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        log.WriteLine($"Resident shared transfer={Stopwatch.GetElapsedTime(start).TotalMicroseconds / 4096:F3} us/block, {allocated} B");
        Assert.Equal(0, allocated);
        Assert.Equal(4096 * 512, frames);
        Assert.Equal(input, output);
    }

    sealed class DelayedPulse(int latency) : IVstInstrumentProcessor {
        public void ResetVoices() { }
        long pulse = -1;
        public void Process(long start, int frames, ReadOnlySpan<InstrumentEvent> events,
                ReadOnlySpan<InstrumentAudioBus> inputs, ReadOnlySpan<InstrumentAudioBus> outputs) {
            foreach (var e in events) if (e.On) pulse = start + e.Offset + latency;
            for (int i = 0; i < frames; i++) {
                outputs[0].Channels[0][i] = start + i == pulse ? .7f : 0;
                outputs[0].Channels[1][i] = start + i == pulse ? -.35f : 0;
            }
        }
    }

    sealed class SustainedNote : IVstInstrumentProcessor, IDisposable {
        internal readonly ManualResetEventSlim Released = new();
        internal int Resets, NoteOffs;
        public void Dispose() => Released.Dispose();
        public void ResetVoices() {
            Interlocked.Increment(ref Resets);
            Released.Set();
        }
        public void Process(long start, int frames, ReadOnlySpan<InstrumentEvent> events,
                ReadOnlySpan<InstrumentAudioBus> inputs, ReadOnlySpan<InstrumentAudioBus> outputs) {
            foreach (var e in events) if (!e.On) ++NoteOffs;
            Array.Fill(outputs[0].Channels[0], NoteOffs == 0 ? .25f : 0);
            Array.Fill(outputs[0].Channels[1], NoteOffs == 0 ? -.25f : 0);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FixedScoreReleasesOnRetirementOrCompletionBeforeTheNextPlay(bool stopEarly) {
        if (!OperatingSystem.IsWindows()) return;
        string name = Key();
        using var host = new InstrumentStream(name, false);
        using var peer = new InstrumentStream(name, true);
        using var synth = new SustainedNote();
        var source = new InstrumentPreviewSource(synth) { Streaming = true };
        source.Stop(); // Starting a fresh worker must not deactivate the plug-in.
        Assert.Equal(0, synth.Resets);
        int end = stopEarly ? 180000 : 4096;
        var job = new InstrumentStreamRequest(1, 0, end, [new(3, 0, end + 1, 60, .5f)], Clock());
        using (var writer = new InstrumentStreamWriter(peer, source, job)) {
            writer.Start();
            if (stopEarly) {
                Assert.False(synth.Released.IsSet);
                host.Retire(1);
            }
            Assert.True(synth.Released.Wait(5000));
            Assert.Equal(1, synth.NoteOffs);
            Assert.False(host.Failed(1));
            if (!stopEarly) {
                // The final sound remains in the ring while the worker idles.
                var samples = new float[end * 2];
                Assert.Equal(end, host.Read(1, 0, samples));
                Assert.Equal(.25f, samples[0]);
                Assert.Equal(-.25f, samples[^1]);
            }
        }
        source.Stop();
        Assert.Equal(1, synth.Resets);
        Assert.Equal(1, synth.NoteOffs);
    }

    [Fact]
    public void RetiringAParkedArrangementAlsoReleasesTheSustainedNote() {
        if (!OperatingSystem.IsWindows()) return;
        string name = Key();
        using var host = new InstrumentStream(name, false);
        using var peer = new InstrumentStream(name, true);
        using var synth = new SustainedNote();
        var source = new InstrumentPreviewSource(synth) { Streaming = true };
        var job = new InstrumentStreamRequest(3, 0, 180000, [new(0, 0, 170000, 60, .5f)], Clock());
        using var writer = new InstrumentStreamWriter(peer, source, job);
        writer.Start();
        Assert.True(SpinWait.SpinUntil(() => host.BufferedFrames(3) >= InstrumentStreamWriter.Reserve, 5000));
        Assert.True(SpinWait.SpinUntil(() => peer.WriterParked, 5000));
        host.Retire(2);
        Assert.False(synth.Released.IsSet);
        host.Retire(3);
        Assert.True(synth.Released.Wait(5000));
        Assert.Equal(1, synth.NoteOffs);
        Assert.Equal(1, synth.Resets);
    }

    sealed class Stall(int stallAt = InstrumentStreamWriter.Reserve) : IVstInstrumentProcessor, IDisposable {
        internal readonly ManualResetEventSlim Entered = new();
        internal readonly ManualResetEventSlim Resume = new();
        internal int NoteOns;
        public void Dispose() { Entered.Dispose(); Resume.Dispose(); }
        public void ResetVoices() { }
        public void Process(long start, int frames, ReadOnlySpan<InstrumentEvent> events,
                ReadOnlySpan<InstrumentAudioBus> inputs, ReadOnlySpan<InstrumentAudioBus> output) {
            foreach (var e in events) if (e.On) NoteOns++;
            if (start >= stallAt) {
                Entered.Set();
                if (!Resume.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            }
            Array.Fill(output[0].Channels[0], .125f);
            Array.Fill(output[0].Channels[1], -.125f);
        }
    }

    [Fact]
    public void AStalledArrangementProducerCannotHoldUpTheDeviceOrExhaustAOneSecondReserve() {
        if (!OperatingSystem.IsWindows()) return;
        string name = Key();
        using var consumer = new InstrumentStream(name, false);
        using var producer = new InstrumentStream(name, true);
        var job = new InstrumentStreamRequest(1, 0, 150000, [], Clock());
        using var instrument = new Stall();
        using var writer = new InstrumentStreamWriter(producer, instrument, job);
        writer.Start();
        try {
            Assert.True(SpinWait.SpinUntil(() => consumer.BufferedFrames(1) >= InstrumentStreamWriter.Reserve, 5000));
            var output = new float[1024];
            Assert.Equal(512, consumer.Read(1, 0, output));
            Assert.True(instrument.Entered.Wait(5000));
            for (int i = 1; i <= 87; i++) {
                Assert.Equal(512, consumer.Read(1, i * 512, output));
                Assert.Equal(.125f, output[0]);
                Assert.Equal(-.125f, output[^1]);
            }
            Assert.False(consumer.Failed(1));
        } finally { instrument.Resume.Set(); }
    }

    [Fact]
    public void UnchangedScoreToleratesAStalledWorkerAndReturnsToShortLookaheadOnEdit() {
        if (!OperatingSystem.IsWindows()) return;
        string name = Key();
        using var consumer = new InstrumentStream(name, false);
        using var producer = new InstrumentStream(name, true);
        const int stable = 48 * 1024;
        const int cushion = 8192;
        var job = new InstrumentStreamRequest(1, 0, 180000, [], Clock(), Revisable: true);
        using var instrument = new Stall(stable + cushion);
        using var writer = new InstrumentStreamWriter(producer, instrument, job);
        writer.Start();
        int cursor = 0;
        var samples = new float[2 * 1024];
        void Consume() {
            Assert.Equal(1024, consumer.Read(1, cursor, samples));
            cursor += 1024;
            Assert.Equal(.125f, samples[0]);
            Assert.Equal(-.125f, samples[^1]);
        }
        void AdvanceToSteadyPlayback() {
            for (int i = 0; i < stable; i += 1024) {
                Assert.True(SpinWait.SpinUntil(() => consumer.BufferedFrames(1) >= job.Ahead, 5000));
                Consume();
            }
            Assert.True(SpinWait.SpinUntil(() => consumer.BufferedFrames(1) >= cushion, 5000));
            Assert.Equal(cushion, consumer.BufferedFrames(1));
        }
        try {
            Assert.Equal(job.Ahead, consumer.BufferedFrames(1));
            AdvanceToSteadyPlayback();
            Consume();
            Assert.True(instrument.Entered.Wait(5000));
            // The next seven blocks must play even with the producer fully
            // blocked. An edit arrives before it can resume the old schedule.
            for (int i = 1; i < cushion / 1024; i++) Consume();
            Assert.True(writer.UpdateScore(1, [new(0, cursor + 1024, cursor + 3072, 62, .7f)]));
            instrument.Resume.Set();
            Assert.True(SpinWait.SpinUntil(() => consumer.BufferedFrames(1) >= job.Ahead &&
                producer.WriterParked, 5000));
            Assert.Equal(job.Ahead, consumer.BufferedFrames(1));
            Assert.Equal(1, instrument.NoteOns);
            AdvanceToSteadyPlayback();
            Assert.False(consumer.Failed(1));
        } finally { instrument.Resume.Set(); }
    }

    [Fact]
    public void DraftControlsNeverInheritTheLongArrangementReserve() {
        if (!OperatingSystem.IsWindows()) return;
        string name = Key();
        using var consumer = new InstrumentStream(name, false);
        using var producer = new InstrumentStream(name, true);
        var job = new InstrumentStreamRequest(1, 0, 150000, [], Clock(), Ahead: 2048, Interactive: true);
        using var writer = new InstrumentStreamWriter(producer, new DelayedPulse(0), job);
        writer.Start();
        Assert.Equal(2048, consumer.BufferedFrames(1));
        var output = new float[1024];
        Assert.Equal(512, consumer.Read(1, 0, output));
        Assert.True(SpinWait.SpinUntil(() => consumer.BufferedFrames(1) >= 2048, 5000));
        Assert.Equal(2048, consumer.BufferedFrames(1));
    }

    [Fact]
    public void ProducerParksOnPauseAndResumesWithSmallDevicePeriods() {
        if (!OperatingSystem.IsWindows()) return;
        string name = Key();
        using var consumer = new InstrumentStream(name, false);
        using var producer = new InstrumentStream(name, true);
        var job = new InstrumentStreamRequest(1, 0, 12288, [new(1, 4097, 5000, 65, .5f)], Clock(), Interactive: true);
        using var writer = new InstrumentStreamWriter(producer, new DelayedPulse(0), job);
        writer.Start();
        Thread.Sleep(360);
        var output = new float[128];
        for (int i = 0; i < 4096; i += 64)
            Assert.Equal(64, consumer.Read(1, i, output));
        Thread.Sleep(150);
        Assert.Equal(64, consumer.Read(1, 4096, output));
        Assert.Equal(.7f, output[2]);
        Assert.Equal(-.35f, output[3]);
        consumer.Retire(1);
    }

    sealed class Constant : ISignalSource {
        public bool IsReady(int position, int count) => true;
        public int Mix(int position, float[] buffer, int index, int count) {
            for (int i = 0; i < count; i++) buffer[index + i] += .25f;
            return position + count;
        }
    }

    [Fact]
    public void BusAndChannelMixingHaveNoCallbackAllocation() {
        var bus = new WaveMix(Enumerable.Range(0, 8).Select(_ =>
            new Fader(new WaveMix([new Constant()]))));
        var output = new float[1024];
        for (int i = 0; i < 64; ++i) {
            bus.IsReady(i * 1024, 1024);
            bus.Mix(i * 1024, output, 0, 1024);
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        int end = 0;
        for (int i = 0; i < 512; ++i) {
            if (bus.IsReady(end, 1024)) end = bus.Mix(end, output, 0, 1024);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.Equal(1024 * 512, end);
        Assert.True(output[100] > 0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(13)]
    [InlineData(1027)]
    public void PrefillCompensatesForPluginLatencyOnSeek(int latency) {
        if (!OperatingSystem.IsWindows()) return;
        string name = Key();
        using var consumer = new InstrumentStream(name, false);
        using var producer = new InstrumentStream(name, true);
        var job = new InstrumentStreamRequest(2, 1200, 5000, [new(1, 1221, 2300, 65, .5f)], Clock());
        using var session = new InstrumentStreamWriter(producer, new DelayedPulse(latency), job, latency);
        session.Start();
        var output = new float[1024];
        Assert.Equal(512, consumer.Read(2, 1200, output));
        Assert.Equal(.7f, output[42]);
        Assert.Equal(-.35f, output[43]);
        Assert.Equal(2, output.Count(x => x != 0));
    }

    [Fact]
    public async Task ResidentWorkerFollowsTheDeviceClockAndReusesItsProcessAcrossSeeks() {
        string? path = Environment.GetEnvironmentVariable("UTVTU_TEST_SYNTH");
        string? uid = Environment.GetEnvironmentVariable("UTVTU_TEST_SYNTH_UID");
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(uid)) Assert.Skip("Configure a local VST3 instrument.");
        var setup = new InstrumentAudition.Setup(Environment.ProcessId, path, uid, null, Clock(), InstrumentOutput.Resident);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var timer = Stopwatch.StartNew();
        await using var client = await InstrumentAudition.LaunchAsync(setup, token);
        double startup = timer.Elapsed.TotalMilliseconds;
        int pid = client.ProcessId;
        var ring = Assert.IsType<InstrumentStream>(client.Stream);
        var audio = new float[1024];
        var request = new InstrumentStreamRequest(1, 0, 44100 * 3, [new(1, 0, 88200, 69, 100f / 127)], Clock());
        timer.Restart();
        await client.StartStreamAsync(request, token);
        double prefill = timer.Elapsed.TotalMilliseconds;
        var costs = new double[128];
        int missed = 0;
        int firstMiss = -1;
        double maxSkew = 0;
        int low = int.MaxValue;
        float peak = 0;
        timer.Restart();
        for (int i = 0; i < costs.Length; i++) {
            int frames = i == costs.Length - 1 ? 128 : 512;
            // Model a paced device. Only the actual host read is measured.
            if (i > 0) Thread.Sleep(Math.Max(0, (int)(i * 512000d / 44100 - timer.Elapsed.TotalMilliseconds)));
            maxSkew = Math.Max(maxSkew, timer.Elapsed.TotalMilliseconds - i * 512000d / 44100);
            low = Math.Min(low, ring.BufferedFrames(1));
            long begin = Stopwatch.GetTimestamp();
            int ready = ring.Read(1, i * 512, audio.AsSpan(0, frames * 2));
            costs[i] = Stopwatch.GetElapsedTime(begin).TotalMicroseconds;
            if (ready != frames) {
                if (firstMiss < 0) firstMiss = i;
                missed++;
            }
            for (int j = 0; j < 2 * ready; j++) peak = Math.Max(peak, Math.Abs(audio[j]));
        }
        Assert.False(ring.Failed(1));
        Assert.True(peak > 0 && float.IsFinite(peak));
        ring.Retire(1);
        timer.Restart();
        await client.StartStreamAsync(request with { Generation = 2, First = 22050 }, token);
        double seek = timer.Elapsed.TotalMilliseconds;
        Assert.Equal(pid, client.ProcessId);
        Assert.Equal(0, ring.Read(1, 65536, audio));
        Assert.Equal(512, ring.Read(2, 22050, audio));
        Assert.True(audio.Any(value => Math.Abs(value) > .00001f));
        ring.Retire(2);
        await client.StopAsync(token);
        Assert.True(client.IsAlive);
        Array.Sort(costs);
        log.WriteLine($"Resident startup={startup:F1}ms prefill={prefill:F2}ms seek={seek:F2}ms median={costs[64]:F2}us p95={costs[121]:F2}us max={costs[^1]:F2}us " +
            $"late={costs.Count(c => c > 512000000d / 44100)} underruns={missed}/128 low={low} firstMiss={firstMiss} maxSkew={maxSkew:F1}ms peak={peak:F5}");
    }
}
