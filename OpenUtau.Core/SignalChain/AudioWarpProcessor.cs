using System;
using System.IO;
using System.Threading;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.SignalChain;

/// <summary>Offline, stereo-linked time-domain processing at the editor's
/// sample rate. First change pitch with a band-limited resampler, then align
/// overlapping grains for the requested duration. No FFT or file I/O runs
/// in the output callback, and the two channels share every alignment.</summary>
internal static class AudioWarpProcessor {
    const int Taps = 32;
    const int Phases = 512;

    internal static float[] Render(float[] original, int channels, UAudioWarp warp, CancellationToken cancellation) {
        warp.Validate();
        cancellation.ThrowIfCancellationRequested();
        if (channels is not (1 or 2) || (long)warp.OriginalFrames * channels != original.Length)
            throw new InvalidDataException("The source duration has changed since the clip was edited.");
        var source = original.AsSpan(warp.InputStart * channels, warp.InputFrames * channels);
        int shifted = Math.Max(1, checked((int)Math.Round(warp.InputFrames / Math.Pow(2, warp.Semitones / 12))));
        if ((long)shifted * channels > Array.MaxLength) throw new InvalidDataException("Audio is too long.");
        if (shifted == warp.InputFrames)
            return Stretch(source, channels, warp.OutputFrames, cancellation);
        var pitched = Resample(source, channels, shifted, cancellation);
        return shifted == warp.OutputFrames ? pitched : Stretch(pitched, channels, warp.OutputFrames, cancellation);
    }

    static float[] Filter(double cutoff) {
        var table = new float[(Phases + 1) * Taps];
        for (int phase = 0; phase <= Phases; ++phase) {
            double sum = 0;
            for (int j = 0; j < Taps; ++j) {
                double t = j - (Taps / 2 - 1) - (double)phase / Phases;
                double x = Math.PI * cutoff * t;
                double window = .5 + .5 * Math.Cos(2 * Math.PI * t / Taps);
                double c = cutoff * window * (x == 0 ? 1 : Math.Sin(x) / x);
                table[phase * Taps + j] = (float)c;
                sum += c;
            }
            for (int j = 0; j < Taps; ++j) table[phase * Taps + j] /= (float)sum;
        }
        return table;
    }

    static float[] Resample(ReadOnlySpan<float> source, int channels, int frames, CancellationToken cancellation) {
        int length = source.Length / channels;
        double step = (double)length / frames;
        var table = Filter(Math.Min(1, 1 / step) * .96);
        var output = new float[frames * channels];
        for (int i = 0; i < frames; ++i) {
            if ((i & 4095) == 0) cancellation.ThrowIfCancellationRequested();
            double pos = i * step;
            int center = (int)pos;
            int start = center - (Taps / 2 - 1);
            int first = (int)Math.Round((pos - center) * Phases) * Taps;
            float left = 0, right = 0;
            for (int j = 0; j < Taps; ++j) {
                int sample = Math.Clamp(start + j, 0, length - 1) * channels;
                float tap = table[first + j];
                left += tap * source[sample];
                if (channels == 2) right += tap * source[sample + 1];
            }
            output[i * channels] = left;
            if (channels == 2) output[i * channels + 1] = right;
        }
        return output;
    }

    static float[] Stretch(ReadOnlySpan<float> input, int channels, int frames, CancellationToken cancellation) {
        int length = input.Length / channels;
        if (length == frames) return input.ToArray();
        var output = new float[frames * channels];
        int hop = Math.Min(1024, Math.Min(length, frames) / 6);
        if (hop < 8) {
            for (int i = 0; i < frames; ++i)
                input.Slice((int)((long)i * length / frames) * channels, channels).CopyTo(output.AsSpan(i * channels));
            return output;
        }
        int size = hop * 2;
        var blend = new float[size];
        for (int i = 0; i < size; ++i) blend[i] = .5f - .5f * MathF.Cos(MathF.PI * i / (size - 1));
        input[..(size * channels)].CopyTo(output);
        int written = size;
        while (written < frames) {
            cancellation.ThrowIfCancellationRequested();
            int count = Math.Min(hop, frames - written);
            int overlap = size - count;
            int dest = written - overlap;
            int target = (int)Math.Round(dest * (double)(length - size) / (frames - size));
            int inputStart = written + count == frames ? length - size :
                FindOverlap(input, output.AsSpan(dest * channels, overlap * channels), target, length - size, channels, hop);
            for (int i = 0; i < overlap; ++i) {
                float w = blend[i * (size - 1) / (overlap - 1)];
                int a = (dest + i) * channels, b = (inputStart + i) * channels;
                for (int ch = 0; ch < channels; ++ch)
                    output[a + ch] += (input[b + ch] - output[a + ch]) * w;
            }
            input.Slice((inputStart + overlap) * channels, count * channels).CopyTo(output.AsSpan(written * channels));
            written += count;
        }
        return output;
    }

    static int FindOverlap(ReadOnlySpan<float> input, ReadOnlySpan<float> tail, int target, int max, int channels, int hop) {
        int radius = Math.Min(hop, 625);
        int first = Math.Max(0, target - radius), last = Math.Min(max, target + radius);
        int best = target;
        // Search the whole interval coarsely, then refine at single-frame
        // resolution. Include stereo energy separately even for anti-phase audio.
        for (int pass = 0; pass < 2; ++pass) {
            int step = pass == 0 ? 4 : 1, stride = pass == 0 ? Math.Min(11, Math.Max(1, hop / 24)) : 2;
            double energy = 0;
            for (int i = 0; i < tail.Length; i += stride * channels) {
                energy += tail[i] * tail[i];
                if (channels == 2) energy += tail[i + 1] * tail[i + 1];
            }
            if (energy < 1e-12) return target;
            double top = double.NegativeInfinity;
            for (int t = first; t <= last; t += step) {
                double corr = 0, norm = 0;
                int at = t * channels;
                for (int j = 0; j < tail.Length; j += stride * channels) {
                    float x = input[at + j];
                    corr += x * tail[j];
                    norm += x * x;
                    if (channels == 2) {
                        x = input[at + j + 1];
                        corr += x * tail[j + 1];
                        norm += x * x;
                    }
                }
                // Symmetric normalisation discourages matching a transient with
                // a quiet patch of similar shape. A small prior limits drift.
                double distance = (double)(t - target) / radius;
                double score = 2 * corr / (norm + energy) - .025 * distance * distance;
                if (score > top) { top = score; best = t; }
            }
            first = Math.Max(0, best - 5);
            last = Math.Min(max, best + 5);
        }
        return best;
    }
}
