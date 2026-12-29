using System;
using System.Runtime.CompilerServices;

namespace OpenUtau.Core.SignalChain {
    public class LevelTracker : ISignalSource {
        private readonly ISignalSource inner;
        private float[] channel = new float[MixBuffer.Capacity];
        // Separate accumulators let the mixer and arrangement poll at their own
        // rates. Neither display steals the other display's transient peaks.
        readonly StereoPeaks header = new();
        readonly StereoPeaks console = new();
        public float Peak {
            get => console.LinearPeak;
            set => console.LinearPeak = value;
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
            header.Push(position, first, second);
            console.Push(position, first, second);
            return ret;
        }

        public void Reset() {
            inner.Reset();
            console.Clear();
            header.Clear();
        }

        public float ReadAndResetPeakDb() => console.TakeMaximum();
        public (float Left, float Right) ReadAndResetChannels() => header.Take();
        internal (float Left, float Right) ReadMixerChannels() => console.Take();
    }
}
