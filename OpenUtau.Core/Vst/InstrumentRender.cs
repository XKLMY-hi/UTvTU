using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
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
            InstrumentClock? Clock = null, int First = 0, int? End = null) {
            // Sent across the worker protocol. A wall-clock-sensitive instrument
            // needs both the real-time VST mode and paced process calls.
            public bool Realtime { get; init; }
            internal InstrumentEnvelope[]? VoiceFades { get; init; }
        }
        public sealed record Report(string? State,double StartupMs,double RenderMs,double AudioSeconds,
            double BlockP95Ms,double BlockMaxMs,int LateBlocks,long AllocatedBytes,long PeakWorkingSet,float Peak);
        public sealed record Result(string Wave, Report Stats);

        public static async Task<Result> RunAsync(UInstrumentClip clip,TimeAxis axis,int origin,string directory,
                CancellationToken token,int resolution = 480) {
            var entry = BuiltinInstruments.Resolve(clip.PluginUid, clip.PluginName);
            var request = new Request(entry.Path,entry.Uid,clip.StateBase64,clip.Schedule(axis,origin,Rate),
                InstrumentClock.Capture(axis,origin,Rate,resolution));
            return await RunWorker(request,directory,token).ConfigureAwait(false);
        }

        // Delivery owns an isolated synth. Do not borrow, rewind or race a
        // playing instance, even in real-time compatibility mode.
        internal static Request DeliveryRequest(LiveInstrumentPlan plan, bool realtime) {
            var entry = plan.Sound.Resolve(plan.Name);
            return new Request(entry.Path, entry.Uid, plan.Sound.State, plan.Notes,
                plan.Clock, plan.First, plan.End) {
                    VoiceFades = plan.VoiceFades,
                    Realtime = realtime && !BuiltinInstruments.Contains(entry.Uid)
                };
        }

        internal static async Task<LiveInstrumentSource> RenderSnapshot(LiveInstrumentPlan plan,
                CancellationToken token, bool realtime = false, int startFrame = 0, Action<int>? progress = null) {
            var request = DeliveryRequest(plan, realtime);
            var result = await RunWorker(request, Path.GetTempPath(), token, progress).ConfigureAwait(false);
            try {
                token.ThrowIfCancellationRequested();
                using var stream = new WaveFileReader(result.Wave);
                int count = checked((plan.End - plan.First) * 2);
                if (stream.WaveFormat.SampleRate != Rate || stream.WaveFormat.Channels != 2 ||
                        stream.WaveFormat.Encoding != WaveFormatEncoding.IeeeFloat ||
                        stream.Length != (long)count * sizeof(float))
                    throw new InvalidDataException("Invalid instrument snapshot.");
                // The worker has already run the pre-roll to feed its delay
                // lines. Only keep the frames that the mixer can consume.
                int skip = 2 * (Math.Clamp(startFrame, plan.First, plan.End) - plan.First);
                return new(plan, new InstrumentSnapshot(stream, count, skip, token));
            } finally {
                await ReleaseWorkerFiles(Path.GetDirectoryName(result.Wave)!).ConfigureAwait(false);
            }
        }

        internal static async Task<Result> RunWorker(Request request,string directory,CancellationToken token,
                Action<int>? progress = null) {
            token.ThrowIfCancellationRequested();
            var folder = Path.Combine(Path.GetFullPath(directory),Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            string wave = Path.Combine(folder,"instrument.wav");
            string report = Path.Combine(folder,"result.json");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            double budget = request.Realtime && request.End is { } end
                ? Math.Clamp(((long)end - request.First) / (double)Rate, 0, 3600) : 0;
            timeout.CancelAfter(TimeSpan.FromSeconds(300 + budget));
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"OpenUtau.exe")) {
                UseShellExecute=false, CreateNoWindow=true, WorkingDirectory=folder,
                RedirectStandardInput=true, StandardInputEncoding=new UTF8Encoding(false)
            };
            start.ArgumentList.Add("--instrument-worker");
            bool keep = false;
            try {
                if (BuiltinInstruments.Contains(request.Uid)) {
                    var local = await Task.Run(() => Render(request, wave, timeout.Token), timeout.Token)
                        .ConfigureAwait(false);
                    timeout.Token.ThrowIfCancellationRequested();
                    keep = true;
                    return new Result(wave, local);
                }
                // Dispose the process and its pipes before cleaning the working directory.
                using var proc = new Process { StartInfo=start };
                if (!proc.Start()) throw new IOException("Instrument worker failed to start.");
                var exited = proc.WaitForExitAsync();
                try {
                    await JsonSerializer.SerializeAsync(proc.StandardInput.BaseStream,request,cancellationToken:timeout.Token).ConfigureAwait(false);
                    proc.StandardInput.Close();
                    if (progress != null && request.Realtime && request.End is { } limit) {
                        // Read actual output length, never estimate progress from elapsed
                        // time. The child's private WAV is closed before it is consumed.
                        while (!exited.IsCompleted) {
                            await Task.WhenAny(exited, Task.Delay(200, timeout.Token)).ConfigureAwait(false);
                            if (exited.IsCompleted || timeout.IsCancellationRequested) break;
                            long bytes;
                            try {
                                using var handle = File.OpenHandle(wave, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                                bytes = RandomAccess.GetLength(handle);
                            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                                continue; // Loading the plug-in, or finishing the header.
                            }
                            // Do not count the WAV header or signal success until the
                            // parent's format and sample-count checks have completed.
                            long frames = (bytes - 64) / (2 * sizeof(float));
                            if (frames > 0) progress((int)Math.Min(frames, limit - request.First - 1L));
                        }
                    }
                    await exited.WaitAsync(timeout.Token).ConfigureAwait(false);
                } finally {
                    // Cancelling the wait cannot stand in for observing the worker exit.
                    if (!exited.IsCompleted) {
                        try { proc.Kill(entireProcessTree:true); }
                        catch (InvalidOperationException) when (proc.HasExited) { }
                        await exited.ConfigureAwait(false);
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
                await ReleaseWorkerFiles(folder, keep).ConfigureAwait(false);
            }
        }

        // Windows can briefly retain a sharing lock on a terminated worker's
        // current directory. Only remove the two files that we create there.
        // Never recurse into files left by a plug-in, or cancel cleanup halfway.
        internal static async Task ReleaseWorkerFiles(string folder, bool keepWave = false) {
            for (int attempt = 0; ; attempt++) {
                try {
                    File.Delete(Path.Combine(folder, "result.json"));
                    if (!keepWave) {
                        File.Delete(Path.Combine(folder, "instrument.wav"));
                        if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
                    }
                    return;
                } catch (DirectoryNotFoundException) {
                    return;
                } catch (IOException error) when (attempt < 6 && (error.HResult & 0xffff) is 32 or 33) {
                    await Task.Delay(10 << attempt).ConfigureAwait(false);
                }
            }
        }

        // Entry point in a dedicated STA process. No desktop initialization or project access.
        public static int WorkerMain() {
            try {
                var job = JsonSerializer.Deserialize<Request>(Console.OpenStandardInput())!;
                // No managed sound ever needs a plug-in process.
                if (BuiltinInstruments.Contains(job.Uid)) return 2;
                var result = Render(job, "instrument.wav", CancellationToken.None);
                using var output = new FileStream("result.json",FileMode.CreateNew);
                JsonSerializer.Serialize(output,result);
                return 0;
            } catch (Exception) { return 1; }
        }

        static Report Render(Request job, string path, CancellationToken token) {
            long length = checked((job.End ?? job.Notes.Max(n => n.End) + InstrumentTiming.TailSeconds*Rate) - job.First);
            if (job.First < 0 || length <= 0 || length > 3600L*Rate) throw new InvalidDataException("Invalid instrument length.");
            var timer = Stopwatch.StartNew();
            using var instrument = BuiltinInstruments.Contains(job.Uid) ? null : new NativeInstrument(job.Path,job.Uid,Rate,Block,
                job.State == null ? null : Convert.FromBase64String(job.State), !job.Realtime, job.Clock);
            IVstInstrumentProcessor processor = instrument is null
                ? new BuiltinSynth(job.Uid) { VoiceFades = job.VoiceFades } : instrument;
            var player = new InstrumentPlayer(processor,job.Notes);
            var state = job.End.HasValue ? null : instrument?.SaveState();
            int latency = instrument?.LatencyFrames ?? 0;
            if (latency > Rate * 10) throw new InvalidDataException("Invalid instrument latency.");
            var channels = new[] { new float[Block],new float[Block] };
            var outputs = new[] { new InstrumentAudioBus(channels) };
            var stereo = new float[2*Block];
            var costs = new double[(length+Block-1)/Block];
            int late = 0;
            float peak = 0;
            long allocated = 0;
            double startup = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite,
                    job.Realtime ? FileShare.Read : FileShare.None))
            using (var writer = new WaveFileWriter(stream,WaveFormat.CreateIeeeFloatWaveFormat(Rate,2))) {
                for (int i = 0; i < latency; i += Block)
                    player.Process((long)job.First + i, Math.Min(Block, latency - i), default, outputs);
                for (long pos=0;pos<length;pos+=Block) {
                    token.ThrowIfCancellationRequested();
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
                    if (!float.IsFinite(peak)) throw new InvalidDataException("Non-finite instrument sample.");
                    writer.WriteSamples(stereo,0,frames*2);
                    if (job.Realtime) {
                        // Target an absolute sample deadline so clock rounding and
                        // a late block do not shift every following event.
                        int wait = (int)Math.Floor((pos + frames) * 1000d / Rate - timer.Elapsed.TotalMilliseconds);
                        if (wait > 0) Thread.Sleep(wait);
                    }
                }
            }
            double elapsed = timer.Elapsed.TotalMilliseconds;
            Array.Sort(costs);
            using var current = Process.GetCurrentProcess();
            return new Report(job.End.HasValue || instrument == null ? null : state == null ? job.State : Convert.ToBase64String(state),startup,elapsed,
                length/(double)Rate,costs[(int)Math.Ceiling(costs.Length*0.95)-1],costs[^1],late,allocated,
                current.PeakWorkingSet64,peak);
        }
    }
}
