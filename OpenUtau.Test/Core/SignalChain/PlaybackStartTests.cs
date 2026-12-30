#nullable enable
using System;
using System.Threading;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using OpenUtau.Audio;
using OpenUtau.Core.SignalChain;
using Xunit;

namespace OpenUtau.Core;

[Collection("UtvDesktop")]
public sealed class PlaybackStartTests {
    sealed class Signal(int length = 100000) : ISignalSource {
        internal bool Ready = true;
        internal int Calls;
        internal Action? OnMix;

        public bool IsReady(int position, int count) => Ready;
        public int Mix(int position, float[] buffer, int index, int count) {
            ++Calls;
            OnMix?.Invoke();
            int n = Math.Min(count, length - position);
            for (int i = 0; i < n; ++i) buffer[index + i] += ((position + i) % 101 - 50) / 128f;
            return position + n;
        }
    }

    static (MasterAdapter, CallbackTrackedSampleProvider) Create(ISignalSource signal, bool click = false) {
        var master = new MasterAdapter(signal) { Scale = .5 };
        master.BeginMetering();
        var metro = new MetronomeEngine();
        if (click) metro.SetEnabled(true, Format.Ustx.Create().timeAxis, 0);
        return (master, new CallbackTrackedSampleProvider(new PlaybackOverlay(master, metro, 0)));
    }

    [Theory]
    [InlineData(44100, false)]
    [InlineData(44100, true)]
    [InlineData(48000, false)]
    [InlineData(48000, true)]
    public void StartupReplaysEverySampleIncludingClickAndShortLoop(int rate, bool loop) {
        ISignalSource Source() => loop ? new LoopingSource(new Signal(), new PlaybackLoop(0, 83, 0)) : new Signal();
        var (dry, reference) = Create(Source(), true);
        var (master, tracked) = Create(Source(), true);
        tracked.PreparePlayback();
        var start = master.Position;
        Assert.Equal(loop ? (128 - 83) * 2 : 256, start);
        tracked.PreparePlayback();
        Assert.Equal(start, master.Position);
        var original = MiniAudioOutput.ForOutputRate(reference, rate);
        var prepared = MiniAudioOutput.ForOutputRate(tracked, rate);
        foreach (var n in new[] { 64, 2, 96, 508, 128, 1024, 2048 }) {
            var expected = new float[n];
            var after = new float[n + 8];
            Array.Fill(after, -99f);
            Assert.Equal(n, original.Read(expected, 0, n));
            Assert.Equal(n, prepared.Read(after, 4, n));
            Assert.Equal(expected, after[4..^4]);
            Assert.All(after[..4], v => Assert.Equal(-99f, v));
            Assert.All(after[^4..], v => Assert.Equal(-99f, v));
        }
        Assert.Equal(dry.Position, master.Position);
        Assert.Equal(dry.Levels, master.Levels);
        Assert.Equal(0, master.Waited);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(256)]
    [InlineData(410)]
    public void EndOfSongIsNeitherRepeatedNorPadded(int length) {
        var (master, tracked) = Create(new Signal(length));
        tracked.PreparePlayback();
        var buffer = new float[520];
        int n = tracked.Read(buffer, 2, 512);
        Assert.Equal(length, n);
        for (int i = 0; i < n; ++i) Assert.Equal((i % 101 - 50) / 256f, buffer[2 + i]);
        Assert.Equal(length, master.Position);
        Assert.Equal(0, tracked.Read(buffer, 2, 512));
    }

    [Fact]
    public void WaitingRenderDoesNotConsumeMusicOrAdvanceTheClockDuringSetup() {
        var source = new Signal { Ready = false };
        var (master, tracked) = Create(source, true);
        tracked.PreparePlayback();
        Assert.Equal(0, source.Calls);
        Assert.Equal(0, master.Position);
        Assert.Equal(0, master.Waited);
        Assert.Equal(default, master.Levels);
        var data = new float[256];
        Assert.Equal(data.Length, tracked.Read(data, 0, data.Length));
        Assert.All(data, sample => Assert.Equal(0f, sample));
        Assert.Equal(data.Length, master.Waited);
        source.Ready = true;
        Assert.Equal(data.Length, tracked.Read(data, 0, data.Length));
        var (_, reference) = Create(new Signal(), true);
        var expected = new float[data.Length];
        Assert.Equal(expected.Length, reference.Read(expected, 0, expected.Length));
        Assert.Equal(expected, data);
    }

    sealed class Samples(int channels, int rate, int frames) : ISampleProvider {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);
        internal int Position;
        public int Read(float[] output, int offset, int count) {
            int length = Math.Min(frames * channels - Position, count);
            for (int i = 0; i < length; ++i) output[offset + i] = ((Position + i) % 103 - 50) / 128f;
            Position += length;
            return length;
        }
    }

    [Theory]
    [InlineData(44100, 48000, 128)]
    [InlineData(44100, 48000, 512)]
    [InlineData(48000, 44100, 480)]
    [InlineData(44100, 96000, 256)]
    public void ActualDeviceFilterIsReadyBeforeTheFirstRead(int sourceRate, int rate, int frames) {
        var signal = new Samples(2, sourceRate, 100000);
        var output = MiniAudioOutput.ForOutputRate(signal, rate, frames);
        Assert.Equal(0, signal.Position);
        var samples = new float[frames * 2];
        var start = GC.GetAllocatedBytesForCurrentThread();
        int n = output.Read(samples, 0, samples.Length);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(0, allocated);
        Assert.Equal(samples.Length, n);
        Assert.Contains(samples, s => s != 0);
    }

    [Theory]
    [InlineData(44100, 48000, 2)]
    [InlineData(48000, 44100, 2)]
    [InlineData(22050, 44100, 1)]
    [InlineData(44100, 96000, 2)]
    [InlineData(96000, 44100, 1)]
    public void PrimedConversionMatchesStockWdlThroughRateBlockAndOffsetChanges(
            int sourceRate, int rate, int channels) {
        const int length = 6277;
        var a = new Samples(channels, sourceRate, length);
        var b = new Samples(channels, sourceRate, length);
        var expected = new WdlResamplingSampleProvider(a, rate).ToStereo();
        var actual = MiniAudioOutput.ForOutputRate(b, rate);
        Assert.Equal(0, b.Position);
        int[] sizes = [128, 1, 2, 64, 512, 237, 25, 256, 95, 1024];
        for (int i = 0; i < 200; i++) {
            int count = sizes[i % sizes.Length] * 2;
            int offset = i % 3 == 0 ? 0 : 4;
            var left = new float[count];
            var right = new float[offset + count + 2];
            Array.Fill(right, -13f);
            int n = expected.Read(left, 0, count);
            Assert.Equal(n, actual.Read(right, offset, count));
            Assert.Equal(left[..n], right[offset..(offset + n)]);
            Assert.All(right[..offset], value => Assert.Equal(-13f, value));
            Assert.All(right[(offset + count)..], value => Assert.Equal(-13f, value));
            Assert.Equal(a.Position, b.Position);
            if (n == 0) {
                Assert.Equal(channels * length, b.Position);
                return;
            }
        }
        Assert.Fail("Expected a finite end of stream.");
    }

    [Fact]
    public void CancelOrFaultAlwaysReleasesTheCallbackAndEffectGuards() {
        var source = new Signal();
        var (_, tracked) = Create(source);
        Assert.Throws<OperationCanceledException>(() => tracked.PreparePlayback(new CancellationToken(true)));
        Assert.False(tracked.InCallback);
        Assert.Equal(0, source.Calls);
        source.OnMix = () => {
            Assert.True(tracked.InCallback);
            Assert.True(RenderGate.InFlight > 0);
            throw new InvalidOperationException("test signal failed");
        };
        var error = Assert.Throws<InvalidOperationException>(() => tracked.PreparePlayback());
        Assert.Equal("test signal failed", error.Message);
        Assert.False(tracked.InCallback);
    }
}
