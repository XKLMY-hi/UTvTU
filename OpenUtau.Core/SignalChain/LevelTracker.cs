using System;
using System.Runtime.CompilerServices;

namespace OpenUtau.Core.SignalChain {
    public class LevelTracker : ISignalSource {
        private readonly ISignalSource inner;
        private float[] channel = new float[MixBuffer.Capacity];
        public volatile float Peak;

        public LevelTracker(ISignalSource inner) { this.inner = inner; }

        public bool IsReady(int position, int count) => inner.IsReady(position, count);

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public int Mix(int position, float[] buffer, int index, int count) {
            // The destination already contains every preceding channel. Measure
            // only this post-insert signal, then add it into the same output.
            if (channel.Length < count) channel = new float[count];
            Array.Clear(channel, 0, count);
            int ret = inner.Mix(position, channel, 0, count);
            float max = MixBuffer.Peak(channel, 0, count, buffer, index);
            if (max > Peak) Peak = max;
            return ret;
        }

        public float ReadAndResetPeakDb() {
            float p = Peak; Peak = 0;
            if (p <= 0.00001f) return -60f;
            return Math.Clamp(20f * MathF.Log10(p), -60f, 0f);
        }
    }
}

