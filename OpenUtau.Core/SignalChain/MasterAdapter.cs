using System;
using NAudio.Wave;
using System.Runtime.CompilerServices;
using System.Threading;

namespace OpenUtau.Core.SignalChain {
    public class MasterAdapter : ISampleProvider {
        private readonly WaveFormat waveFormat;
        private readonly ISignalSource source;
        private readonly SpectrumBus spectrum = SpectrumBus.Inst;
        private int position;
        internal PlaybackLoop? Loop => (source as LoopingSource)?.Loop;
        internal int Position => position;
        internal bool HasLiveInstruments { get; init; }

        public WaveFormat WaveFormat => waveFormat;
        public int Waited { get; private set; }
        public bool IsWaiting { get; private set; }
        /// <summary>主音量增益（混音台主推子，1.0 = 原声）。</summary>
        public double Scale {
            get => Volatile.Read(ref scale);
            set => Volatile.Write(ref scale, value);
        }
        double scale = 1;

        readonly StereoPeaks peaks = new();
        ProgramMeter? measurements;
        internal ProgramLevels Levels => measurements?.Reading ?? default;

        // Opt in on the transport path only. Offline exports and the tuning
        // keyboard don't pay for live monitoring.
        internal void BeginMetering() {
            if (waveFormat.Channels == 2) measurements = new ProgramMeter(waveFormat.SampleRate);
        }

        internal void EndMetering() => measurements?.Finish();

        public MasterAdapter(ISignalSource source) {
            this.source = source;
            waveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.SampleRate, source.Channels);
        }

        internal bool ReadyForPlayback(int count) => source.IsReady(position, count);

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public int Read(float[] buffer, int offset, int count) {
            // A resampler can already have enough input for a tiny output read.
            // A request for no data is not end of stream and must not seal the meter.
            if (count == 0) return 0;
            Array.Clear(buffer, offset, count);
            if (!source.IsReady(position, count)) {
                Waited += count;
                IsWaiting = true;
                // 频谱 tap：buffer 已在函数开头清零 → 频谱自然衰减归零
                spectrum.AddSamples(buffer, offset, count, waveFormat.Channels);
                return count;
            } else {
                int start = position;
                int pos = source.Mix(start, buffer, offset, count);
                int n = Math.Clamp(pos - start, 0, count);
                position = Loop?.Sample(pos) ?? pos;
                IsWaiting = false;
                double gain = Scale;
                if (gain != 1.0) {
                    for (int i = offset; i < offset + n; ++i)
                        buffer[i] = (float)(buffer[i] * gain);
                }
                if (measurements is { } meter) {
                    meter.Add(buffer, offset, n, start);
                    if (n == 0) meter.Finish();
                }
                var (first, second) = MixBuffer.StereoPeak(buffer, offset, n, null, 0);
                if (waveFormat.Channels == 2) peaks.Push(start, first, second);
                else {
                    float high = Math.Max(first, second);
                    peaks.Push(0, high, high);
                }
                // 频谱 tap：Scale 之后 = 最终可听混音（含效果器链）；用 n（实际有数据的长度）
                spectrum.AddSamples(buffer, offset, n, waveFormat.Channels);
                return n;
            }
        }

        /// <summary>读取主输出峰值 dB（-60..0）并清零。</summary>
        public float ReadAndResetPeakDb() => peaks.TakeMaximum();
        public (float Left, float Right) ReadAndResetChannels() => peaks.Take();

        public void SetPosition(int position) {
            this.position = position;
            Waited = 0;
            peaks.Clear();
            if (measurements != null) BeginMetering();
            // Reset time-domain state on seek (default no-op for non-EffectChain sources)
            source.Reset();
        }
    }
}
