using System;
using System.IO;
using System.Linq;
using NAudio.Wave;
using OpenUtau.Core.Recording;
using Xunit;

namespace OpenUtau.Test.Core.Recording;

public sealed class VoiceTakeTests : IDisposable {
    readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("utv-voice-take-");
    string Output => Path.Combine(folder.FullName, "take.wav");
    public void Dispose() => folder.Delete(true);

    static byte[] Pcm(params short[] samples) {
        var bytes = new byte[samples.Length * 2];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    static short[] Read(string path) {
        using var file = new WaveFileReader(path);
        Assert.Equal(1, file.WaveFormat.Channels);
        Assert.Equal(44100, file.WaveFormat.SampleRate);
        Assert.Equal(16, file.WaveFormat.BitsPerSample);
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        short[] samples = new short[bytes.Length / 2];
        Buffer.BlockCopy(bytes, 0, samples, 0, bytes.Length);
        return samples;
    }

    [Fact]
    public void KeepsFirstWordBeforeFirstOutputPollAndCutsAtPunchOut() {
        using var take = new VoiceTake(Output, 6 / 44.1, 0);
        take.Push(Pcm(1, 2, 3, 4), 8, null);
        take.Push(Pcm(5, 6), 4, 3 / 44.1);
        Assert.Equal(3, take.Frames);
        take.Push(Pcm(7, 8, 9, 10), 8, 6 / 44.1);
        Assert.True(take.Full);
        take.Push(Pcm(11), 2, 12);
        Assert.Equal(new short[] { 4, 5, 6, 7, 8, 9 }, Read(take.Complete()));
    }

    [Theory]
    [InlineData(10, 0)]
    [InlineData(0, 441)]
    [InlineData(-10, 882)]
    public void AppliesSignedAlignmentAndPreservesContinuousSamplesThroughJitter(int advance, int leading) {
        using var take = new VoiceTake(Output, 1000, advance);
        var block = Pcm(Enumerable.Repeat((short)17, 441).ToArray());
        take.Push(block, block.Length, -100);
        Assert.Equal(0, take.Frames);
        take.Push(block, block.Length, 20);
        take.Push(block, block.Length, 32);
        take.Push(block, block.Length, 38);
        var samples = Read(take.Complete());
        Assert.Equal(leading + 1323, samples.Length);
        Assert.All(samples[..leading], s => Assert.Equal(0, s));
        Assert.All(samples[leading..], s => Assert.Equal(17, s));
        Assert.False(take.Interrupted);
    }

    [Fact]
    public void MeterIsIndependentOfCountInAndInputWaitDoesNotAdvanceTake() {
        using var take = new VoiceTake(Output, 1000, 0);
        take.Push(Pcm(short.MinValue, 1), 4, -7);
        Assert.True(take.Clipped);
        Assert.Equal(1, take.ReadPeak());
        Assert.Equal(0, take.ReadPeak());
        take.Push(Pcm(5, 6), 4, 2 / 44.1);
        take.Push(Pcm(7, 8), 4, null);
        Assert.Equal(2, take.Frames);
        take.Push(Pcm(9, 10), 4, 4 / 44.1);
        Assert.True(take.Interrupted);
        Assert.Equal(new short[] { 5, 6, 9, 10 }, Read(take.Complete()));
    }

    [Fact]
    public void UnfinishedTakeIsRemovedAndFilesAreNeverReplaced() {
        using (var take = new VoiceTake(Output, 1000, 0)) {
            Assert.Throws<InvalidOperationException>(() => take.Complete());
            Assert.Throws<ArgumentOutOfRangeException>(() => take.Push(new byte[3], 3, 0));
        }
        Assert.False(File.Exists(Output));
        File.WriteAllText(Output, "keep");
        Assert.Throws<IOException>(() => new VoiceTake(Output, 1000, 0));
        Assert.Equal("keep", File.ReadAllText(Output));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VoiceTake(Output, double.NaN, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VoiceTake(Output, 100, 501));
    }
}
