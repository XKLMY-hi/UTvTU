using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace OpenUtau.Core.SignalChain {
    public class Fader : ISignalSource {
        private readonly ISignalSource source;
        private volatile ChannelAutomation? automation;
        internal Ustx.UTrack? Owner { get; private set; }
        internal TrackBusMix? BusMix { get; set; }

        internal void SetAutomation(Ustx.UProject project, Ustx.UTrack track, Ustx.UTrackAutomation data) {
            Owner = track;
            automation = data.IsEmpty ? null : new ChannelAutomation(project, data);
        }

        private volatile float pan;
        private float appliedPan = float.NaN;
        private float volumeLeft, volumeRight;
        private Vector<float> panGains;
        private float scale = 1;
        private volatile float scaleTarget = 1;
        private float[] scaleBuffer = new float[MixBuffer.Capacity];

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

        void UpdatePan(float value) {
            (volumeLeft, volumeRight) = MusicMath.PanToChannelVolumes(value);
            appliedPan = value;
            Span<float> gains = stackalloc float[Vector<float>.Count];
            for (int i = 0; i < gains.Length; i += 2) {
                gains[i] = volumeLeft;
                gains[i + 1] = volumeRight;
            }
            panGains = new Vector<float>(gains);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public int Mix(int position, float[] buffer, int index, int count) {
            if (scaleBuffer.Length < count) {
                scaleBuffer = new float[count];
            }
            Array.Clear(scaleBuffer, 0, count);
            float requestedPan = pan;
            if (requestedPan != appliedPan) UpdatePan(requestedPan);
            int ret = source.Mix(position, scaleBuffer, 0, count);
            float target = scaleTarget;
            if (automation is { } current && AudioSettings.Channels == 2) {
                current.Mix(position, scaleBuffer.AsSpan(0, count), buffer.AsSpan(index, count), requestedPan, target, ref scale);
                return ret;
            }
            int i = 0;
            // Preserve both floating point multiplications in the same order as
            // the scalar ramp. The steady state has no per-sample branch or modulo.
            if (scale == target && AudioSettings.Channels == 2 && Vector.IsHardwareAccelerated) {
                var gain = new Vector<float>(scale);
                for (; i <= count - Vector<float>.Count; i += Vector<float>.Count) {
                    var scaled = new Vector<float>(scaleBuffer, i) * gain * panGains;
                    (new Vector<float>(buffer, index + i) + scaled).CopyTo(buffer, index + i);
                }
            }
            for (; i < count; ++i) {
                if (target > scale) {
                    scale = Math.Min(target, scale + 0.0005f);
                } else if (target < scale) {
                    scale = Math.Max(target, scale - 0.0005f);
                }
                // 交织布局显式化：左声道 = 偶数索引（AudioSettings.Channels 声道约定）
                buffer[index + i] += scaleBuffer[i] * scale * (i % AudioSettings.Channels == 0 ? volumeLeft : volumeRight);
            }
            return ret;
        }
    }
}
