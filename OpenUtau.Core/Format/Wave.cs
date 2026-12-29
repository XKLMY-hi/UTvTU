using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NAudio.Flac;
using NAudio.Vorbis;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NLayer.NAudioSupport;
using NWaves.Signals;

namespace OpenUtau.Core.Format {
    public static class Wave {
        public static Func<string, WaveStream> OverrideMp3Reader;

        public static WaveStream OpenFile(string filepath) => OpenFile(filepath, Path.GetExtension(filepath).ToLowerInvariant());

        internal static WaveStream OpenEmbedded(string filepath) => OpenFile(filepath, string.Empty);

        static WaveStream OpenFile(string filepath, string ext) {
            // UTV stores original audio bytes as media/<sha256>. Decoders must
            // recognise these files without relying on a filename extension.
            byte[] buffer = new byte[128];
            using (var stream = File.OpenRead(filepath)) {
                stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            }
            string tag = System.Text.Encoding.ASCII.GetString(buffer, 0, 4);
            if (tag == "RIFF") {
                return new WaveFileReader(filepath);
            }
            bool mp3 = buffer.AsSpan(0, 3).SequenceEqual("ID3"u8) ||
                (buffer[0] == 0xff && (buffer[1] & 0xe6) == 0xe2 &&
                 (buffer[1] & 0x18) != 0x08 && (buffer[2] & 0x0c) != 0x0c && (buffer[2] & 0xf0) != 0xf0);
            if (ext == ".mp3" || (ext.Length == 0 && mp3)) {
                if (OverrideMp3Reader != null) {
                    return OverrideMp3Reader(filepath);
                }
                return new Mp3FileReaderBase(filepath, wf => new Mp3FrameDecompressor(wf));
            }
            if (tag == "OggS") {
                string text = System.Text.Encoding.ASCII.GetString(buffer);
                if (text.Contains("vorbis")) {
                    return new VorbisWaveReader(filepath);
                }
                if (text.Contains("OpusHead")) {
                    return new OpusOggWaveReader(filepath);
                }
            }
            if (tag == "fLaC") {
                return new FlacReader(filepath);
            }
            if (ext is ".aiff" or ".aif" or ".aifc" ||
                (tag == "FORM" && System.Text.Encoding.ASCII.GetString(buffer, 8, 4) is "AIFF" or "AIFC")) {
                return new AiffFileReader(filepath);
            }
            throw new Exception("Unsupported audio file format.");
        }

        public static float[] GetStereoSamples(WaveStream waveStream) {
            ISampleProvider provider = waveStream.ToSampleProvider();
            if (provider.WaveFormat.SampleRate != 44100) {
                provider = new WdlResamplingSampleProvider(provider, 44100);
            }
            if (provider.WaveFormat.Channels > 2) {
                provider = provider.ToStereo();
            }
            return GetSamples(provider);
        }

        public static void WriteMono16Wav(string path, float[] samples) {
            using var writer = new WaveFileWriter(path, new WaveFormat(44100, 16, 1));
            var pcm = new byte[8192];
            for (int start = 0; start < samples.Length; start += pcm.Length / 2) {
                int count = Math.Min(pcm.Length / 2, samples.Length - start);
                for (int i = 0; i < count; i++) {
                    float value = samples[start + i];
                    short sample = (short)((float.IsFinite(value) ? Math.Clamp(value, -1f, 1f) : 0f) * short.MaxValue);
                    pcm[i * 2] = (byte)sample;
                    pcm[i * 2 + 1] = (byte)(sample >> 8);
                }
                writer.Write(pcm, 0, count * 2);
            }
        }

        public static float[] GetSamples(ISampleProvider sampleProvider) {
            if (sampleProvider.WaveFormat.SampleRate != 44100) {
                sampleProvider = new WdlResamplingSampleProvider(sampleProvider, 44100);
            }
            List<float> samples = new List<float>();
            float[] buffer = new float[44100];
            int n;
            while ((n = sampleProvider.Read(buffer, 0, buffer.Length)) > 0) {
                samples.AddRange(buffer.Take(n));
            }
            return samples.ToArray();
        }

        public static DiscreteSignal GetSignal(ISampleProvider sampleProvider) {
            List<float> samples = new List<float>();
            float[] buffer = new float[sampleProvider.WaveFormat.SampleRate];
            int n;
            while ((n = sampleProvider.Read(buffer, 0, buffer.Length)) > 0) {
                samples.AddRange(buffer.Take(n));
            }
            return new DiscreteSignal(sampleProvider.WaveFormat.SampleRate, samples.ToArray());
        }

        public static float[] BuildPeaks(WaveStream stream, IProgress<int> progress) {
            const double peaksRate = 4000;
            float[] peaks;
            int channels = stream.WaveFormat.Channels;
            double peaksSamples = (int)((double)stream.Length / stream.WaveFormat.BlockAlign / stream.WaveFormat.SampleRate * peaksRate);
            peaks = new float[(int)(peaksSamples + 1) * channels];
            double blocksPerPixel = stream.Length / stream.WaveFormat.BlockAlign / peaksSamples;

            var sampleProvider = stream.ToSampleProvider();

            float[] buffer = new float[128 * 1024];

            int readPos = 0;
            int peaksPos = 0;
            double bufferPos = 0;
            float lmax = 0, lmin = 0, rmax = 0, rmin = 0;
            int lastProgress = 0;
            int n;
            while ((n = sampleProvider.Read(buffer, 0, buffer.Length)) != 0) {
                readPos += n;
                for (int i = 0; i < n; i += channels) {
                    lmax = Math.Max(lmax, buffer[i]);
                    lmin = Math.Min(lmin, buffer[i]);
                    if (channels > 1) {
                        rmax = Math.Max(rmax, buffer[i + 1]);
                        rmin = Math.Min(rmin, buffer[i + 1]);
                    }
                    if (i > bufferPos) {
                        lmax = -lmax; lmin = -lmin; rmax = -rmax; rmin = -rmin; // negate peaks to fipped waveform
                        peaks[peaksPos * channels] = lmax == 0 ? lmin : lmin == 0 ? lmax : (lmin + lmax) / 2;
                        peaks[peaksPos * channels + 1] = rmax == 0 ? rmin : rmin == 0 ? rmax : (rmin + rmax) / 2;
                        peaksPos++;
                        lmax = lmin = rmax = rmin = 0;
                        bufferPos += blocksPerPixel * stream.WaveFormat.Channels;
                    }
                }
                bufferPos -= n;
                int newProgress = (int)((double)readPos * sizeof(float) * 100 / stream.Length);
                if (newProgress != lastProgress) {
                    progress.Report(newProgress);
                }
            }
            return peaks;
        }

        public static void CorrectSampleScale(float[] samples) {
            float max = samples.Max();
            float scale = 1;
            if (max > Math.Pow(2, 23)) {
                scale = (float)Math.Pow(0.5, 31); // 32 bit
            } else if (max > 8) {
                scale = (float)Math.Pow(0.5, 15); // 16 bit
            }
            for (int i = 0; i < samples.Length; i++) {
                samples[i] *= scale;
            }
        }
    }
}
