using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.Core.SignalChain;

public class AudioWarpProcessorTests(ITestOutputHelper log) {
    [Theory]
    [InlineData(.5, 0)]
    [InlineData(2, 0)]
    [InlineData(1, 12)]
    [InlineData(1, -12)]
    [InlineData(1.5, 5)]
    [InlineData(.75, -3)]
    public void IndependentPitchAndDurationKeepStereoPhase(double ratio, double semitones) {
        const int rate = 44100;
        var input = new float[rate * 2];
        for (int i = 0; i < rate; ++i) {
            input[i * 2] = .25f * MathF.Sin((float)(2 * Math.PI * 220 * i / rate));
            input[i * 2 + 1] = -input[i * 2];
        }
        var transform = new UAudioWarp { OriginalFrames = rate, InputFrames = rate,
            OutputFrames = (int)Math.Round(rate * ratio), Semitones = semitones };
        var started = Stopwatch.GetTimestamp();
        var output = AudioWarpProcessor.Render(input, 2, transform, default);
        double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        Assert.Equal(transform.OutputFrames * 2, output.Length);
        double expected = 220 * Math.Pow(2, semitones / 12);
        int first = -1, last = -1, crossings = 0;
        double energy = 0;
        for (int i = 0; i < transform.OutputFrames; ++i) {
            var x = output[i * 2];
            if (output[i * 2 + 1] != -x || !float.IsFinite(x)) Assert.Fail("Stereo coherence lost.");
            if (i > 1000 && i < transform.OutputFrames - 2500 && x > 0 && output[i * 2 - 2] <= 0) {
                if (first < 0) first = i;
                last = i;
                ++crossings;
            }
            energy += x * x;
        }
        double pitch = rate * (crossings - 1d) / (last - first);
        log.WriteLine($"{ratio}x {semitones:+0;-0;0} st, pitch {pitch:F2} Hz, expected {expected:F2}, {ms:F2} ms per stereo second");
        Assert.InRange(pitch, expected * .996, expected * 1.004);
        Assert.InRange(Math.Sqrt(energy / transform.OutputFrames), .15, .19);
    }

    [Fact]
    public void TimeTransformValidatesSourceAndRespectsItsExactWindow() {
        var source = new float[10000];
        Array.Fill(source, -.6f);
        Array.Fill(source, .27f, 1000, 6000);
        var transform = new UAudioWarp { OriginalFrames = 10000, InputStart = 1000,
            InputFrames = 6000, OutputFrames = 7100, Semitones = 2.5 };
        var result = AudioWarpProcessor.Render(source, 1, transform, default);
        Assert.Equal(7100, result.Length);
        Assert.All(result, x => Assert.Equal(.27f, x, 5));
        Assert.Throws<InvalidDataException>(() => AudioWarpProcessor.Render(source, 2, transform, default));
        Assert.Throws<InvalidDataException>(() => AudioWarpProcessor.Render(source, 1, transform with { OutputFrames = int.MaxValue }, default));
        Assert.Throws<InvalidDataException>(() => AudioWarpProcessor.Render(source, 1, transform with { Semitones = double.NaN }, default));
        Assert.Throws<InvalidDataException>(() => AudioWarpProcessor.Render(source, 1, transform with { Version = 3 }, default));
        Assert.Throws<OperationCanceledException>(() => AudioWarpProcessor.Render(source, 1, transform, new CancellationToken(true)));
    }
}
