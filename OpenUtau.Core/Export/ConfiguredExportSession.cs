using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using OpenUtau.Audio;
using OpenUtau.Core.Render;
using OpenUtau.Core.Vst;

namespace OpenUtau.Core.Export {
    public sealed record ExportDeliveryProgress(double Fraction, string Phase, string File, int FileIndex, int FileCount);
    public sealed class ConfiguredExportSession {
        readonly ExportDeliveryPlan plan;
        public ConfiguredExportSession(ExportDeliveryPlan plan) => this.plan = plan;

        public Task RunAsync(IProgress<ExportDeliveryProgress> progress, CancellationToken ct = default) =>
            DeliverAsync(progress, false, ct);

        // A set of stems has no joint loudness. Measure only a single finished mix.
        public Task<MixdownReport?> RunMeasuredAsync(IProgress<ExportDeliveryProgress> progress, CancellationToken ct = default) =>
            DeliverAsync(progress, !plan.PerTrack, ct);

        async Task<MixdownReport?> DeliverAsync(IProgress<ExportDeliveryProgress> progress, bool measure, CancellationToken ct) {
            ct.ThrowIfCancellationRequested();
            plan.ValidateTargets();
            // Capture live editor parameters once, before yielding from the start action.
            var snapshots = ExportVstSession.Capture(plan);
            var clock = plan.Project.timeAxis.Clone();
            int resolution = plan.Project.resolution;
            var bridge = VstPluginManager.Inst.Bridge;
            return await Task.Run(async () => {
                MixdownReport? result = null;
                int count = plan.PerTrack ? plan.Targets.Count : 1;
                if (count > 1) RenderEngine.ValidateExportWaves(plan.Project, plan.Audio, ct);
                for (int i = 0; i < count; i++) {
                    ct.ThrowIfCancellationRequested();
                    plan.ValidateTargets();
                    var target = plan.Targets[i];
                    var options = plan.PerTrack ? plan.Audio with { TrackIndices = Array.AsReadOnly(new[] { target.Index }) } : plan.Audio;
                    void Report(double fraction, string phase) => progress.Report(new ExportDeliveryProgress(
                        Math.Clamp((i + fraction) / count, 0, 1), phase, target.Path, i + 1, count));
                    Directory.CreateDirectory(Path.GetDirectoryName(target.Path)!);
                    Report(0, "preparing");
                    CancellationTokenSource cancellation = null!;
                    string floatPath = Path.Combine(Path.GetDirectoryName(target.Path)!, ".utvtu-render-" + Guid.NewGuid().ToString("N") + ".wav");
                    try {
                        using var effects = new ExportVstSession(snapshots, options, clock, resolution, bridge, ct);
                        bool device = options.ProcessingMode == ExportProcessingMode.Realtime && plan.NeedsDevice(options);
                        double synthShare = 0;
                        void InstrumentProgress(double fraction) {
                            synthShare = device ? .45 : .7;
                            Report(synthShare * fraction, fraction < 1 ? "instruments" : "preparing");
                        }
                        options = options with { OwnedVstEffects = effects.Effects, Cancellation = ct,
                            InstrumentProgress = InstrumentProgress };
                        double duration = plan.DurationSeconds + options.TailSeconds;
                        if (device) {
                            await PlaybackManager.Inst.RecordExport(plan.Project, floatPath, options, plan.StartSeconds, duration,
                                new InlineProgress<double>(p => Report(synthShare + p * (.9 - synthShare), "recording")), ct).ConfigureAwait(false);
                            ct.ThrowIfCancellationRequested();
                            plan.ValidateTargets();
                            using var input = new WaveFileReader(floatPath);
                            result = ExportWaveWriter.Write(target.Path, input.ToSampleProvider(), options, ct,
                                p => Report(.9 + .1 * p, "writing"), duration, measure);
                        } else {
                            using var gate = RenderGate.Enter();
                            var mix = RenderEngine.RenderExport(plan.Project, DocManager.Inst.MainScheduler, ref cancellation, options, ct);
                            plan.ValidateTargets();
                            double prepared = Math.Max(.2, synthShare);
                            Report(prepared, "writing");
                            var source = new ExportRangeProvider(mix, plan.StartSeconds, duration, options.MasterGain, ct);
                            result = ExportWaveWriter.Write(target.Path, source, options, ct, p => Report(prepared + (1 - prepared) * p, "writing"), duration, measure);
                        }
                        Report(1, "done");
                    } finally {
                        RenderCancellationLease.Retire(ref cancellation);
                        try { if (File.Exists(floatPath)) File.Delete(floatPath); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                            Serilog.Log.Warning(ex, "Could not remove export intermediate {Path}", floatPath);
                        }
                        VstPluginManager.Inst.TryFlushAllPendingDispose();
                    }
                }
                return result;
            }, ct).ConfigureAwait(false);
        }

        sealed class InlineProgress<T>(Action<T> report) : IProgress<T> {
            public void Report(T value) => report(value);
        }
    }
}
