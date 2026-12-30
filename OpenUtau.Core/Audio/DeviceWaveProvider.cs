using System;
using System.IO;
using System.Runtime.InteropServices;
using NAudio.Wave;

namespace OpenUtau.Audio;

/// <summary>Float graph to a reusable Windows device byte buffer.</summary>
public sealed class DeviceWaveProvider : IWaveProvider {
    readonly ISampleProvider source;
    readonly float[] samples;
    public WaveFormat WaveFormat => source.WaveFormat;

    public DeviceWaveProvider(ISampleProvider source) {
        this.source = source;
        if (WaveFormat.BitsPerSample != 32 || WaveFormat.BlockAlign != WaveFormat.Channels * sizeof(float))
            throw new ArgumentException("Expected floating-point PCM.", nameof(source));
        // Cover the entire first 200 ms WASAPI queue. Larger driver requests
        // can be filled in aligned chunks without growing the callback buffer.
        samples = new float[(WaveFormat.SampleRate + 4) / 5 * WaveFormat.Channels];
    }

    public int Read(byte[] buffer, int offset, int count) {
        // NAudio's ISampleProvider overload aliases byte[] as float[]. The
        // runtime still sees a byte array: Array.Clear clears only a quarter
        // of the mix and Array.Copy cannot copy the prepared float prefix.
        var destination = buffer.AsSpan(offset, count);
        int total = 0;
        int aligned = count - count % WaveFormat.BlockAlign;
        while (total < aligned) {
            int request = Math.Min(samples.Length, (aligned - total) / sizeof(float));
            int n = source.Read(samples, 0, request);
            if ((uint)n > (uint)request || n % WaveFormat.Channels != 0)
                throw new InvalidDataException("Invalid sample count at the audio output.");
            MemoryMarshal.AsBytes(samples.AsSpan(0, n)).CopyTo(destination[total..]);
            total += n * sizeof(float);
            if (n < request) break;
        }
        destination[total..].Clear();
        return total;
    }
}
