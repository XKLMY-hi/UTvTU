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
