using System;
using System.Threading;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Export {
    /// <summary>Levels of the delivered stereo samples, after conversion to the output format.
    /// Counters refer to individual samples across both channels.</summary>
    public sealed record MixdownReport(ProgramLevels Levels, long Frames, long ClippedSamples, long ReplacedSamples) {
        public bool Silent => Levels.TruePeak is null or double.NegativeInfinity;
    }

    internal static class ExportWaveWriter {
        internal static MixdownReport? Write(string path, ISampleProvider input, ExportAudioOptions options,
            CancellationToken cancellation, Action<double>? progress = null, double durationSeconds = 0, bool measure = false) {
            options.Validate();
            cancellation.ThrowIfCancellationRequested();
            ISampleProvider source = input.WaveFormat.SampleRate == options.SampleRate ? input
                : new WdlResamplingSampleProvider(input, options.SampleRate);
            int channels = source.WaveFormat.Channels;
            var format = options.Format == ExportWaveFormat.Float32
                ? WaveFormat.CreateIeeeFloatWaveFormat(options.SampleRate, channels)
                : new WaveFormat(options.SampleRate, options.Format == ExportWaveFormat.Pcm24 ? 24 : 16, channels);
            var meter = measure && channels == 2 ? new ProgramMeter(options.SampleRate) : null;
            long written = 0, clipped = 0, replaced = 0;
            AtomicFile.Write(path, temporary => {
                using var writer = new WaveFileWriter(temporary, format);
                var samples = new float[4096 * channels];
                var bytes = new byte[samples.Length * (format.BitsPerSample / 8)];
                int read;
                while ((read = source.Read(samples, 0, samples.Length)) > 0) {
                    cancellation.ThrowIfCancellationRequested();
                    if (options.Format == ExportWaveFormat.Float32) {
                        // Float WAV preserves headroom; PCM formats saturate at full scale.
                        for (int i = 0; i < read; ++i) {
                            if (float.IsFinite(samples[i])) continue;
                            samples[i] = 0;
                            ++replaced;
                        }
                        writer.WriteSamples(samples, 0, read);
                    } else {
                        int stride = format.BitsPerSample / 8;
                        int scale = 1 << (format.BitsPerSample - 1);
                        for (int i = 0; i < read; i++) {
                            double value = samples[i];
                            if (!double.IsFinite(value)) { value = 0; ++replaced; }
                            if (value < -1 || value > 1) ++clipped;
                            int pcm = (int)Math.Clamp(Math.Round(value * scale), -scale, scale - 1);
                            if (meter != null) samples[i] = pcm / (float)scale;
                            for (int b = 0; b < stride; b++) bytes[i * stride + b] = (byte)(pcm >> (8 * b));
                        }
                        writer.Write(bytes, 0, read * stride);
                    }
                    // Use the exact quantized PCM or preserved float headroom.
                    // Only channel parity is needed even on multi-hour exports.
                    meter?.Add(samples, 0, read, (int)(written & 1));
                    written += read;
                    if (durationSeconds > 0) progress?.Invoke(Math.Min(1, written / (durationSeconds * options.SampleRate * channels)));
                }
                cancellation.ThrowIfCancellationRequested();
            });
            if (meter == null) return null;
            meter.Finish();
            return new(meter.Reading, written / channels, clipped, replaced);
        }
    }
}
