using System;

namespace OpenUtau.Core.SignalChain {
    public class Fader : ISignalSource {
        private readonly ISignalSource source;
        private float pan = 0;
        private float scale = 1;
        private float scaleTarget = 1;
        private float[] scaleBuffer = new float[AudioSettings.BlockSize * AudioSettings.Channels];

        public Fader(ISignalSource source) {
            this.source = source;
        }

        public float Scale {
            get => scaleTarget;
            set => scaleTarget = value;
        }

        public float Pan {
            get => pan;
            set => pan = value;
        }

        public void SetScaleToTarget() {
            scale = scaleTarget;
        }

        public bool IsReady(int position, int count) {
            return source.IsReady(position, count);
        }

        public int Mix(int position, float[] buffer, int index, int count) {
            if (scaleBuffer.Length < count) {
                scaleBuffer = new float[count];
            }
            Array.Clear(scaleBuffer, 0, count);
            (float volumeLeft, float volumeRight) = MusicMath.PanToChannelVolumes(pan);
            int ret = source.Mix(position, scaleBuffer, 0, count);
            for (int i = 0; i < count; ++i) {
                if (scaleTarget > scale) {
                    scale = Math.Min(scaleTarget, scale + 0.0005f);
                } else if (scaleTarget < scale) {
                    scale = Math.Max(scaleTarget, scale - 0.0005f);
                }
                // 交织布局显式化：左声道 = 偶数索引（AudioSettings.Channels 声道约定）
                buffer[index + i] += scaleBuffer[i] * scale * (i % AudioSettings.Channels == 0 ? volumeLeft : volumeRight);
            }
            return ret;
        }
    }
}
