using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace OpenUtau.Core.SignalChain {
    public class LevelTracker : ISignalSource {
        private readonly ISignalSource inner;
        private float[] channel = new float[MixBuffer.Capacity];
        // Separate accumulators let the mixer and arrangement poll at their own
        // rates. Neither display steals the other display's transient peaks.
        float peak, left, right;
        public float Peak {
            get => Volatile.Read(ref peak);
            set => Volatile.Write(ref peak, value);
        }

        public LevelTracker(ISignalSource inner) { this.inner = inner; }

        public bool IsReady(int position, int count) => inner.IsReady(position, count);

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public int Mix(int position, float[] buffer, int index, int count) {
            // The destination already contains every preceding channel. Measure
            // only this post-insert signal, then add it into the same output.
            if (channel.Length < count) channel = new float[count];
            Array.Clear(channel, 0, count);
            int ret = inner.Mix(position, channel, 0, count);
            var (first, second) = MixBuffer.StereoPeak(channel, 0, count, buffer, index);
            bool aligned = (position & 1) == 0;
            Accumulate(ref left, aligned ? first : second);
            Accumulate(ref right, aligned ? second : first);
            Accumulate(ref peak, Math.Max(first, second));
            return ret;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Accumulate(ref float value, float sample) {
            // Exactly one writer on the audio thread. UI readers only reset to
            // zero. A simultaneous reset cannot replace a larger incoming peak.
            if (sample > Volatile.Read(ref value)) Volatile.Write(ref value, sample);
        }

        public void Reset() {
            inner.Reset();
            Peak = 0;
            Volatile.Write(ref left, 0);
            Volatile.Write(ref right, 0);
        }

        static float Decibels(float value, float upper) =>
            value <= .001f ? -60f : Math.Clamp(20f * MathF.Log10(value), -60f, upper);

        public float ReadAndResetPeakDb() => Decibels(Interlocked.Exchange(ref peak, 0), 0);
        public (float Left, float Right) ReadAndResetChannels() =>
            (Decibels(Interlocked.Exchange(ref left, 0), 12), Decibels(Interlocked.Exchange(ref right, 0), 12));
    }
}

