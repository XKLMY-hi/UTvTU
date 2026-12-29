using System;
using System.Diagnostics;
using System.Linq;
using OpenUtau.Core.SignalChain;
using Xunit;

namespace OpenUtau.Test.Core.SignalChain;

public class ProgramMeterTests(ITestOutputHelper log) {
    // Reference numbers from FFmpeg ebur128=peak=true, raw stereo float at
    // each rate with exactly these six seconds of diagnostic signals.
    [Theory]
    [InlineData(44100, "tone", -20, -20, -20, -20)]
    [InlineData(48000, "tone", -20, -20, -20, -20)]
    [InlineData(96000, "tone", -20, -20, -20, -20)]
    [InlineData(44100, "gate", -11.4, -14.9, -9.4, -1.9)]
    [InlineData(48000, "gate", -11.4, -14.9, -9.4, -1.9)]
    [InlineData(96000, "gate", -11.5, -14.9, -9.5, -1.9)]
    [InlineData(44100, "peak", 1, 1.3, 1.3, 1)]
    [InlineData(48000, "peak", .9, 1.3, 1.3, 1)]
    [InlineData(96000, "peak", .9, 1.3, 1.3, 1)]
    [InlineData(44100, "quiet", -91.1, -91.1, -70, -90.5)]
    [InlineData(48000, "quiet", -91.1, -91.1, -70, -90.5)]
    [InlineData(96000, "quiet", -91.2, -91.2, -70, -90.5)]
    public void ContinuousStereoMatchesIndependentReference(int rate, string kind, double momentary, double shortTerm,
                                                           double integrated, double truePeak) {
        double[] levels = [0, .8, .05, .23, .006, .39];
        var samples = new float[12 * rate + 4];
        samples[0] = samples[1] = samples[2] = samples[^1] = 32;
        for (int i = 0; i < rate * 6; ++i) {
            double x = i * Math.Tau / rate;
            double gain = levels[i / rate];
            double ramp = Math.Min(1, Math.Min(i, 6 * rate - i) / (.05 * rate));
            (double left, double right) = kind switch {
                "gate" => (gain * Math.Sin(63 * x), gain * .55 * Math.Cos(1803 * x)),
                "peak" => (ramp * 1.12 * Math.Sin(Math.PI * (.5 * i + .25)), 0),
                "quiet" => (.00003 * Math.Sin(440 * x), .00003 * Math.Sin(440 * x)),
                _ => (.1 * Math.Sin(997 * x), .1 * Math.Sin(997 * x)),
            };
            samples[3 + i * 2] = (float)left;
            samples[4 + i * 2] = (float)right;
        }

        var meter = new ProgramMeter(rate);
        for (int i = 0; i < 12 * rate; i += 257)
            meter.Add(samples, 3 + i, Math.Min(257, 12 * rate - i), i);
        meter.Finish();
        var result = meter.Reading;
        log.WriteLine($"{rate} {kind} {result}");
        if (kind == "peak") Assert.True(samples.Skip(3).Take(12 * rate).Max(v => MathF.Abs(v)) < 1);
        Assert.InRange(result.Momentary!.Value, momentary - .1, momentary + .1);
        Assert.InRange(result.ShortTerm!.Value, shortTerm - .1, shortTerm + .1);
        if (kind == "quiet") Assert.Null(result.Integrated);
        else Assert.InRange(result.Integrated!.Value, integrated - .1, integrated + .1);
        Assert.InRange(result.TruePeak!.Value, truePeak - .15, truePeak + .15);
        var whole = new ProgramMeter(rate);
        whole.Add(samples, 3, 12 * rate, 0);
        whole.Finish();
        Assert.Equal(result, whole.Reading);
    }

    [Fact]
    public void WindowsIncludeOnlyFullBlocksAndSilenceHasNoIntegratedValue() {
        const int rate = 48000;
        var samples = new float[rate * 6];
        var meter = new ProgramMeter(rate);
        Assert.Equal(default, meter.Reading);
        meter.Add(samples, 0, rate * 8 / 10 - 2, 0);
        Assert.Null(meter.Reading.Momentary);
        Assert.Null(meter.Reading.ShortTerm);
        meter.Add(samples, rate * 8 / 10 - 2, 2, rate * 8 / 10 - 2);
        Assert.Equal(double.NegativeInfinity, meter.Reading.Momentary);
        Assert.Null(meter.Reading.Integrated);
        var count = rate * 8 / 10;
        meter.Add(samples, count, samples.Length - count - 2, count);
        Assert.Null(meter.Reading.ShortTerm);
        meter.Add(samples, samples.Length - 2, 2, samples.Length - 2);
        meter.Finish();
        Assert.Equal(double.NegativeInfinity, meter.Reading.ShortTerm);
        Assert.Equal(double.NegativeInfinity, meter.Reading.TruePeak);
        Assert.Null(meter.Reading.Integrated);
    }

    sealed class TestSignal : ISignalSource {
        public bool IsReady(int position, int count) => true;
        public int Mix(int position, float[] buffer, int index, int count) {
            for (int i = 0; i < count; i += 2) {
                float s = ((position + i) & 4) == 0 ? .5f : -.5f;
                buffer[index + i] = s;
                buffer[index + i + 1] = -s;
            }
            return position + count;
        }
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void DeviceOutputPreservesStereoAndMeasuresTheSourceAtItsOwnRate(int rate) {
        var master = new MasterAdapter(new TestSignal());
        master.BeginMetering();
        var output = OpenUtau.Audio.MiniAudioOutput.ForOutputRate(master, rate);
        Assert.Equal(0, master.Position);
        Assert.Equal(default, master.Levels);
        if (rate == master.WaveFormat.SampleRate) Assert.Same(master, output);
        Assert.Equal(rate, output.WaveFormat.SampleRate);
        Assert.Equal(2, output.WaveFormat.Channels);
        var samples = new float[256];
        for (int i = 0; i < 16; ++i) output.Read(samples, 0, samples.Length);
        long start = GC.GetAllocatedBytesForCurrentThread();
        int total = 0;
        for (int i = 0; i < 1024; ++i) total += output.Read(samples, 0, samples.Length);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        log.WriteLine($"Device rate={rate} bytes={bytes} source={master.Position / 2}");
        Assert.Equal(0, bytes);
        Assert.Equal(samples.Length * 1024, total);
        double expected = 1040d * 128 * master.WaveFormat.SampleRate / rate;
        Assert.InRange(master.Position / 2 - expected, -2, 8);
        Assert.NotNull(master.Levels.Integrated);
        Assert.Contains(samples, sample => sample > .25f);
        for (int i = 0; i < samples.Length; i += 2) Assert.Equal(-samples[i], samples[i + 1], 5);
    }

    [Fact]
    public void EmptyReadDoesNotFinalizeTheMeterBeforeTheNextSamples() {
        var master = new MasterAdapter(new TestSignal()) { Scale = .125 };
        master.BeginMetering();
        var buffer = new float[256];
        Assert.Equal(256, master.Read(buffer, 0, buffer.Length));
        var levels = master.Levels;
        Assert.Equal(0, master.Read(buffer, 4, 0));
        Assert.Equal(256, master.Position);
        Assert.Equal(levels, master.Levels);
        master.Scale = 1;
        for (int i = 0; i < 150; ++i) Assert.Equal(256, master.Read(buffer, 0, buffer.Length));
        Assert.NotNull(master.Levels.Integrated);
        Assert.True(master.Levels.TruePeak > levels.TruePeak + 12);
    }

    [Fact]
    public void DeviceResamplingOnlyWritesTheRequestedRange() {
        var straight = OpenUtau.Audio.MiniAudioOutput.ForOutputRate(new MasterAdapter(new TestSignal()), 48000);
        var offset = OpenUtau.Audio.MiniAudioOutput.ForOutputRate(new MasterAdapter(new TestSignal()), 48000);
        foreach (var n in new[] { 64, 2, 128, 512, 48, 96 }) {
            var expected = new float[n];
            var actual = new float[6 + n + 2];
            Array.Fill(actual, -99f);
            Assert.Equal(n, straight.Read(expected, 0, n));
            Assert.Equal(n, offset.Read(actual, 6, n));
            Assert.All(actual[..6], v => Assert.Equal(-99f, v));
            Assert.Equal(expected, actual[6..^2]);
            Assert.All(actual[^2..], v => Assert.Equal(-99f, v));
        }
    }

    [Fact]
    public void MasterMeasurementsFollowTheGainWithoutChangingAudioOrAllocatingOnCallback() {
        var dry = new MasterAdapter(new TestSignal()) { Scale = .5 };
        var live = new MasterAdapter(new TestSignal()) { Scale = .5 };
        live.BeginMetering();
        var a = new float[256];
        var b = new float[256];
        dry.Read(a, 0, a.Length);
        live.Read(b, 0, b.Length);
        Assert.Equal(a, b);
        Assert.Equal(default, dry.Levels);
        for (int i = 0; i < 400; ++i) live.Read(b, 0, b.Length);
        var first = live.Levels;
        Assert.NotNull(first.Integrated);
        Assert.NotNull(first.TruePeak);
        live.SetPosition(0);
        Assert.Equal(default, live.Levels);
        live.Scale = 1;
        for (int i = 0; i < 400; ++i) live.Read(b, 0, b.Length);
        Assert.Equal(20 * Math.Log10(2), live.Levels.Integrated!.Value - first.Integrated!.Value, 4);
        Assert.Equal(20 * Math.Log10(2), live.Levels.TruePeak!.Value - first.TruePeak!.Value, 4);
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < 4096; ++i) live.Read(b, 0, b.Length);
        var elapsed = Stopwatch.GetElapsedTime(start);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        log.WriteLine($"master + metering: 4096 x 128, {elapsed.TotalMilliseconds:F2} ms, {allocated} bytes");
        Assert.Equal(0, allocated);
        Assert.NotNull(live.Levels.ShortTerm);
        live.EndMetering();
        var final = live.Levels;
        live.EndMetering();
        Assert.Equal(final, live.Levels);
    }
}
