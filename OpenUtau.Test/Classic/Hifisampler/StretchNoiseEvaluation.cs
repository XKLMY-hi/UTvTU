using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NAudio.Wave;
using Xunit;

namespace OpenUtau.Classic.Hifisampler {
    // Opt-in comparison of upstream #2630. No change to the shipping resampler.
    public class StretchNoiseEvaluation {
        [Fact]
        public void CompareStretchedHarmonics() {
            var model = Environment.GetEnvironmentVariable("UTVTU_HIFI_MODEL");
            var output = Environment.GetEnvironmentVariable("UTVTU_HIFI_OUT");
            if (string.IsNullOrEmpty(model) || string.IsNullOrEmpty(output))
                Assert.Skip("Set UTVTU_HIFI_MODEL and UTVTU_HIFI_OUT to render comparison clips.");
            string dir = Path.Combine(output,Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            const int rate = 44100;
            var input = Enumerable.Range(0,rate/2).Select(i => {
                double phase = 2 * Math.PI * 220 * i / rate;
                return (float)(0.35*Math.Sin(phase)+0.15*Math.Sin(phase*2)+0.1*Math.Sin(phase*3)+0.06*Math.Sin(phase*5));
            }).ToArray();
            var mel = new HifiMelSpectrogram(rate,2048,2048,128,40,16000,128).Compute(input,0);
            HifiMelSpectrogram.LogCompress(mel);
            var timing = new HifiNoteTiming(new HifiSamplerConfig(),mel.Length,100,0,50,-490,2000,false);
            var times = timing.SourceTimes();
            var original = timing.RenderMel(mel);
            using var session = new InferenceSession(model);
            var f0 = new DenseTensor<float>(Enumerable.Repeat(220f,times.Length).ToArray(),new[]{1,times.Length});
            var timer = new Stopwatch();
            float[]? baseline = null;
            float[]? previous = null;
            using var report = new StreamWriter(Path.Combine(dir,"stats.csv"));
            report.WriteLine("pass,noise_ms,inference_ms,mel_delta_rms,repeat_delta_rms,wav_peak,wav_rms,wav_diff_rms");
            for (int pass=0;pass<8;pass++) {
                var data = original.SelectMany(x => x).ToArray();
                var rng = new Random();
                timer.Restart();
                if (pass >= 2) {
                    for (int j=0;j<times.Length-1;j++) {
                        if (times[j+1]-times[j] > 0.5*timing.Thop) continue;
                        for (int k=0;k<128;k+=2) {
                            double x,y,s;
                            do {
                                x = 2*rng.NextDouble()-1;
                                y = 2*rng.NextDouble()-1;
                                s = x*x+y*y;
                            } while (s >= 1 || s == 0);
                            var scale = Math.Sqrt(-2*Math.Log(s)/s);
                            data[128*j+k] += (float)(x*scale)*0.1f;
                            data[128*j+k+1] += (float)(y*scale)*0.1f;
                        }
                    }
                }
                double noiseMs = timer.Elapsed.TotalMilliseconds;
                double delta = Rms(data.Zip(original.SelectMany(x=>x),(a,b)=>a-b).ToArray());
                double repeat = previous == null ? 0 : Rms(data.Zip(previous,(a,b)=>a-b).ToArray());
                if (pass > 2) Assert.True(repeat > 0);
                previous = data;
                var inputs = new[] {
                    NamedOnnxValue.CreateFromTensor("mel",new DenseTensor<float>(data,new[]{1,times.Length,128})),
                    NamedOnnxValue.CreateFromTensor("f0",f0)
                };
                timer.Restart();
                using var results = session.Run(inputs);
                var samples = results.First().AsTensor<float>().ToArray();
                double ms = timer.Elapsed.TotalMilliseconds;
                Assert.True(samples.Length > 0 && samples.All(float.IsFinite) && Rms(samples) > 0);
                baseline ??= samples;
                double difference = Rms(samples.Zip(baseline,(a,b)=>a-b).ToArray());
                report.WriteLine(FormattableString.Invariant($"{pass},{noiseMs:F4},{ms:F2},{delta:F5},{repeat:F5},{samples.Max(x=>Math.Abs(x)):F4},{Rms(samples):F5},{difference:F5}"));
                if (pass is 1 or 2) {
                    using var wav = new WaveFileWriter(Path.Combine(dir,pass==1 ? "original.wav" : "noise.wav"),
                        WaveFormat.CreateIeeeFloatWaveFormat(rate,1));
                    wav.WriteSamples(samples,0,samples.Length);
                }
            }
            static double Rms(float[] samples) => Math.Sqrt(samples.Average(x=>(double)x*x));
        }
    }
}
