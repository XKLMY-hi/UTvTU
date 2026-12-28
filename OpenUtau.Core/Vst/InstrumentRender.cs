using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Vst {
    public static class InstrumentRender {
        internal const int Rate = 44100;
        internal const int Block = 512;
        internal sealed record Request(string Path,string Uid,string? State,InstrumentNote[] Notes,
            InstrumentClock? Clock = null, int First = 0, int? End = null);
        public sealed record Report(string? State,double StartupMs,double RenderMs,double AudioSeconds,
            double BlockP95Ms,double BlockMaxMs,int LateBlocks,long AllocatedBytes,long PeakWorkingSet,float Peak);
        public sealed record Result(string Wave, Report Stats);

        public static async Task<Result> RunAsync(UInstrumentClip clip,TimeAxis axis,int origin,string directory,
                CancellationToken token,int resolution = 480) {
            var entry = VstPluginRegistry.Inst.TryGet(clip.PluginUid);
            if (entry == null || entry.Role != VstPluginRole.Instrument || entry.Type != VstPluginType.VST3)
                throw new InvalidOperationException("Missing VST3 instrument: " + clip.PluginName);
            var request = new Request(entry.Path,entry.Uid,clip.StateBase64,clip.Schedule(axis,origin,Rate),
                InstrumentClock.Capture(axis,origin,Rate,resolution));
            return await RunWorker(request,directory,token).ConfigureAwait(false);
        }

        // Offline delivery owns an isolated, deterministic snapshot. Do not borrow,
        // rewind or race a synth on the user's live transport.
        internal static async Task<LiveInstrumentSource> RenderSnapshot(LiveInstrumentPlan plan,
                CancellationToken token) {
            var entry = plan.Sound.Resolve(plan.Name);
            var request = new Request(entry.Path, entry.Uid, plan.Sound.State, plan.Notes,
                plan.Clock, plan.First, plan.End);
            var result = await RunWorker(request, Path.GetTempPath(), token).ConfigureAwait(false);
            try {
                token.ThrowIfCancellationRequested();
                using var stream = new WaveFileReader(result.Wave);
                int count = checked((plan.End - plan.First) * 2);
                if (stream.WaveFormat.SampleRate != Rate || stream.WaveFormat.Channels != 2 ||
                        stream.WaveFormat.Encoding != WaveFormatEncoding.IeeeFloat ||
                        stream.Length != (long)count * sizeof(float))
                    throw new InvalidDataException("Invalid instrument snapshot.");
                var samples = GC.AllocateUninitializedArray<float>(count);
                for (int i = 0; i < count; i += 65536) {
                    token.ThrowIfCancellationRequested();
                    stream.ReadExactly(MemoryMarshal.AsBytes(samples.AsSpan(i, Math.Min(65536, count - i))));
                }
                return new(plan, samples);
            } finally {
                File.Delete(result.Wave);
                string folder = Path.GetDirectoryName(result.Wave)!;
                if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            }
        }

        internal static async Task<Result> RunWorker(Request request,string directory,CancellationToken token) {
            token.ThrowIfCancellationRequested();
            var folder = Path.Combine(Path.GetFullPath(directory),Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            string wave = Path.Combine(folder,"instrument.wav");
            string report = Path.Combine(folder,"result.json");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"OpenUtau.exe")) {
                UseShellExecute=false, CreateNoWindow=true, WorkingDirectory=folder,
                RedirectStandardInput=true, StandardInputEncoding=new UTF8Encoding(false)
            };
            start.ArgumentList.Add("--instrument-worker");
            using var proc = new Process { StartInfo=start };
            bool keep = false;
            try {
                if (!proc.Start()) throw new IOException("Instrument worker failed to start.");
                try {
                    await JsonSerializer.SerializeAsync(proc.StandardInput.BaseStream,request,cancellationToken:timeout.Token).ConfigureAwait(false);
                    proc.StandardInput.Close();
                    await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                } finally {
                    if (!proc.HasExited) {
                        proc.Kill(entireProcessTree:true);
                        await proc.WaitForExitAsync().ConfigureAwait(false);
                    }
                }
                if (proc.ExitCode != 0 || !File.Exists(wave) || !File.Exists(report))
                    throw new InvalidOperationException($"VST3 worker exited ({proc.ExitCode}).");
                var stats = JsonSerializer.Deserialize<Report>(await File.ReadAllTextAsync(report,token).ConfigureAwait(false))
                    ?? throw new InvalidDataException("Invalid instrument response.");
                keep = true;
                return new Result(wave,stats);
            } catch (OperationCanceledException) when (!token.IsCancellationRequested) {
                throw new TimeoutException("VST3 render timed out.");
            } finally {
                File.Delete(report);
                if (!keep) {
                    File.Delete(wave);
                    if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
                }
            }
        }

        // Entry point in a dedicated STA process. No desktop initialization or project access.
        public static int WorkerMain() {
            try {
                var job = JsonSerializer.Deserialize<Request>(Console.OpenStandardInput())!;
                long length = checked((job.End ?? job.Notes.Max(n => n.End) + InstrumentTiming.TailSeconds*Rate) - job.First);
                if (job.First < 0 || length <= 0 || length > 3600L*Rate) return 2;
                var timer = Stopwatch.StartNew();
                using var instrument = new NativeInstrument(job.Path,job.Uid,Rate,Block,
                    job.State == null ? null : Convert.FromBase64String(job.State),true,job.Clock);
                var player = new InstrumentPlayer(instrument,job.Notes);
                var state = job.End.HasValue ? null : instrument.SaveState();
                int latency = instrument.LatencyFrames;
                if (latency > Rate * 10) return 2;
                var channels = new[] { new float[Block],new float[Block] };
                var outputs = new[] { new InstrumentAudioBus(channels) };
                var stereo = new float[2*Block];
                var costs = new double[(length+Block-1)/Block];
                int late = 0;
                float peak = 0;
                long allocated = 0;
                double startup = timer.Elapsed.TotalMilliseconds;
                timer.Restart();
                using (var stream = new FileStream("instrument.wav",FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
                using (var writer = new WaveFileWriter(stream,WaveFormat.CreateIeeeFloatWaveFormat(Rate,2))) {
                    for (int i = 0; i < latency; i += Block)
                        player.Process((long)job.First + i, Math.Min(Block, latency - i), default, outputs);
                    for (long pos=0;pos<length;pos+=Block) {
                        int frames = (int)Math.Min(Block,length-pos);
                        long bytes = GC.GetAllocatedBytesForCurrentThread();
                        long begin = Stopwatch.GetTimestamp();
                        player.Process(job.First + pos + latency,frames,default,outputs);
                        double ms = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
                        allocated += GC.GetAllocatedBytesForCurrentThread()-bytes;
                        costs[pos/Block] = ms;
                        if (ms > 1000d*frames/Rate) late++;
                        for (int i=0;i<frames;i++) {
                            stereo[2*i] = channels[0][i];
                            stereo[2*i+1] = channels[1][i];
                            peak = Math.Max(peak,Math.Max(Math.Abs(channels[0][i]),Math.Abs(channels[1][i])));
                        }
                        if (!float.IsFinite(peak)) return 3;
                        writer.WriteSamples(stereo,0,frames*2);
                    }
                }
                double elapsed = timer.Elapsed.TotalMilliseconds;
                Array.Sort(costs);
                var result = new Report(job.End.HasValue ? null : state == null ? job.State : Convert.ToBase64String(state),startup,elapsed,
                    length/(double)Rate,costs[(int)Math.Ceiling(costs.Length*0.95)-1],costs[^1],late,allocated,
                    Process.GetCurrentProcess().PeakWorkingSet64,peak);
                using var output = new FileStream("result.json",FileMode.CreateNew);
                JsonSerializer.Serialize(output,result);
                return 0;
            } catch (Exception) { return 1; }
        }
    }
}
