using System;
using System.Diagnostics;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.SignalChain;
using Xunit;

namespace OpenUtau.Test.Core.SignalChain;

public sealed class LiveMixerTests(ITestOutputHelper log) {
    sealed class Constant(float value) : ISignalSource {
        public bool IsReady(int position, int count) => true;
        public int Mix(int position, float[] buffer, int index, int count) {
            for (int i = 0; i < count; ++i) buffer[index + i] += value;
            return position + count;
        }
    }

    sealed class Alternating : ISignalSource {
        internal int Resets { get; private set; }
        public bool IsReady(int position, int count) => true;
        public void Reset() => Resets++;
        public int Mix(int position, float[] buffer, int index, int count) {
            for (int i = 0; i < count; ++i)
                buffer[index + i] += ((position + i) & 1) == 0 ? -.25f : 1.25f;
            return position + count;
        }
    }

    [Theory]
    [InlineData(1, 255)]
    [InlineData(0, 2)]
    [InlineData(23, 3)]
    [InlineData(4, 8196)]
    public void StereoHeaderMetersAndMixerReadTheSameTransientIndependently(int start, int count) {
        var signal = new Alternating();
        var meter = new LevelTracker(signal);
        var output = Enumerable.Repeat(.25f, count + 8).ToArray();
        meter.Mix(start, output, 3, count);
        Assert.Equal(0f, meter.ReadAndResetPeakDb());
        Assert.Equal(-60f, meter.ReadAndResetPeakDb());
        var peaks = meter.ReadAndResetChannels();
        Assert.Equal(20 * Math.Log10(.25), peaks.Left, 4);
        Assert.Equal(20 * Math.Log10(1.25), peaks.Right, 4);
        Assert.Equal((-60f, -60f), meter.ReadAndResetChannels());
        Assert.Equal(.25f, output[2]);
        for (int i = 0; i < count; ++i)
            Assert.Equal(((start + i) & 1) == 0 ? 0 : 1.5f, output[i + 3]);
        meter.Mix(0, output, 0, 1);
        Assert.Equal(-60, meter.ReadAndResetChannels().Right);
        Assert.Equal(20 * Math.Log10(.25), meter.ReadAndResetPeakDb(), 4);
        meter.Mix(1, output, 1, 1);
        meter.Reset();
        Assert.Equal(1, signal.Resets);
        Assert.Equal((-60f, -60f), meter.ReadAndResetChannels());
        Assert.Equal(-60f, meter.ReadAndResetPeakDb());
    }

    [Theory]
    [InlineData(0, 257)]
    [InlineData(1, 256)]
    [InlineData(3, 3)]
    public void MasterAndConsoleKeepBothChannelsAndDrainIndependentlyOfHeader(int start, int count) {
        var source = new LevelTracker(new Alternating());
        var master = new MasterAdapter(source) { Scale = .5 };
        master.SetPosition(start);
        var output = Enumerable.Repeat(4f, count + 7).ToArray();
        Assert.Equal(count, master.Read(output, 3, count));
        Assert.Equal(4, output[2]);
        Assert.Equal(4, output[3 + count]);
        var program = master.ReadAndResetChannels();
        Assert.Equal(20 * Math.Log10(.125), program.Left, 4);
        Assert.Equal(20 * Math.Log10(.625), program.Right, 4);
        var strip = source.ReadMixerChannels();
        Assert.Equal(20 * Math.Log10(.25), strip.Left, 4);
        Assert.Equal(20 * Math.Log10(1.25), strip.Right, 4);
        Assert.Equal(strip, source.ReadAndResetChannels());
        Assert.Equal((-60f, -60f), source.ReadMixerChannels());
        Assert.Equal((-60f, -60f), master.ReadAndResetChannels());
        master.Scale = 0;
        master.Read(output, 1, count);
        Assert.Equal((-60f, -60f), master.ReadAndResetChannels());
        Assert.Equal(strip, source.ReadMixerChannels());
        master.Scale = 1;
        master.Read(output, 1, count);
        Assert.Equal(strip, master.ReadAndResetChannels());
        master.Read(output, 1, count);
        master.SetPosition(0);
        Assert.Equal((-60f, -60f), master.ReadAndResetChannels());
    }

    [Fact]
    public void EachPostFxMeterIgnoresOtherTracksAndTheExistingDestination() {
        var loud = new LevelTracker(new Constant(.75f));
        var quiet = new LevelTracker(new Constant(-.125f));
        var mute = new LevelTracker(new Constant(0));
        var bus = new WaveMix([loud, quiet, mute]);
        var output = Enumerable.Repeat(.0625f, 300).ToArray();
        Assert.Equal(257, bus.Mix(0, output, 7, 257));
        Assert.Equal(.0625f, output[6]);
        Assert.Equal(.0625f, output[264]);
        for (int i = 7; i < 264; ++i) Assert.Equal(.6875f, output[i]);
        Assert.Equal(.75f, loud.Peak);
        Assert.Equal(.125f, quiet.Peak);
        Assert.Equal(-60f, mute.ReadAndResetPeakDb());
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-100f)]
    [InlineData(72f)]
    public void OffsetAndOddLengthMixMatchesPerSamplePanAndFaderRamp(float pan) {
        var fader = new Fader(new Constant(-.375f)) { Pan = pan, Scale = .33f };
        var meter = new LevelTracker(fader);
        var output = new float[266];
        float gain = 1;
        for (int n = 0; n < 16; ++n) {
            if (n == 10) { fader.Pan = -pan; fader.Scale = .78f; }
            (float l, float r) = MusicMath.PanToChannelVolumes(fader.Pan);
            Array.Fill(output, .25f);
            meter.Peak = 0;
            int start = n * 257;
            Assert.Equal(start + 257, meter.Mix(start, output, 5, 257));
            float peak = 0;
            for (int i = 0; i < 257; ++i) {
                if (fader.Scale > gain) gain = Math.Min(fader.Scale, gain + .0005f);
                else if (fader.Scale < gain) gain = Math.Max(fader.Scale, gain - .0005f);
                float sample = -.375f * gain * (i % 2 == 0 ? l : r);
                peak = Math.Max(peak, Math.Abs(sample));
                Assert.Equal(.25f + sample, output[5 + i]);
            }
            Assert.Equal(.25f, output[4]);
            Assert.Equal(.25f, output[262]);
            Assert.Equal(peak, meter.Peak);
        }
    }

    [Fact]
    public void EightChannelsWithMetersAndMasterStayAllocationFree() {
        var tracks = Enumerable.Range(0, 8).Select(i => {
            var fader = new Fader(new Constant(.015625f)) { Pan = i * 10, Scale = .5f };
            fader.SetScaleToTarget();
            return new LevelTracker(fader);
        }).ToArray();
        var master = new MasterAdapter(new WaveMix(tracks));
        var output = new float[8820];
        for (int i = 0; i < 64; i++) master.Read(output, 0, 256);
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        long started = Stopwatch.GetTimestamp();
        for (int n = 0; n < 4096; n++) master.Read(output, 0, 256);
        var elapsed = Stopwatch.GetElapsedTime(started);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
        bytes = GC.GetAllocatedBytesForCurrentThread();
        master.Read(output, 0, output.Length);
        long largeBlock = GC.GetAllocatedBytesForCurrentThread() - bytes;
        log.WriteLine($"Live perf mixer 8x128 blocks=4096 elapsed={elapsed.TotalMilliseconds:F2}ms allocated={allocated}B 100ms={largeBlock}B");
        Assert.Equal(0, allocated);
        Assert.Equal(0, largeBlock);
        Assert.All(tracks, track => Assert.True(track.Peak > 0));
    }
}
