using System.Collections.Generic;
using System.Linq;

namespace OpenUtau.Core.SignalChain {
    public class WaveMix : ISignalSource {
        private readonly List<ISignalSource> sources;

        public WaveMix(IEnumerable<ISignalSource> sources) {
            this.sources = sources.ToList();
        }

        public bool IsReady(int position, int count) {
            foreach (var source in sources) {
                if (!source.IsReady(position, count)) return false;
            }
            return true;
        }

        public int Mix(int position, float[] buffer, int index, int count) {
            int end = 0;
            foreach (var source in sources) {
                end = System.Math.Max(end, source.Mix(position, buffer, index, count));
            }
            return end;
        }
    }
}
