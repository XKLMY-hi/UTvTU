using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Vst;

public class InstrumentPcmTests(ITestOutputHelper output) {
    [Fact]
    public void RejectsOverwrittenResetAndClosedBlocksWithoutReusingAudio() {
        string name = "utvtu-midi-" + Guid.NewGuid().ToString("N");
        using var reader = new InstrumentPcm(name, writer: false);
        using var writer = new InstrumentPcm(name, writer: true);
        var input = Enumerable.Range(0, 1026).Select(i => i / 2048f).ToArray();
        var audio = new float[InstrumentPcm.SamplesPerBlock];
        Assert.False(reader.TryRead(1, audio, out _));
        writer.Write(120, input, 1, 512);
        Assert.True(reader.TryRead(reader.Latest, audio, out var first));
        Assert.Equal(new InstrumentPcmBlock(1, 1, 120, 512), first);
        Assert.Equal(input[1], audio[0]);
        Assert.Equal(input[^2], audio[^1]);
        for (int i = 0; i < InstrumentPcm.Capacity; i++) writer.Write(120 + (i + 1) * 512, input, 0, 256);
        Assert.False(reader.TryRead(first.Sequence, audio, out _));
        Assert.All(audio, sample => Assert.Equal(0, sample));
        Assert.True(reader.TryRead(reader.Latest, audio, out var recent));
        Assert.Equal(input[511], audio[511]);
        Assert.All(audio.Skip(512), sample => Assert.Equal(0, sample));
        writer.Reset();
        Assert.Equal(0, reader.Latest);
        Assert.False(reader.TryRead(recent.Sequence, audio, out _));
        writer.Write(0, input, 0, 500);
        Assert.True(reader.TryRead(reader.Latest, audio, out var restarted));
        Assert.Equal(first.Generation + 1, restarted.Generation);
        Assert.True(restarted.Sequence > recent.Sequence);
        reader.Dispose();
        Assert.False(reader.TryRead(restarted.Sequence, audio, out _));
        Assert.All(audio, sample => Assert.Equal(0, sample));
    }

    [Fact]
    public void WarmStereoTransferPreservesInputWithoutPerBlockAllocations() {
        string name = "utvtu-midi-" + Guid.NewGuid().ToString("N");
        using var reader = new InstrumentPcm(name, writer: false);
        using var writer = new InstrumentPcm(name, writer: true);
        var input = new float[InstrumentPcm.SamplesPerBlock];
        var audio = new float[InstrumentPcm.SamplesPerBlock];
        Array.Fill(input, .25f);
        bool okay = true;
        void Run() {
            for (int i = 0; i < 1024; i++) {
                writer.Write(i * 512, input, 0, 512);
                okay &= reader.TryRead(reader.Latest, audio, out var block) && block.Frame == i * 512;
            }
        }
        Run();
        long memory = GC.GetAllocatedBytesForCurrentThread();
        long started = Stopwatch.GetTimestamp();
        Run();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - memory;
        double microseconds = Stopwatch.GetElapsedTime(started).TotalMicroseconds / 1024;
        output.WriteLine($"PCM shared stereo transfer={microseconds:F3} us/block, allocated={allocated} B/1024 blocks");
        Assert.True(okay);
        Assert.Equal(0, allocated);
        Assert.Equal(input, audio);
    }

    [Fact]
    public async Task AbnormalWorkerExitClosesTheMonitorAndDoesNotBlockDisposal() {
        string path = Environment.GetEnvironmentVariable("UTVTU_TEST_SYNTH");
        if (string.IsNullOrWhiteSpace(path)) Assert.Skip("No test synth configured.");
        var project = new UProject();
        project.timeAxis.BuildSegments(project);
        var setup = new InstrumentAudition.Setup(Environment.ProcessId, path,
            Environment.GetEnvironmentVariable("UTVTU_TEST_SYNTH_UID"), null,
            InstrumentClock.Capture(project.timeAxis, 0, 44100, project.resolution), InstrumentOutput.DeviceWithMeter);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await InstrumentAudition.LaunchAsync(setup, timeout.Token);
        using var ownWorker = Process.GetProcessById(client.ProcessId);
        var monitor = Assert.IsType<InstrumentPcm>(client.Monitor);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RenderBlockAsync(512, timeout.Token));
        ownWorker.Kill();
        await ownWorker.WaitForExitAsync(timeout.Token);
        while (client.IsAlive) await Task.Delay(10, timeout.Token);
        await Assert.ThrowsAsync<System.IO.IOException>(() => client.StopAsync(timeout.Token));
        await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, monitor.Latest);
    }

    [Fact]
    public async Task IndependentWorkerDeliversScoreAndLiveNotesWithoutAnAudioDevice() {
        string path = Environment.GetEnvironmentVariable("UTVTU_TEST_SYNTH");
        if (string.IsNullOrWhiteSpace(path)) Assert.Skip("No test synth configured.");
        var project = new UProject();
        project.timeAxis.BuildSegments(project);
        var setup = new InstrumentAudition.Setup(Environment.ProcessId, path,
            Environment.GetEnvironmentVariable("UTVTU_TEST_SYNTH_UID"), null,
            InstrumentClock.Capture(project.timeAxis, 0, 44100, project.resolution), InstrumentOutput.SharedMemory);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var timer = Stopwatch.StartNew();
        await using var client = await InstrumentAudition.LaunchAsync(setup, token);
        double startup = timer.Elapsed.TotalMilliseconds;
        using var process = Process.GetProcessById(client.ProcessId);
        var pcm = Assert.IsType<InstrumentPcm>(client.Monitor);
        var audio = new float[InstrumentPcm.SamplesPerBlock];
        Assert.Equal(0, await client.RenderBlockAsync(512, token));
        await client.PressAsync(60, 88, token);
        await client.ReleaseAsync(60, token);
        float peak = 0;
        for (int i = 0; i < 12; ++i) {
            var sequence = await client.RenderBlockAsync(512, token);
            Assert.True(pcm.TryRead(sequence, audio, out var info));
            Assert.Equal(i * 512L, info.Frame);
            peak = Math.Max(peak, audio.Max(sample => Math.Abs(sample)));
        }
        Assert.True(peak > 0 && float.IsFinite(peak));
        long last = pcm.Latest;
        var clip = new UInstrumentClip { Notes = { new UInstrumentNote { Key = 69, Length = 1920 } } };
        await client.PlayAsync(clip, project.timeAxis, 0, token);
        Assert.False(pcm.TryRead(last, audio, out _));
        var costs = new double[128];
        peak = 0;
        for (int i = 0; i < costs.Length; i++) {
            int frames = i == costs.Length - 1 ? 128 : 512;
            timer.Restart();
            long sequence = await client.RenderBlockAsync(frames, token);
            bool read = pcm.TryRead(sequence, audio, out var info);
            costs[i] = timer.Elapsed.TotalMilliseconds;
            Assert.True(read);
            Assert.Equal(i * 512L, info.Frame);
            Assert.Equal(frames, info.Frames);
            peak = Math.Max(peak, audio.Max(sample => Math.Abs(sample)));
        }
        Assert.True(peak > 0 && float.IsFinite(peak));
        await client.StopAsync(token);
        Assert.Equal(0, await client.RenderBlockAsync(512, token));
        Assert.Equal(0, pcm.Latest);
        Array.Sort(costs);
        output.WriteLine($"PCM startup={startup:F2} ms, median={costs[64]:F3} ms, p95={costs[121]:F3} ms, " +
            $"max={costs[^1]:F3} ms, late={costs.Count(c => c > 512000d / InstrumentPcm.Rate)}, " +
            $"working set peak={process.PeakWorkingSet64 / 1048576d:F1} MiB, signal peak={peak:F5}");
    }
}
