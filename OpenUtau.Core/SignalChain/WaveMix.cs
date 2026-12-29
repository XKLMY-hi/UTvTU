using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace OpenUtau.Core.SignalChain {
    public class WaveMix : ISignalSource {
        private readonly ISignalSource[] sources;

        public WaveMix(IEnumerable<ISignalSource> sources) {
            this.sources = sources.ToArray();
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void Reset() {
            foreach (var source in sources) source.Reset();
        }

        public bool IsReady(int position, int count) {
            foreach (var source in sources) {
                if (!source.IsReady(position, count)) return false;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public int Mix(int position, float[] buffer, int index, int count) {
            int end = 0;
            foreach (var source in sources) {
                end = System.Math.Max(end, source.Mix(position, buffer, index, count));
            }
            return end;
        }
    }
}
