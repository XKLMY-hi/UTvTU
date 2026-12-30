using System;
using System.Diagnostics;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.Core.SignalChain;

public sealed class ChannelAutomationTests(ITestOutputHelper log) {
    sealed class Constant : ISignalSource {
        public bool IsReady(int position, int count) => true;
        public int Mix(int position, float[] buffer, int index, int count) {
            for (int i = index; i < index + count; ++i) buffer[i] += 1;
            return position + count;
        }
    }

    static Fader Create(UTrackAutomation data) {
        var project = OpenUtau.Core.Format.Ustx.Create();
        project.tempos.Add(new UTempo(480, 60));
        project.timeAxis.BuildSegments(project);
        var fader = new Fader(new Constant()) { Scale = .5f, Pan = 25f };
        fader.SetScaleToTarget();
        fader.SetAutomation(project, project.tracks[0], data);
        return fader;
    }

    [Fact]
    public void TempoTrimAndPanFollowMusicalTicksAcrossSeeksAndOddSizedCallbacks() {
        var data = new UTrackAutomation([new(0, -12), new(960, 12)], [new(0, -100), new(960, 100)]);
        var fader = Create(data);
        // The first 480 ticks take 500ms. The next 480 take a full second.
        var output = new float[140002];
        fader.Mix(0, output, 0, output.Length);
        foreach (var (frame, tick) in new[] { (0, 0), (11025, 240), (22050, 480), (44100, 720), (66150, 960), (70000, 1200) }) {
            var (l, r) = MusicMath.PanToChannelVolumes(25 + (float)data.At(AutomationParameter.Pan, tick));
            var scale = .5 * Math.Pow(10, .05 * data.At(AutomationParameter.Volume, tick));
            Assert.Equal(scale * l, output[2 * frame], 5);
            Assert.Equal(scale * r, output[2 * frame + 1], 5);
        }
        var slice = new float[263];
        foreach (int start in new[] { 0, 101, 43107, 44099, 45002, 123401, 122, 132300 }) {
            Array.Fill(slice, .125f);
            fader.Mix(start, slice, 4, 257);
            Assert.Equal(.125f, slice[3]);
            Assert.Equal(.125f, slice[261]);
            for (int i = 0; i < 257; ++i) Assert.Equal(.125f + output[start + i], slice[4 + i]);
        }
    }

    [Fact]
    public void HoldingAnEndpointAtTheFloorMutesAndClearingTheLaneRestoresTheFader() {
        var fader = Create(new UTrackAutomation([new(100, -60)], []));
        var output = new float[4];
        fader.Mix(0, output, 0, 4);
        Assert.All(output, v => Assert.Equal(0, v));
        fader.SetAutomation(OpenUtau.Core.Format.Ustx.Create(), fader.Owner!, UTrackAutomation.Empty);
        fader.Mix(112, output, 0, 4);
        var (left, right) = MusicMath.PanToChannelVolumes(25);
        Assert.Equal(new[] { .5f * left, .5f * right, .5f * left, .5f * right }, output);
    }

    [Theory]
    [InlineData(-70.35f)]
    [InlineData(0f)]
    [InlineData(80.188f)]
    public void InterpolatedGainsAgreeWithDirectEvaluationAcrossTheFullRange(float pan) {
        var project = OpenUtau.Core.Format.Ustx.Create();
        var data = new UTrackAutomation([new(0, -60), new(960, 12)], [new(0, -100), new(960, 100)]);
        var fader = new Fader(new Constant()) { Pan = pan };
        fader.SetAutomation(project, project.tracks[0], data);
        var output = new float[88202];
        fader.Mix(0, output, 0, output.Length);
        double worst = 0;
        for (int i = 0; i <= 44100; ++i) {
            double t = i / 44100d;
            var (left, right) = MusicMath.PanToChannelVolumes(pan + (float)(-100 + t * 200));
            double scale = i == 0 ? 0 : Math.Pow(10, (-60 + t * 72) / 20);
            worst = Math.Max(worst, Math.Max(Math.Abs(scale * left - output[2 * i]),
                Math.Abs(scale * right - output[2 * i + 1])));
        }
        log.WriteLine($"Pan {pan}: largest full-scale error {worst:E3}");
        Assert.InRange(worst, 0, .000004);
    }

    [Fact]
    public void DisjointBreakpointsAndHeldValuesDoNotDependOnDeviceBlockBoundaries() {
        var project = OpenUtau.Core.Format.Ustx.Create();
        project.tempos.Add(new UTempo(12, 144));
        project.timeAxis.BuildSegments(project);
        var data = new UTrackAutomation(
            [new(2, -60), new(8, -12), new(14, -12), new(19, 4)],
            [new(1, -100), new(6, 100), new(9, 15), new(11, 15), new(16, -32)]);
        var automation = new ChannelAutomation(project, data);
        var input = Enumerable.Range(0, 2583).Select(i => (i % 67 - 33) / 48f).ToArray();
        var whole = new float[input.Length];
        var split = new float[input.Length];
        float initial = .25f, current = initial;
        automation.Mix(0, input, whole, 17, .73f, ref initial);
        int start = 0;
        foreach (int count in new[] { 1, 481, 1, 27, 381, 802, 13, 877 }) {
            automation.Mix(start, input.AsSpan(start, count), split.AsSpan(start, count), 17, .73f, ref current);
            start += count;
        }
        Assert.Equal(input.Length, start);
        Assert.Equal(initial, current);
        Assert.Equal(whole, split);
        Assert.Equal(0f, whole[0]);
        Assert.True(Math.Abs(whole[^1]) > 0);
    }

    [Fact]
    public void EightActiveVolumeAndPanRampsStayAllocationFree() {
        var data = new UTrackAutomation([new(0, -42), new(60000, 3)], [new(0, 55), new(60000, -90)]);
        var mixer = new WaveMix(Enumerable.Range(0, 8).Select(_ => (ISignalSource)Create(data)).ToList());
        var output = new float[256];
        for (int i = 0; i < 128; i++) mixer.Mix(i * 256, output, 0, 256);
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        long started = Stopwatch.GetTimestamp();
        for (int i = 0; i < 4096; i++) {
            Array.Clear(output);
            mixer.Mix(i * 256, output, 0, 256);
        }
        var elapsed = Stopwatch.GetElapsedTime(started);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
        log.WriteLine($"Automation 8x128 frames, 4096 callbacks, mean {elapsed.TotalMicroseconds/4096:F2}us, allocated={allocated}B");
        Assert.Equal(0, allocated);
        Assert.True(output[0] > 0);
    }
}
