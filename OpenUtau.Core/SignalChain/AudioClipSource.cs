using System;
using System.Numerics;

namespace OpenUtau.Core.SignalChain;

// A graph owns the positions and envelopes, not a second copy of the recording.
// Once published a decoded float buffer is immutable. A reload replaces it on
// the part; an in-flight graph can finish reading the previous array safely.
internal sealed class AudioClipSource : ISignalSource {
    readonly float[] samples;
    readonly int offset, end, skip, fadeIn, fadeOut, copies;

    internal AudioClipSource(float[] samples, int channels, int firstFrame, int skipFrames,
            int trimFrames, int fadeInFrames, int fadeOutFrames) {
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
    }

    public bool IsReady(int position, int count) => true;

    public int Mix(int position, float[] buffer, int index, int count) {
        int first = Math.Max(position, offset);
        int last = Math.Min(position + count, end);
        if (first >= last) return last;
        int dest = index + first - position;
        int start = first - offset;
        int length = last - first;
        if (start / 2 >= fadeIn && (end - last) / 2 >= fadeOut) {
            if (copies == 1) {
                Sum(samples, skip + start, buffer, dest, length);
            } else {
                for (int i = 0; i < length; i++) buffer[dest + i] += samples[skip + (start + i) / 2];
            }
            return last;
        }
        for (int i = 0; i < length; i++) {
            int frame = (start + i) / 2;
            int fromEnd = (end - offset) / 2 - 1 - frame;
            float sample = samples[skip + (start + i) / copies];
            if (frame < fadeIn) sample *= (float)frame / fadeIn;
            if (fromEnd < fadeOut) sample *= (float)fromEnd / fadeOut;
            buffer[dest + i] += sample;
        }
        return last;
    }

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
}
