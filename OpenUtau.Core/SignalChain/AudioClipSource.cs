using System;
using System.Runtime.CompilerServices;

namespace OpenUtau.Core.SignalChain;

// A graph owns the positions and envelopes, not a second copy of the recording.
// Once published a decoded float buffer is immutable. A reload replaces it on
// the part; an in-flight graph can finish reading the previous array safely.
internal sealed class AudioClipSource : ISignalSource {
    readonly float[] samples;
    readonly int offset, end, skip, fadeIn, fadeOut, copies, inOffset, outOffset;
    readonly float gain;
    readonly bool reverse;

    internal AudioClipSource(float[] samples, int channels, int firstFrame, int skipFrames,
            int trimFrames, int fadeInFrames, int fadeOutFrames, double gainDb = 0,
            bool reverse = false, int inOffset = 0, int outOffset = 0) {
        if (channels is not (1 or 2) || samples.Length % channels != 0)
            throw new ArgumentException("Expected complete mono or stereo frames.");
        if (skipFrames < 0 || trimFrames < 0) throw new ArgumentOutOfRangeException(nameof(skipFrames));
        this.samples = samples;
        int length = Math.Max(0, samples.Length / channels - Math.Min(skipFrames, samples.Length / channels) - trimFrames);
        skip = Math.Min(skipFrames, samples.Length / channels) * channels;
        offset = checked(firstFrame * 2);
        end = checked(offset + length * 2);
        fadeIn = Math.Max(0, fadeInFrames);
        fadeOut = Math.Max(0, fadeOutFrames);
        copies = 2 / channels;
        this.reverse = reverse;
        this.inOffset = inOffset;
        this.outOffset = outOffset;
        gain = gainDb == 0 ? 1f : (float)Math.Pow(10, gainDb / 20);
    }

    public bool IsReady(int position, int count) => true;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public int Mix(int position, float[] buffer, int index, int count) {
        int first = Math.Max(position, offset);
        int last = Math.Min(position + count, end);
        if (first >= last) return last;
        int dest = index + first - position;
        int start = first - offset;
        int length = last - first;
        if (!reverse && gain == 1 && start / 2 >= fadeIn - inOffset && (end - last) / 2 >= fadeOut - outOffset) {
            if (copies == 1) {
                MixBuffer.Sum(samples, skip + start, buffer, dest, length);
            } else {
                for (int i = 0; i < length; i++) buffer[dest + i] += samples[skip + (start + i) / 2];
            }
            return last;
        }
        for (int i = 0; i < length; i++) {
            int frame = (start + i) / 2;
            int fromEnd = (end - offset) / 2 - 1 - frame;
            // Reverse complete frames, never individual interleaved channels.
            int source = reverse ? fromEnd * 2 + ((start + i) & 1) : start + i;
            float sample = samples[skip + source / copies] * gain;
            if (frame < fadeIn - inOffset) sample *= (float)(frame + inOffset) / fadeIn;
            if (fromEnd < fadeOut - outOffset) sample *= (float)(fromEnd + outOffset) / fadeOut;
            buffer[dest + i] += sample;
        }
        return last;
    }
}
