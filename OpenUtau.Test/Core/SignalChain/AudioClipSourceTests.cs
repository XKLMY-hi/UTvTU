using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NAudio.Wave;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.Core.SignalChain;

public sealed class AudioClipSourceTests(ITestOutputHelper log) {
    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(2, 0, 0)]
    [InlineData(1, 17, 23)]
    [InlineData(2, 17, 23)]
    [InlineData(2, 75, 122)]
    public void WindowsAndOverlappingFadesMatchTheOriginalPcm(int channels, int fadeIn, int fadeOut) {
        var pcm = Enumerable.Range(0, channels * 120).Select(i => (i - 50f) / 250).ToArray();
        var original = (float[])pcm.Clone();
        const int start = 13, skip = 8, trim = 10;
        const int length = 120 - skip - trim;
        var clip = new AudioClipSource(pcm, channels, start, skip, trim, fadeIn, fadeOut);
        var buffer = Enumerable.Repeat(.3f, 301).ToArray();
        for (int pos = 0; pos < 248; pos += 31) {
            int n = clip.Mix(pos, buffer, pos + 5, 31);
            Assert.Equal(Math.Min((start + length) * 2, pos + 31), n);
        }
        for (int i = 0; i < buffer.Length; i++) {
            int local = i - 5 - start * 2;
            float sample = 0;
            if (local >= 0 && local < length * 2) {
                int frame = local / 2;
                int reverse = length - 1 - frame;
                sample = pcm[(skip + frame) * channels + local % channels];
                if (frame < fadeIn) sample *= (float)frame / fadeIn;
                if (reverse < fadeOut) sample *= (float)reverse / fadeOut;
            }
            Assert.Equal(.3f + sample, buffer[i]);
        }
        Assert.Equal(original, pcm);
        var empty = new AudioClipSource(pcm, channels, start, 80, 80, fadeIn, fadeOut);
        Assert.Equal(start * 2, empty.Mix(0, buffer, 0, 100));
    }

    [Fact]
    public async Task RebuildingPlaybackWithLongBackingAudioDoesNotDuplicateThePcm() {
        var directory = Directory.CreateTempSubdirectory("utv-pcm-");
        try {
            string path = Path.Combine(directory.FullName, "audio.wav");
            using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(44100, 2))) {
                var tone = Enumerable.Repeat(.05f, 88200).ToArray();
                for (int i = 0; i < 10; ++i) writer.WriteSamples(tone, 0, tone.Length);
            }
            var project = OpenUtau.Core.Format.Ustx.Create();
            var wave = new UWavePart { FilePath = path, skip = 96, trim = 96, fadein = 120, fadeout = 145 };
            await wave.LoadForAuditionAsync(project);
            var output = new float[1024];
            var graph = wave.TrimSamples(project);
            graph.Mix(12000, output, 0, output.Length);
            long before = GC.GetAllocatedBytesForCurrentThread();
            long started = Stopwatch.GetTimestamp();
            for (int n = 0; n < 128; ++n) graph = wave.TrimSamples(project);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            log.WriteLine($"Live perf PCM={wave.Samples.Length * 4}B 128 graphs={allocated}B elapsed={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F2}ms");
            Assert.True(allocated < 65536);
            Array.Clear(output);
            wave.fadein = 9000;
            Assert.Equal(13024, graph.Mix(12000, output, 0, output.Length));
            Assert.All(output, sample => Assert.Equal(.05f, sample, 5));
            var newGraph = wave.TrimSamples(project);
            Array.Clear(output);
            newGraph.Mix(12000, output, 0, output.Length);
            Assert.All(output, sample => Assert.InRange(sample, 0, .01f));
        } finally { directory.Delete(true); }
    }
}
