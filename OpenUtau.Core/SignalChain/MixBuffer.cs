using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace OpenUtau.Core.SignalChain;

// Shared interleaved-buffer operations. Compile these sample loops at their
// optimized tier from the first call, before an active transport can trigger OSR.
internal static class MixBuffer {
    // Includes 100 ms WASAPI requests, slightly larger than a 4096-frame block.
    internal static int Capacity => Math.Max(4096, Math.Max(AudioSettings.BlockSize,
        (AudioSettings.SampleRate + 9) / 10)) * AudioSettings.Channels;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void Sum(float[] input, int start, float[] buffer, int dest, int count) {
        int i = 0;
        if (Vector.IsHardwareAccelerated) {
            for (; i <= count - Vector<float>.Count; i += Vector<float>.Count) {
                var sum = new Vector<float>(input, start + i) + new Vector<float>(buffer, dest + i);
                sum.CopyTo(buffer, dest + i);
            }
        }
        for (; i < count; i++) buffer[dest + i] += input[start + i];
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void Send(float[] source, float gain, float[] destination, int count) {
        if (gain == 0) return;
        int i = 0;
        if (Vector.IsHardwareAccelerated) {
            var level = new Vector<float>(gain);
            for (; i <= count - Vector<float>.Count; i += Vector<float>.Count) {
                var sum = new Vector<float>(destination, i) + new Vector<float>(source, i) * level;
                sum.CopyTo(destination, i);
            }
        }
        for (; i < count; ++i) destination[i] += source[i] * gain;
    }

    // Peak of this channel only, optionally adding its post-FX samples into the
    // accumulated mix. Compare before selecting to ignore NaN like the scalar loop.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static float Peak(float[] input, int start, int count, float[]? output = null, int dest = 0) {
        var (even, odd) = StereoPeak(input, start, count, output, dest);
        return Math.Max(even, odd);
    }

    // Relative to the beginning of this block. The caller knows whether the
    // first source sample is left or right, independently of output offset.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static (float Even, float Odd) StereoPeak(float[] input, int start, int count, float[]? output, int dest) {
        int i = 0;
        float even = 0, odd = 0;
        if (Vector.IsHardwareAccelerated && count >= Vector<float>.Count) {
            var largest = Vector<float>.Zero;
            for (; i <= count - Vector<float>.Count; i += Vector<float>.Count) {
                var samples = new Vector<float>(input, start + i);
                var mag = Vector.Abs(samples);
                largest = Vector.ConditionalSelect(Vector.GreaterThan(mag, largest), mag, largest);
                if (output != null) (samples + new Vector<float>(output, dest + i)).CopyTo(output, dest + i);
            }
            for (int lane = 0; lane < Vector<float>.Count; lane += 2) {
                if (largest[lane] > even) even = largest[lane];
                if (largest[lane + 1] > odd) odd = largest[lane + 1];
            }
        }
        for (; i < count; ++i) {
            float sample = input[start + i];
            float mag = MathF.Abs(sample);
            if ((i & 1) == 0) {
                if (mag > even) even = mag;
            } else if (mag > odd) odd = mag;
            if (output != null) output[dest + i] += sample;
        }
        return (even, odd);
    }
}
