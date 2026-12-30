#nullable enable
using System;
using System.Runtime.InteropServices;
using NAudio.Wave;
using OpenUtau.Audio;
using OpenUtau.Core;
using OpenUtau.Core.SignalChain;
using Xunit;

namespace OpenUtau.Test.Core.SignalChain;

[Collection("UtvDesktop")]
public sealed class DeviceWaveProviderTests {
    sealed class Pulse(int end) : ISignalSource {
        public bool IsReady(int position, int count) => true;
        public int Mix(int position, float[] buffer, int index, int count) {
            Assert.IsType<float[]>(buffer);
            int stop = Math.Min(position + count, end);
            for (int i = position; i < stop && i < 512; i++)
                buffer[index + i - position] += (i & 1) == 0 ? .15f : -.2f;
            return stop;
        }
    }

    [Theory]
    [InlineData(false, 128)]
    [InlineData(true, 441)]
    [InlineData(true, 882)]
    [InlineData(false, 13230)]
    public void WindowsReusedBytesNeverFeedBackAndPreparedAudioCanCrossTheFirstRead(bool prime, int frames) {
        int block = frames * 2;
        int length = block * 4 + 38;
        var mix = new MasterAdapter(new Pulse(length));
        var click = new MetronomeEngine();
        click.SetEnabled(false);
        var callback = new CallbackTrackedSampleProvider(new PlaybackOverlay(mix, click, 0));
        if (prime) callback.PreparePlayback();
        var wave = new DeviceWaveProvider(callback);
        Assert.Same(callback.WaveFormat, wave.WaveFormat);
        const int offset = 8;
        var bytes = new byte[offset + block * sizeof(float) + 8];
        Array.Fill(bytes, (byte)0x42);
        Assert.Equal(0, wave.Read(bytes, offset, 0));
        int read = 0;
        for (int j = 0; j < 6; ++j) {
            int n = wave.Read(bytes, offset, block * sizeof(float));
            Assert.Equal(Math.Min(length - read, block) * sizeof(float), n);
            var samples = MemoryMarshal.Cast<byte, float>(bytes.AsSpan(offset, block * sizeof(float)));
            for (int i = 0; i < block; ++i) {
                float expected = read + i < 512 ? (i % 2 == 0 ? .15f : -.2f) : 0;
                Assert.Equal(expected, samples[i]);
            }
            read += n / sizeof(float);
            Assert.Equal(0x42, bytes[offset - 1]);
            Assert.Equal(0x42, bytes[^8]);
        }
        Assert.Equal(length, read);
    }

    sealed class Input : ISampleProvider {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);
        public Action? DuringRead;
        public bool Empty;
        public int Read(float[] buffer, int offset, int count) {
            DuringRead?.Invoke();
            if (Empty) return 0;
            buffer.AsSpan(offset, count).Fill(.1f);
            return count;
        }
    }

    [Fact]
    public void NewKeyRacingLastReadKeepsDeviceAliveOrRequestsAReopen() {
        var source = new Input { Empty = true };
        var old = new CallbackTrackedSampleProvider(source) { Editing = true };
        var bytes = new byte[512];
        var output = new DeviceWaveProvider(old);
        source.DuringRead = () => Assert.True(old.RenewEditing());
        Assert.Equal(bytes.Length, output.Read(bytes, 0, bytes.Length));
        Assert.False(old.Drained);
        source.DuringRead = null;
        source.Empty = false;
        Assert.Equal(bytes.Length, output.Read(bytes, 0, bytes.Length));
        Assert.Equal(.1f, BitConverter.ToSingle(bytes));
        source.Empty = true;
        Assert.Equal(0, output.Read(bytes, 0, bytes.Length));
        Assert.True(old.Drained);
        Assert.False(old.RenewEditing());
        Assert.All(bytes, value => Assert.Equal(0, value));
    }

    [Fact]
    public void DeviceBridgeAllocatesNothingOnTheHotPath() {
        var output = new DeviceWaveProvider(new Input());
        var buffer = new byte[441 * 8];
        for (int i = 0; i < 32; ++i) output.Read(buffer, 0, buffer.Length);
        long before = GC.GetAllocatedBytesForCurrentThread();
        int total = 0;
        for (int i = 0; i < 1000; ++i) total += output.Read(buffer, 0, buffer.Length);
        long after = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(buffer.Length * 1000, total);
        Assert.Equal(before, after);
    }
}
