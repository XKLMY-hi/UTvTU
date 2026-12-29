using System;
using System.Threading;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Controls;

/// <summary>Per-channel extrema of the source window. Keep transients intact
/// without storing another copy of the samples or rescanning on every redraw.</summary>
internal sealed class ClipEnvelope {
    internal const int MaxBins = 4096;
    internal readonly record struct Peak(float Min, float Max);
    readonly Peak[] bins;
    readonly UAudioEdit window;
    internal int Channels { get; }
    internal int Length => bins.Length / Channels;
    internal ClipEnvelope(float[] samples, int channels, UAudioEdit edit, CancellationToken token) {
        if (channels is not (1 or 2) || edit.Frames <= 0 || edit.StartFrame < 0 ||
                edit.StartFrame > samples.Length / channels - edit.Frames)
            throw new ArgumentOutOfRangeException(nameof(edit));
        Channels = channels;
        window = edit;
        bins = new Peak[Math.Min(edit.Frames, MaxBins) * channels];
        int count = Length;
        int start = edit.StartFrame * channels;
        for (int b = 0; b < count; ++b) {
            if (b % 32 == 0) token.ThrowIfCancellationRequested();
            int end = (edit.StartFrame + (int)((long)(b + 1) * edit.Frames / count)) * channels;
            for (int c = 0; c < channels; ++c) {
                float lo = 0, hi = 0;
                for (int i = start + c; i < end; i += channels) {
                    float sample = samples[i];
                    if (sample < lo) lo = sample;
                    if (sample > hi) hi = sample;
                }
                bins[b * channels + c] = new Peak(lo, hi);
            }
            start = end;
        }
    }

    // Gain, fades and direction operate in playback order. Scaling duration
    // changes both the ruler and the fade lengths by the same proportion.
    internal Peak At(int x, int width, int channel, float gain, bool reverse) {
        int count = Length;
        int start = x * count / width;
        int end = Math.Max(start + 1, (x + 1) * count / width);
        float lo = 0, hi = 0;
        for (int i = start; i < end; ++i) {
            var p = bins[(reverse ? count - i - 1 : i) * Channels + channel];
            int frame = (int)((long)i * window.Frames / count);
            int remaining = window.Frames - 1 - frame;
            float factor = gain;
            if (frame < window.InLength - window.InOffset)
                factor *= (float)(frame + window.InOffset) / window.InLength;
            if (remaining < window.OutLength - window.OutOffset)
                factor *= (float)(remaining + window.OutOffset) / window.OutLength;
            lo = Math.Min(lo, p.Min * factor);
            hi = Math.Max(hi, p.Max * factor);
        }
        return new Peak(lo, hi);
    }
}
