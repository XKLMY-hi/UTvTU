using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Audio;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.Classic;
using OpenUtau.Core.Export;
using OpenUtau.Core.Vst;
using Serilog;

namespace OpenUtau.Core.Render {
    public class Progress {
        readonly int total;
        int completed = 0;
        int notifiedCount = 0;
        long lastNotifyMs = 0;
        readonly object lockObj = new();
        readonly UProject project;
        readonly CancellationToken cancellation;
        long publicationVersion;

        public Progress(int total) : this(total, DocManager.Inst.Project, CancellationToken.None) { }

        internal Progress(int total, UProject project, CancellationToken cancellation) {
            this.total = total;
            this.project = project;
            this.cancellation = cancellation;
        }

        public void Complete(int n, string info) {
            int done = Interlocked.Add(ref completed, n);
            // 节流：每 50 音素或 ≥200ms 才通知一次，完成时强制——防每音素一条
            // Task 投 UI 调度器的洪泛（并行渲染后触发频率更高）
            bool notify = false;
            lock (lockObj) {
                long now = Environment.TickCount64;
                if (done - notifiedCount >= 50 || now - lastNotifyMs >= 200 || done >= total) {
                    notifiedCount = done;
                    lastNotifyMs = now;
                    notify = true;
                }
            }
            if (notify) Notify(total > 0 ? Math.Clamp(done * 100.0 / total, 0, 100) : 0, info);
        }

        public void Clear() {
            Notify(0, string.Empty);
        }

        private void Notify(double progress, string info) {
            long version = Interlocked.Increment(ref publicationVersion);
            RenderNotificationPublisher.Queue(project, cancellation,
                new ProgressBarNotification(progress, info),
                () => version == Interlocked.Read(ref publicationVersion));
        }
    }

    class RenderPartRequest {
        public UVoicePart part;
        public long revision;
        internal int publicationScheduled;
        public int trackNo;
        public RenderPhrase[] phrases;
        public WaveSource[] sources;
        public WaveMix mix;
    }

    /// <summary>
    /// 轨道效果（MixFx + VST）的接线模式——取代旧的 <c>applyMixFx:bool</c> 单开关。
    /// 语义与旧布尔值的对应：<see cref="Off"/> = false，<see cref="Snapshot"/> = true。
    /// </summary>
    public enum MixFxMode {
        /// <summary>干轨：整条效果链都不接（DJ 干声、分轨导出）。</summary>
        Off = 0,
        /// <summary>
        /// 固定快照：建链时把 <c>UTrack.MixFx</c> Clone 一次，导出结果确定、不随
        /// 导出过程中的参数改动漂移；轨道空转（无 FX / 主开关关 / 模块全透传）时
        /// 原样透传内层源。
        /// </summary>
        Snapshot = 1,
        /// <summary>
        /// 实时跟随：逐音频块读取 <c>UTrack.MixFx</c>，播放中调参一个块内可听，
        /// 不触发重渲染、不重启播放（播放 / 录制混音走这条）。
        /// </summary>
        Live = 2,
    }

    // Exists only for one playback graph. Never insert a draft into the live project, its
    // recovery log, pre-render requests, or a concurrent file export.
    internal sealed record InstrumentMixDraft(UWavePart? Previous, UWavePart Audio, InstrumentAudition? Session = null,
        bool DryTake = false);

    internal sealed record InstrumentPatchPreview(UTrack Track, InstrumentAudition Session);

    public class RenderEngine {
        InstrumentPatchPreview? PatchPreview { get; init; }
        readonly UProject project;
        readonly int startTick;
        readonly int endTick;
        readonly int trackNo;
        readonly PhraseRenderCache? cache;

        public RenderEngine(UProject project, int startTick = 0, int endTick = -1, int trackNo = -1,
                            PhraseRenderCache? cache = null) {
            this.project = project;
            this.startTick = startTick;
            this.endTick = endTick;
            this.trackNo = trackNo;
            this.cache = cache;
        }

        // for export（离线：固定快照）
        public Tuple<WaveMix, List<Fader>> RenderMixdown(TaskScheduler uiScheduler, ref CancellationTokenSource cancellation, bool wait = false) {
            return RenderMixdown(uiScheduler, ref cancellation, wait, MixFxMode.Snapshot);
        }

        // 旧布尔入口（调用点兼容）：true = 导出快照，false = 干轨（分轨/干声导出）。
        public Tuple<WaveMix, List<Fader>> RenderMixdown(TaskScheduler uiScheduler, ref CancellationTokenSource cancellation, bool wait, bool applyMixFx) =>
            RenderMixdown(uiScheduler, ref cancellation, wait, applyMixFx, default);

        public Tuple<WaveMix, List<Fader>> RenderMixdown(TaskScheduler uiScheduler, ref CancellationTokenSource cancellation, bool wait, bool applyMixFx, CancellationToken cancellationToken) {
            return RenderMixdown(uiScheduler, ref cancellation, wait, applyMixFx ? MixFxMode.Snapshot : MixFxMode.Off, cancellationToken);
        }

        /// <summary>离线混音渲染核心（导出/录制共用）。</summary>
        public Tuple<WaveMix, List<Fader>> RenderMixdown(TaskScheduler uiScheduler, ref CancellationTokenSource cancellation, bool wait, MixFxMode mode) =>
            RenderMixdown(uiScheduler, ref cancellation, wait, mode, default);

        public Tuple<WaveMix, List<Fader>> RenderMixdown(TaskScheduler uiScheduler, ref CancellationTokenSource cancellation, bool wait, MixFxMode mode, CancellationToken cancellationToken) {
            using var renderLifetime = RenderCancellationLease.Replace(ref cancellation, cancellationToken);
            var newCancellation = renderLifetime.Source;
            newCancellation.Token.ThrowIfCancellationRequested();
            var notificationToken = newCancellation.Token;
            double startMs = project.timeAxis.TickPosToMsPos(startTick);
            double endMs = endTick == -1 ? double.PositiveInfinity : project.timeAxis.TickPosToMsPos(endTick);
            var faders = new List<Fader>();
            // 注意：不再在此处 Flush 延迟销毁的 VST handle——裸 Flush 无法保证旧
            // AudioOutput 回调线程已退出（B1 竞态）。Flush 收敛到安全点：
            // StopPlayback / StartPlayback（Stop+drain 后）/ 渲染与导出段尾部。
            var requests = FilterRequests(PrepareRequests(newCancellation.Token), startMs, endMs);
            var waves = PrepareWaves(newCancellation.Token);
            var trackOutputs = BuildTrackOutputs(requests, waves, mode, faders);
            var renderOperation = renderLifetime.Acquire();
            var task = Task.Run(async () => {
                using var operation = renderOperation;
                await RenderRequestsAsync(requests, newCancellation, playing: !wait);
            });
            task.ContinueWith(task => {
                if (task.IsFaulted && !wait && !newCancellation.IsCancellationRequested &&
                    ReferenceEquals(project, DocManager.Inst.Project)) {
                    Log.Error(task.Exception.Flatten(), "Failed to render.");
                    PlaybackManager.Inst.StopPlayback();
                    var flatEx = task.Exception.Flatten();
                    var innerEx = flatEx.InnerExceptions.ToList();
                    if (innerEx.Count == 1 && innerEx[0] is MessageCustomizableException mce) {
                        RenderNotificationPublisher.Queue(project, notificationToken, new ErrorMessageNotification(mce));
                    } else if (innerEx.Any(e => e is DllNotFoundException)) {
                        RenderNotificationPublisher.Queue(project, notificationToken, new ErrorMessageNotification(
                            new MessageCustomizableException("Failed to render.", "<translate:errors.failed.render>: <translate:errors.install.cpp>", flatEx)));
                    } else {
                        RenderNotificationPublisher.Queue(project, notificationToken, new ErrorMessageNotification(
                            new MessageCustomizableException("Failed to render.", "<translate:errors.failed.render>", flatEx)));
                    }
                }
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, uiScheduler);
            if (wait) {
                task.Wait();
            }
            // Build the final mix.  All tracks (FX-wrapped or dry) sum into a single WaveMix.
            var resultMix = new WaveMix(trackOutputs);
            return Tuple.Create(resultMix, faders);
        }

        // for playback
        /// <summary>
        /// 播放渲染：同步建链（秒级内完成）→ 等批 1（播放头前方短语）渲染完成即返回
        /// masterAdapter；批 2（播放头后方）后台继续。返回 null 表示被新渲染周期取消，
        /// 调用方不得 StartPlayback。
        /// </summary>
        public Tuple<MasterAdapter, List<Fader>>? RenderProject(TaskScheduler uiScheduler, ref CancellationTokenSource cancellation) {
            return RenderProject(uiScheduler, ref cancellation, default);
        }

        public Tuple<MasterAdapter, List<Fader>>? RenderProject(TaskScheduler uiScheduler, ref CancellationTokenSource cancellation, CancellationToken cancellationToken) {
            using var renderLifetime = RenderCancellationLease.Replace(ref cancellation, cancellationToken);
            return RenderProject(renderLifetime, null);
        }

        private Tuple<MasterAdapter, List<Fader>>? RenderProject(RenderCancellationLease renderLifetime,
                Action<MessageCustomizableException>? reportMissing, InstrumentMixDraft? draft = null,
                LiveInstrumentRack? rack = null, int? loopPlayTick = null, VocalMixDraft? voice = null) {
            double startMs = project.timeAxis.TickPosToMsPos(startTick);
            double endMs = endTick == -1 ? double.PositiveInfinity : project.timeAxis.TickPosToMsPos(endTick);
            var newCancellation = renderLifetime.Source;
            newCancellation.Token.ThrowIfCancellationRequested();

            var faders = new List<Fader>();
            var requests = FilterRequests(PrepareRequests(newCancellation.Token, voice), startMs, endMs);
            var firstFrame = LiveInstrumentPlan.Frame(project.timeAxis, loopPlayTick ?? startTick);
            PlaybackLoop? loop = loopPlayTick.HasValue ? new PlaybackLoop(
                LiveInstrumentPlan.Frame(project.timeAxis, startTick), LiveInstrumentPlan.Frame(project.timeAxis, endTick), startTick) : null;
            var waves = PrepareWaves(newCancellation.Token, reportMissing: reportMissing,
                hasVoice: requests.Length > 0, draft: draft, rack: rack, loop: loop, firstFrame: firstFrame);
            // 播放：内置三件套走实时包装（逐块跟随 UTrack.MixFx），VST 链在其上。
            var trackOutputs = BuildTrackOutputs(requests, waves, MixFxMode.Live, faders, keyboard: draft == null ? rack : null);
            if (draft != null && draft.Audio.trackNo == project.tracks.Count) {
                // A new track has no effects yet. Use the same centre pan law and unity
                // gain it will have on commit without adding a track just to hear it.
                var input = new Fader(new WaveMix(waves[draft.Audio.trackNo])) { Scale = 1, Pan = 0 };
                input.SetScaleToTarget();
                trackOutputs.Add(input);
            }

            // master 峰值由 MasterAdapter.Read 统计（主推子 Scale 应用之后 = 实际输出）
            ISignalSource bus = new WaveMix(trackOutputs);
            if (loop.HasValue) bus = new LoopingSource(bus, loop.Value);
            var master = new MasterAdapter(bus) {
                // Even an empty instrument track can receive live keyboard
                // input while this graph is running. Include legacy streams.
                HasLiveInstruments = project.tracks.Any(t => t.IsInstrument) ||
                    waves.Any(group => group.Any(source => source is LiveInstrumentSource)),
            };
            master.SetPosition(firstFrame * SignalChain.AudioSettings.Channels);

            // 两批渲染：等批 1 完成即返回（播放头前方数据必在）；批 2 后台继续
            RenderPlaybackAsync(requests, newCancellation, renderLifetime).GetAwaiter().GetResult();
            if (newCancellation.IsCancellationRequested) {
                return null;
            }
            return Tuple.Create(master, faders);
        }

        /// <summary>按渲染窗口过滤短语（startMs/endMs）。</summary>
        private RenderPartRequest[] FilterRequests(RenderPartRequest[] requests, double startMs, double endMs) {
            return requests
                .Where(request => request.sources.Length > 0 && request.sources.Max(s => s.EndMs) > startMs && (double.IsPositiveInfinity(endMs) || request.sources.Min(s => s.offsetMs) < endMs))
                .ToArray();
        }

        // Wait on the render worker, outside the project lock. The audio callback only receives
        // ready sample buffers. Cancelling a consumer never cancels decoding for other consumers.
        private ILookup<int, ISignalSource> PrepareWaves(CancellationToken token,
                IReadOnlyCollection<int>? selected = null, Action<MessageCustomizableException>? reportMissing = null,
                bool hasVoice = false, InstrumentMixDraft? draft = null, LiveInstrumentRack? rack = null,
                bool validateOnly = false, PlaybackLoop? loop = null, int? firstFrame = null,
                ExportAudioOptions? delivery = null) {
            UWavePart[] parts;
            LiveInstrumentPlan[] plans;
            int start;
            lock (project) {
                var candidates = project.parts.OfType<UWavePart>();
                if (draft != null) {
                    if (draft.Audio.trackNo < 0 || draft.Audio.trackNo > project.tracks.Count ||
                        (draft.Audio.instrument == null) != draft.DryTake || project.parts.Contains(draft.Audio) ||
                        draft.DryTake && draft.Session != null ||
                        draft.Previous != null && (!project.parts.Contains(draft.Previous) ||
                            draft.Previous.trackNo != draft.Audio.trackNo || (draft.Previous.instrument == null) != draft.DryTake))
                        throw new InvalidOperationException("The instrument draft target has changed.");
                    candidates = candidates.Where(p => p != draft.Previous).Append(draft.Audio);
                }
                parts = candidates.Where(p => (trackNo == -1 || p.trackNo == trackNo) &&
                        (selected == null || selected.Contains(p.trackNo)) &&
                        (endTick == -1 || p.position < endTick) && (p.Duration <= 0 || p.End > startTick))
                    .ToArray();
                var clips = LiveInstrumentPlan.Capture(project, parts, draft?.Audio, rack?.Scores);
                if (PatchPreview is { } preview && (draft != null || rack == null ||
                        !preview.Track.IsInstrument || !project.tracks.Contains(preview.Track)))
                    throw new InvalidOperationException("The patch editor target has changed.");
                var scores = LiveInstrumentPlan.CaptureScores(project, startTick, endTick, trackNo, selected,
                    PatchPreview?.Track, rack?.Scores, delivery: delivery != null);
                if (delivery != null && scores.Length > 0 && endTick >= 0) {
                    int cut = LiveInstrumentPlan.Frame(project.timeAxis, endTick);
                    int tail = (int)Math.Ceiling(delivery.TailSeconds * LiveInstrumentPlan.Rate);
                    for (int i = 0; i < scores.Length; i++) scores[i] = scores[i].ForDelivery(cut, tail);
                }
                plans = clips.Length == 0 ? scores : scores.Length == 0 ? clips : [..clips, ..scores];
                start = firstFrame ?? LiveInstrumentPlan.Frame(project.timeAxis, startTick);
                if (loop.HasValue) {
                    for (int i = 0; i < plans.Length; i++) plans[i] = plans[i] with { Loop = loop };
                }
            }
            var ready = new List<UWavePart>(parts.Length);
            var unavailable = new List<string>();
            Exception? first = null;
            foreach (var part in parts) {
                token.ThrowIfCancellationRequested();
                if (part.IsLiveInstrument) continue;
                var error = part.WaitForSamples(token);
                if (error == null && !part.Missing && part.Samples is { Length: > 0 }) {
                    ready.Add(part);
                    continue;
                }
                error ??= new InvalidDataException("Audio is unavailable: " + part.FilePath);
                Log.Warning(error, "Cannot read clip {Name} at {Path}", part.name, part.FilePath);
                first ??= error;
                unavailable.Add(string.IsNullOrEmpty(part.FilePath) ? part.name : $"{part.name} — {part.FilePath}");
            }
            token.ThrowIfCancellationRequested();
            if (first != null) {
                var names = unavailable.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                string files = string.Join(Environment.NewLine, names.Take(8));
                if (names.Length > 8) files += Environment.NewLine + $"+{names.Length - 8}";
                var message = new MessageCustomizableException("Audio unavailable: " + files,
                    reportMissing == null ? "<translate:errors.audio.unavailable>" : "<translate:errors.audio.playback>",
                    first, showStackTrace: false, replaces: new object[] { files });
                // A live preview can keep playing the other tracks after an explicit warning.
                // Recording and file export are always strict, even when using the live chain.
                if (reportMissing == null || (ready.Count == 0 && plans.Length == 0 && !hasVoice) ||
                    draft != null && !draft.Audio.IsLiveInstrument && !ready.Contains(draft.Audio)) throw message;
                reportMissing(message);
            }
            var signals = new List<(int Track, ISignalSource Signal)>(ready.Count + plans.Length);
            if (plans.Length > 0) {
                var prepared = PrepareInstruments(plans, start, rack, draft?.Session ?? PatchPreview?.Session,
                    validateOnly, token, delivery)
                    .GetAwaiter().GetResult();
                var errors = prepared.Where(item => item.Error != null).ToArray();
                if (errors.Length > 0) {
                    var names = string.Join(Environment.NewLine, errors.Select(item => item.Plan.Name).Distinct().Take(8));
                    var message = new MessageCustomizableException("Instrument unavailable: " + names,
                        "<translate:instrument.live.unavailable>", errors[0].Error!, showStackTrace: false,
                        replaces: new object[] { names });
                    if (reportMissing == null || errors.Any(item => item.Plan.Draft) ||
                            (!hasVoice && ready.Count == 0 && prepared.All(item => item.Source == null))) throw message;
                    reportMissing(message);
                }
                foreach (var item in prepared) {
                    if (item.Source != null) signals.Add((item.Plan.TrackNo, item.Source));
                }
            }
            if (!validateOnly) {
                foreach (var part in ready) {
                    token.ThrowIfCancellationRequested();
                    signals.Add((part.trackNo, part.TrimSamples(project)));
                }
            }
            return signals.ToLookup(item => item.Track, item => item.Signal);
        }

        sealed record PreparedInstrument(LiveInstrumentPlan Plan, LiveInstrumentSource? Source, Exception? Error);

        static async Task<PreparedInstrument[]> PrepareInstruments(LiveInstrumentPlan[] plans, int start,
                LiveInstrumentRack? rack, InstrumentAudition? draft, bool validateOnly, CancellationToken token, ExportAudioOptions? delivery) {
            using var offline = new SemaphoreSlim(2);
            bool realtime = delivery?.ProcessingMode == ExportProcessingMode.Realtime;
            // Each worker reports frames for its own job. Publish one monotone
            // total, including workers still queued behind the concurrency cap.
            var report = realtime && !validateOnly ? delivery?.InstrumentProgress : null;
            long frames = report == null ? 0 : plans.Where(p => !BuiltinInstruments.Contains(p.Sound.Uid))
                .Sum(p => (long)p.End - p.First);
            long finished = 0;
            var progressGate = new object();
            if (frames > 0) report?.Invoke(0);
            async Task<PreparedInstrument> Prepare(LiveInstrumentPlan plan) {
                token.ThrowIfCancellationRequested();
                try {
                    if (validateOnly) {
                        plan.Sound.Resolve(plan.Name);
                        return new(plan, null, null);
                    }
                    LiveInstrumentSource source;
                    if (rack != null) {
                        source = await rack.PrepareAsync(plan, start, token, draft).ConfigureAwait(false);
                    } else {
                        await offline.WaitAsync(token).ConfigureAwait(false);
                        try {
                            int previous = 0;
                            void Update(int current) {
                                if (current <= previous) return;
                                lock (progressGate) {
                                    finished += current - previous;
                                    previous = current;
                                    report?.Invoke(finished / (double)frames);
                                }
                            }
                            bool measure = frames > 0 && !BuiltinInstruments.Contains(plan.Sound.Uid);
                            source = await InstrumentRender.RenderSnapshot(plan, token, realtime, start,
                                measure ? Update : null).ConfigureAwait(false);
                            if (measure) Update(plan.End - plan.First);
                        }
                        finally { offline.Release(); }
                    }
                    return new(plan, source, null);
                } catch (Exception ex) when (!token.IsCancellationRequested) {
                    Log.Warning(ex, "Instrument {Name} could not start", plan.Name);
                    return new(plan, null, ex);
                }
            }
            return await Task.WhenAll(plans.Select(Prepare)).ConfigureAwait(false);
        }

        /// <summary>
        /// 逐轨构建信号链（WaveMix → Fader → MixFxSource(内置三件套) → EffectChain(VST) → LevelTracker）。
        /// 同步操作，不含任何渲染。播放与导出共用，效果接线由 <paramref name="mode"/> 决定。
        /// </summary>
        private List<ISignalSource> BuildTrackOutputs(RenderPartRequest[] requests, ILookup<int, ISignalSource> waves,
            MixFxMode mode, List<Fader> faders,
            ExportAudioOptions? export = null, LiveInstrumentRack? keyboard = null) {
            // Every track owns its inserts. Groups and post-insert sends are mixed once below.
            // Snapshot/Live 下轨道空转（无 FX / 主开关关 / 模块全透传）原样透传。
            var trackOutputs = new List<ISignalSource>();
            var bank = export?.Buses ?? project.MixBuses;
            bool route = AudioSettings.Channels == 2 && export?.TrackVolumeAndPan != false &&
                (mode == MixFxMode.Live || bank.Buses.Count > 0);
            var inputs = route ? new List<TrackBusMix.Input>() : null;
            for (int i = 0; i < project.tracks.Count; ++i) {
                if (trackNo != -1 && trackNo != i) {
                    continue;
                }
                if (export?.TrackIndices != null && !export.TrackIndices.Contains(i)) continue;
                var track = project.tracks[i];
                ExportTrackParameters parameters = null;
                export?.TrackParameters?.TryGetValue(i, out parameters);
                var trackRequests = requests
                    .Where(req => req.trackNo == i)
                    .ToArray();
                var trackSources = trackRequests.Select(req => req.mix)
                    .OfType<ISignalSource>()
                    .ToList();
                trackSources.AddRange(waves[i]);
                if (track.IsInstrument && keyboard != null) trackSources.Add(keyboard.KeyInput(track));
                ISignalSource trackMix;
                if (export != null) {
                    int end = checked((int)Math.Round(project.timeAxis.TickPosToMsPos(export.EndTick) * AudioSettings.SampleRate / 1000)) * AudioSettings.Channels;
                    // Voice and audio inputs stop at the edge. Only the bounded
                    // synth jobs can feed their own release into the inserts.
                    var ringing = trackSources.OfType<LiveInstrumentSource>().Where(s => s.FromScore).ToList();
                    if (ringing.Count > 0) trackSources.RemoveAll(s => s is LiveInstrumentSource { FromScore: true });
                    trackMix = new ExportInputBoundary(new WaveMix(trackSources), end);
                    if (ringing.Count > 0) trackMix = new WaveMix([trackMix, ..ringing]);
                } else trackMix = new WaveMix(trackSources);

                var fader = new Fader(trackMix);
                fader.Scale = export != null ? (export.TrackVolumeAndPan ? PlaybackManager.DecibelToVolume(parameters?.Volume ?? track.Volume) : 1)
                    : PlaybackManager.DecibelToVolume(track.Muted ? -24 : track.Volume);
                fader.Pan = export?.TrackVolumeAndPan == false ? 0 : parameters?.Pan ?? (float)track.Pan;
                if (export?.TrackVolumeAndPan != false)
                    fader.SetAutomation(project, track, parameters?.Automation ?? track.Automation);
                fader.SetScaleToTarget();
                faders.Add(fader);

                // Collect VST effects — lock-free read from pre-loaded instances
                var vstEffects = new System.Collections.Generic.List<SignalChain.Effects.IEffect>();
                Vst.VstEffect[] ownedEffects = null;
                if (export?.OwnedVstEffects != null) {
                    if (export.OwnedVstEffects.TryGetValue(i, out ownedEffects)) vstEffects.AddRange(ownedEffects);
                } else if (mode != MixFxMode.Off && export?.VstEffects != false && track.VstSlots != null) {
                    var active = Vst.VstPluginManager.Inst.GetActiveEffects(track);
                    if (active.Count == 0 && track.VstSlots.Any(s => s.IsLoaded && !s.Bypassed)) {
                        // 兜底：槽位有插件但实例未加载（异步加载未触发/未完成/工程
                        // 恢复路径未走到）——渲染前同步补加载，保证 VST 生效
                        foreach (var s in track.VstSlots) {
                            if (s.IsLoaded && !s.Bypassed) {
                                Vst.VstPluginManager.Inst.LoadEffect(track, s);
                            }
                        }
                        active = Vst.VstPluginManager.Inst.GetActiveEffects(track);
                    }
                    foreach (var fx in active)
                        vstEffects.Add(fx);
                    if (export != null && active.Count != track.VstSlots.Count(s => s.IsLoaded && !s.Bypassed))
                        throw new InvalidOperationException($"A selected VST effect on track '{track.TrackName}' could not be loaded.");
                }

                // Bypass the fader entirely for dry stems, including its equal-power center pan law.
                ISignalSource trackSignal = export?.TrackVolumeAndPan == false ? trackMix : fader;
                ISignalSource trackOut;
                if (export != null && (parameters != null ? parameters.Rack != null : track.EffectRack != null)) {
                    var rack = parameters?.Rack ?? TrackEffectRack.Read(track);
                    var map = vstEffects.OfType<Vst.VstEffect>().ToDictionary(fx => fx.Slot.SlotIndex, fx => (SignalChain.Effects.IEffect)fx);
                    trackOut = TrackRackSource.Snapshot(trackSignal, rack, map, export.BuiltInEffects, export.VstEffects);
                } else {
                    trackOut = export == null ? WrapTrackFx(fader, track, mode, vstEffects.ToArray())
                        : EffectChain.Build(export.BuiltInEffects ? MixFxSource.WrapWith(trackSignal, parameters != null ? parameters.Effects : track.MixFx) : trackSignal, vstEffects.ToArray());
                }
                if (export?.OwnedVstEffects != null)
                    trackOut = new ExportTrackSource(trackOut, ownedEffects ?? Array.Empty<Vst.VstEffect>(), export.Cancellation);

                // LevelTracker wraps the FINAL per-track output (fader + FX),
                // so the mixer meter shows the actual audible signal.
                if (mode == MixFxMode.Live) {
                    var tracker = new LevelTracker(trackOut);
                    TrackLevels.Register(track.TrackNo, tracker);
                    trackOutputs.Add(tracker);
                } else {
                    // Export cannot replace playback's meter source.
                    trackOutputs.Add(trackOut);
                }
                inputs?.Add(new TrackBusMix.Input(track, trackOutputs[^1], parameters?.Routing ?? track.Routing));
            }
            if (inputs != null && inputs.Count != 0) {
                var routed = new TrackBusMix(inputs, bank, mode != MixFxMode.Off && export?.BuiltInEffects != false);
                if (mode == MixFxMode.Live) foreach (var fader in faders) fader.BusMix = routed;
                return new List<ISignalSource> { routed };
            }
            return trackOutputs;
        }

        /// <summary>
        /// 单轨效果接线（可单测的接缝）：内置三件套（EQ/压缩/混响）由
        /// <see cref="MixFxSource"/> 承载，VST 链在其上，避免同一信号被处理两遍。
        /// <see cref="MixFxMode.Off"/> 时原样返回（连 VST 也不接，= 旧 applyMixFx:false）。
        /// </summary>
        internal static ISignalSource WrapTrackFx(ISignalSource inner, UTrack track, MixFxMode mode,
                                                  SignalChain.Effects.IEffect[] vstEffects) {
            if (mode == MixFxMode.Off) {
                return inner;
            }
            if (mode == MixFxMode.Live) return new TrackRackSource(inner, track);
            if (track.EffectRack != null) {
                var map = vstEffects.OfType<Vst.VstEffect>().ToDictionary(fx => fx.Slot.SlotIndex, fx => (SignalChain.Effects.IEffect)fx);
                return TrackRackSource.Snapshot(inner, TrackEffectRack.Read(track), map);
            }
            ISignalSource fx = mode == MixFxMode.Live
                ? MixFxSource.WrapLive(inner, track)
                : MixFxSource.WrapWith(inner, track.MixFx);
            return EffectChain.Build(fx, vstEffects);
        }

        // for export
        /// <summary>Configurable export owns its chain and waits for synthesis before consuming any audio.</summary>
        public static ISignalSource RenderExport(UProject project, TaskScheduler scheduler,
            ref CancellationTokenSource cancellation, ExportAudioOptions options, CancellationToken token) {
            options.Validate();
            if (options.EndTick == -1) options = options with { EndTick = project.EndTick };
            var engine = new RenderEngine(project, options.StartTick, options.EndTick);
            using var lifetime = RenderCancellationLease.Replace(ref cancellation, token);
            token.ThrowIfCancellationRequested();
            var requests = engine.PrepareRequests(lifetime.Source.Token)
                .Where(r => options.TrackIndices == null || options.TrackIndices.Contains(r.trackNo)).ToArray();
            var waves = engine.PrepareWaves(lifetime.Source.Token, options.TrackIndices, delivery: options);
            var outputs = engine.BuildTrackOutputs(requests, waves, MixFxMode.Snapshot, new List<Fader>(), options);
            // Every delivery starts with empty time-domain state; configured jobs own their VST instances.
            foreach (var output in outputs) output.Reset();
            engine.RenderRequestsAsync(requests, lifetime.Source).GetAwaiter().GetResult();
            lifetime.Source.Token.ThrowIfCancellationRequested();
            return new WaveMix(outputs);
        }

        // Validate the whole selection before replacing the first file of a multi-stem delivery.
        internal static void ValidateExportWaves(UProject project, ExportAudioOptions options, CancellationToken token) {
            new RenderEngine(project, options.StartTick, options.EndTick).PrepareWaves(token, options.TrackIndices, validateOnly: true, delivery: options);
        }

        public List<WaveMix?> RenderTracks(TaskScheduler uiScheduler, ref CancellationTokenSource cancellation) =>
            RenderTracks(uiScheduler, ref cancellation, default);

        public List<WaveMix?> RenderTracks(TaskScheduler uiScheduler, ref CancellationTokenSource cancellation, CancellationToken cancellationToken) =>
            RenderTracks(ref cancellation, cancellationToken, null);

        private List<WaveMix?> RenderTracks(ref CancellationTokenSource cancellation, CancellationToken cancellationToken,
                IReadOnlyCollection<int>? selected) {
            using var renderLifetime = RenderCancellationLease.Replace(ref cancellation, cancellationToken);
            var newCancellation = renderLifetime.Source;
            newCancellation.Token.ThrowIfCancellationRequested();
            var trackMixes = new List<WaveMix?>();
            var requests = PrepareRequests(newCancellation.Token);
            var waves = PrepareWaves(newCancellation.Token, selected);
            // 遍历全部轨道——纯音频轨（UWavePart）/空轨也在列表中（null 或混入 wave part），
            // 此前只覆盖"有 voice part 的轨道"→ 分轨导出静默丢轨
            for (int i = 0; i < project.tracks.Count; ++i) {
                if (selected != null && !selected.Contains(i)) {
                    trackMixes.Add(null);
                    continue;
                }
                var trackRequests = requests.Where(req => req.trackNo == i).ToArray();
                newCancellation.Token.ThrowIfCancellationRequested();
                if (trackRequests.Length > 0) {
                    // RenderTracks 由后台导出任务线程调用（无 UI 上下文依赖），同步等待安全
                    RenderRequestsAsync(trackRequests, newCancellation).GetAwaiter().GetResult();
                }
                // A voice request does not replace imported audio on the same track.
                var sources = trackRequests.Select(req => req.mix).OfType<ISignalSource>().ToList();
                sources.AddRange(waves[i]);
                trackMixes.Add(sources.Count > 0 ? new WaveMix(sources) : null);
            }
            return trackMixes;
        }

        // for pre render
        public void PreRenderProject(ref CancellationTokenSource cancellation) {
            // 播放/录制中不预渲染：此前 PreRender 无条件 Exchange+Cancel 共享的
            // renderCancellation——播放中编辑/撤销会杀掉播放批 2 的渲染
            //（播放头后方短语永不渲染 → 后半段静音直到重新播放）
            if (PlaybackManager.Inst.OutputActive || PlaybackManager.Inst.PlayingMaster || PlaybackManager.Inst.IsRecording) {
                return;
            }
            using var renderLifetime = RenderCancellationLease.Replace(ref cancellation);
            var newCancellation = renderLifetime.Source;
            var renderOperation = renderLifetime.Acquire();
            var token = newCancellation.Token;
            Task.Run(async () => {
                using var operation = renderOperation;
                try {
                    await Task.Delay(200, token).ConfigureAwait(false);
                    await RenderRequestsAsync(PrepareRequests(token), newCancellation);
                } catch (Exception e) {
                    if (!newCancellation.IsCancellationRequested) {
                        Log.Error(e, "Failed to pre-render.");
                    }
                }
            });
        }

        private RenderPartRequest[] PrepareRequests(CancellationToken token = default, VocalMixDraft? voice = null) {
            RenderPartRequest[] requests;
            UVoicePart[] parts;
            lock (project) parts = project.parts.OfType<UVoicePart>()
                .Where(p => (trackNo == -1 || p.trackNo == trackNo) && project.tracks[p.trackNo].UsesSinger).ToArray();
            // This method is called by background render/export jobs. Never hold the
            // project lock while the worker posts its result back to the UI thread.
            foreach (var part in parts) {
                token.ThrowIfCancellationRequested();
                if (part == voice?.Original) continue;
                if (!part.WaitPhraseSource(TimeSpan.FromSeconds(15), token)) {
                    throw new TimeoutException("Timed out waiting for the latest expression graph phrase build.");
                }
            }
            SingerManager.Inst.ReleaseSingersNotInUse(project);
            lock (project) {
                if (voice != null && (!project.parts.Contains(voice.Original) || project.parts.Contains(voice.Preview) ||
                        voice.Original.trackNo != voice.Preview.trackNo))
                    throw new InvalidOperationException("takes.stale");
                requests = project.parts.OfType<UVoicePart>()
                    .Where(part => (trackNo == -1 || part.trackNo == trackNo) && project.tracks[part.trackNo].UsesSinger)
                    .Where(part => !Preferences.Default.SkipRenderingMutedTracks || !project.tracks[part.trackNo].Muted)
                    .Select(part => (part == voice?.Original ? voice.Preview : part).GetRenderRequest())
                    .Where(request => request != null)
                    .ToArray();
            }
            foreach (var request in requests) {
                if (endTick != -1) {
                    request.phrases = request.phrases
                        .Where(phrase => phrase.end > startTick && (endTick == -1 || phrase.position < endTick))
                        .ToArray();
                }
                request.sources = new WaveSource[request.phrases.Length];
                for (var i = 0; i < request.phrases.Length; i++) {
                    var phrase = request.phrases[i];
                    var firstPhone = phrase.phones.First();
                    var lastPhone = phrase.phones.Last();
                    var layout = phrase.renderer.Layout(phrase);
                    double posMs = layout.positionMs - layout.leadingMs;
                    double durMs = layout.estimatedLengthMs;
                    request.sources[i] = new WaveSource(posMs, durMs, 0, 1);
                }
                request.mix = new WaveMix(request.sources);
            }
            return requests;
        }

        private async Task RenderRequestsAsync(
            RenderPartRequest[] requests,
            CancellationTokenSource cancellation,
            bool playing = false) {
            if (requests.Length == 0 || cancellation.IsCancellationRequested) {
                return;
            }
            foreach (var req in requests) {
                if (req.phrases.Length > 0) {
                    RenderNotificationPublisher.Queue(project, cancellation.Token, new RebuildPhraseBlocksNotification(req.part));
                }
            }
            var tuples = requests
                .SelectMany(req => req.phrases
                    .Zip(req.sources, (phrase, source) => Tuple.Create(phrase, source, req)))
                .ToArray();
            if (playing) {
                // 播放头前方（end > startTick）的短语先渲染，保证先出声
                tuples = tuples
                    .Where(tuple => tuple.Item1.end > startTick)
                    .OrderBy(tuple => tuple.Item1.end)
                    .Concat(tuples.Where(tuple => tuple.Item1.end <= startTick))
                    .ToArray();
            }
            var progress = new Progress(tuples.Sum(t => t.Item1.phones.Length), project, cancellation.Token);
            // 短语级并行：DOP = NumRenderThreads（默认 2，渲染器线程安全未验证前保守）
            int dop = Math.Clamp(Preferences.Default.NumRenderThreads, 1, 8);
            using var sem = new SemaphoreSlim(dop);
            // 渲染合成段进入在飞计数——防止并发 Flush 释放正在被消费的 VST handle
            using (RenderGate.Enter()) {
                var tasks = tuples.Select(tuple => RenderOneAsync(tuple, cancellation, progress, sem)).ToArray();
                await Task.WhenAll(tasks);
            }
            if (!cancellation.IsCancellationRequested) {
                progress.Clear();
            }
            // 机会性 Flush：渲染段已退出计数、输出未播放时释放延迟销毁的旧 VST handle
            //（此前在 gate 作用域内调用恒被拒绝——死代码）
            if (!PlaybackManager.Inst.OutputActive) {
                Vst.VstPluginManager.Inst.TryFlushAllPendingDispose();
            }
        }

        /// <summary>
        /// 渲染单个短语：内存缓存命中则跳过合成；SetSamples/SetMix 有锁（并发安全）；
        /// 写入前检查取消，取消周期不写新周期共享的 part.mix。
        /// </summary>
        private async Task RenderOneAsync(
            Tuple<RenderPhrase, WaveSource, RenderPartRequest> tuple,
            CancellationTokenSource cancellation,
            Progress progress,
            SemaphoreSlim sem) {
            var token = cancellation.Token;
            try { await sem.WaitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            try {
                if (cancellation.IsCancellationRequested) return;
                var phrase = tuple.Item1;
                var source = tuple.Item2;
                var request = tuple.Item3;

                float[] samples = cache?.TryGet(phrase.hash) ?? null;
                if (samples == null) {
                    var task = phrase.renderer.Render(phrase, progress, request.trackNo, cancellation, true);
                    await task.ConfigureAwait(false);
                    if (cancellation.IsCancellationRequested) return;
                    samples = task.Result.samples;
                    cache?.Put(phrase.hash, samples);
                } else {
                    // 缓存命中：renderer 未运行，手动推进进度（total 含全部短语）
                    if (cancellation.IsCancellationRequested) return;
                    progress.Complete(phrase.phones.Length, "Cached");
                }
                source.SetSamples(samples);
                RenderResultPublisher.Queue(project, request, token);
                RenderNotificationPublisher.Queue(project, token, new PhraseRenderStateNotification(request.part, phrase, true));
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                // Cancellation is an expected render lifecycle outcome.
            } finally {
                sem.Release();
            }
        }

        /// <summary>
        /// 播放两批渲染：批 1（end &gt; startTick 播放头前方，按 end 升序）并行完成即返回，
        /// 调用方立即 StartPlayback；批 2（后方）fire-and-forget 后台继续
        /// （运行中的 Task 由线程池持有，不会 GC；取消由 token 传播）。
        /// 批 2 未就绪短语由既有 Waited 静音保护兜底（WaveMix 取 Max → MasterAdapter 累计）。
        /// </summary>
        private async Task RenderPlaybackAsync(RenderPartRequest[] requests, CancellationTokenSource cancellation,
            RenderCancellationLease renderLifetime) {
            if (requests.Length == 0 || cancellation.IsCancellationRequested) {
                return;
            }
            foreach (var req in requests) {
                if (req.phrases.Length > 0) {
                    RenderNotificationPublisher.Queue(project, cancellation.Token, new RebuildPhraseBlocksNotification(req.part));
                }
            }
            var allTuples = requests
                .SelectMany(req => req.phrases
                    .Zip(req.sources, (phrase, source) => Tuple.Create(phrase, source, req)))
                .ToArray();
            var tuples = allTuples
                .Where(tuple => tuple.Item1.end > startTick)
                .OrderBy(tuple => tuple.Item1.end)
                .Concat(allTuples.Where(tuple => tuple.Item1.end <= startTick))
                .ToArray();
            // 批 1 = 播放头前方 10 秒窗口内的短语——曲首播放不再等整曲渲染完才出声
            //（此前批 1 = 播放头前方全部短语，冷缓存曲首播放要等全曲）
            double startMs = project.timeAxis.TickPosToMsPos(startTick);
            int windowEndTick = project.timeAxis.MsPosToTickPos(startMs + 10000);
            int batch1Count = tuples.Count(t => t.Item1.end > startTick && t.Item1.end <= windowEndTick);
            var progress = new Progress(tuples.Sum(t => t.Item1.phones.Length), project, cancellation.Token);

            await RenderBatchAsync(tuples.Take(batch1Count).ToArray(), cancellation, progress);
            var batch2 = tuples.Skip(batch1Count).ToArray();
            if (batch2.Length == 0) {
                if (!cancellation.IsCancellationRequested) progress.Clear();
                if (!PlaybackManager.Inst.OutputActive) {
                    Vst.VstPluginManager.Inst.TryFlushAllPendingDispose();
                }
                return;
            }
            // 批 2 后台继续；完成时收尾（进度清零 + 机会性 Flush）。
            // 异常必须观察：批 2 渲染失败此前被静默吞掉（播放头后方无提示静音）
            var renderOperation = renderLifetime.Acquire();
            var token = cancellation.Token;
            _ = RenderBatchAsync(batch2, cancellation, progress).ContinueWith(t => {
                using var operation = renderOperation;
                if (t.IsFaulted && !cancellation.IsCancellationRequested) {
                    Log.Error(t.Exception.Flatten(), "Failed to render background batch.");
                    RenderNotificationPublisher.Queue(project, token, new ErrorMessageNotification(
                        new MessageCustomizableException("Failed to render.", "<translate:errors.failed.render>", t.Exception.Flatten())));
                }
                if (!cancellation.IsCancellationRequested) progress.Clear();
                if (!PlaybackManager.Inst.OutputActive) {
                    Vst.VstPluginManager.Inst.TryFlushAllPendingDispose();
                }
            }, TaskScheduler.Default);
        }

        /// <summary>并行渲染一批短语（RenderGate 计数内）。</summary>
        private async Task RenderBatchAsync(
            Tuple<RenderPhrase, WaveSource, RenderPartRequest>[] tuples,
            CancellationTokenSource cancellation,
            Progress progress) {
            if (tuples.Length == 0) return;
            using var gate = RenderGate.Enter();
            int dop = Math.Clamp(Preferences.Default.NumRenderThreads, 1, 8);
            using var sem = new SemaphoreSlim(dop);
            var tasks = tuples.Select(tuple => RenderOneAsync(tuple, cancellation, progress, sem)).ToArray();
            await Task.WhenAll(tasks);
        }

        public static void ReleaseSourceTemp() {
            VoicebankFiles.Inst.ReleaseSourceTemp();
        }

        // ─────────────────────────────────────────────────────────────────────
        // 合成层对外门面（接缝）
        //
        // 调用方（播放/导出层）只依赖这四个静态成员，不构造 RenderEngine、不持有
        // PhraseRenderCache、不知道两批播放策略与乐句缓存的存在。将来把本类整体
        // 换成上游的渲染实现（frozen slot planner + 优先级调度）时，只需保持这四
        // 个签名不变，运输/混音/导出层零改动。
        //
        // 对应约定：PlaybackManager 与 ExportSession 不得直接 new RenderEngine、
        // 不得引用 PhraseCache/PhraseRenderCache 类型（有契约测试锁定）。
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>乐句渲染缓存（进程内单例；由合成层自己持有，外部只可整体失效）。</summary>
        private static readonly PhraseRenderCache phraseCache = new PhraseRenderCache();

        /// <summary>预热全曲乐句（后台预渲染入口）。</summary>
        public static void PreRender(UProject project) {
            var engine = new RenderEngine(project);
            engine.PreRenderProject(ref preRenderCancellation);
        }

        /// <summary>协作取消进行中的后台预渲染，返回是否取消了一个活跃任务。</summary>
        public static bool CancelPreRender() =>
            RenderCancellationLease.TryRetire(ref preRenderCancellation);

        private static CancellationTokenSource preRenderCancellation = null;

        /// <summary>播放渲染：同步建链 → 等批 1 完成即返回 master。null = 被新周期取消。</summary>
        public static Tuple<MasterAdapter, List<Fader>>? RenderProject(
            UProject project, TaskScheduler uiScheduler, ref CancellationTokenSource cancellation,
            int startTick = 0, int endTick = -1, int trackNo = -1) =>
            RenderProject(project, uiScheduler, ref cancellation, default, startTick, endTick, trackNo);

        public static Tuple<MasterAdapter, List<Fader>>? RenderProject(
            UProject project, TaskScheduler uiScheduler, ref CancellationTokenSource cancellation,
            CancellationToken cancellationToken, int startTick = 0, int endTick = -1, int trackNo = -1) {
            var engine = new RenderEngine(project, startTick, endTick, trackNo, phraseCache);
            return engine.RenderProject(uiScheduler, ref cancellation, cancellationToken);
        }

        internal static Tuple<MasterAdapter, List<Fader>>? RenderPlayback(UProject project,
                RenderCancellationLease lifetime, int startTick, int endTick, int trackNo,
                Action<MessageCustomizableException> reportMissing, InstrumentMixDraft? draft = null,
                LiveInstrumentRack? rack = null, int? loopStart = null, VocalMixDraft? voice = null,
                InstrumentPatchPreview? patch = null) {
            if (loopStart < 0 || loopStart > startTick || startTick >= endTick) loopStart = null;
            // Prepare the entire selection, including clips before an initial
            // mid-loop playhead. The first device sample still starts at startTick.
            return new RenderEngine(project, loopStart ?? startTick, endTick, trackNo, phraseCache) { PatchPreview = patch }
                .RenderProject(lifetime, reportMissing, draft, rack, loopStart.HasValue ? startTick : null, voice);
        }

        /// <summary>
        /// 离线混音渲染（导出用；固定快照，导出确定）。导出干轨传 applyMixFx:false。
        /// 播放走 <see cref="RenderProject"/>（MixFxMode.Live）。
        /// </summary>
        public static Tuple<WaveMix, List<Fader>> RenderMixdown(
            UProject project, TaskScheduler uiScheduler, ref CancellationTokenSource cancellation,
            bool wait = false, bool applyMixFx = true,
            int startTick = 0, int endTick = -1, int trackNo = -1) =>
            RenderMixdown(project, uiScheduler, ref cancellation, default, wait, applyMixFx, startTick, endTick, trackNo);

        public static Tuple<WaveMix, List<Fader>> RenderMixdown(
            UProject project, TaskScheduler uiScheduler, ref CancellationTokenSource cancellation,
            CancellationToken cancellationToken,
            bool wait = false, bool applyMixFx = true,
            int startTick = 0, int endTick = -1, int trackNo = -1) {
            var engine = new RenderEngine(project, startTick, endTick, trackNo, phraseCache);
            return engine.RenderMixdown(uiScheduler, ref cancellation, wait, applyMixFx, cancellationToken);
        }

        /// <summary>逐轨混音渲染（分轨导出用）。</summary>
        public static List<WaveMix?> RenderTracks(
            UProject project, TaskScheduler uiScheduler, ref CancellationTokenSource cancellation,
            int startTick = 0, int endTick = -1) =>
            RenderTracks(project, uiScheduler, ref cancellation, default, startTick, endTick);

        public static List<WaveMix?> RenderTracks(
            UProject project, TaskScheduler uiScheduler, ref CancellationTokenSource cancellation,
            CancellationToken cancellationToken, int startTick = 0, int endTick = -1) {
            var engine = new RenderEngine(project, startTick, endTick, -1, phraseCache);
            return engine.RenderTracks(uiScheduler, ref cancellation, cancellationToken);
        }

        internal static List<WaveMix?> RenderSelectedTracks(UProject project, ref CancellationTokenSource cancellation,
                CancellationToken token, int startTick, int endTick, IReadOnlyCollection<int> selected) =>
            new RenderEngine(project, startTick, endTick, -1, phraseCache).RenderTracks(ref cancellation, token, selected);

        /// <summary>整体失效短语缓存（编辑/换工程/清缓存用）。</summary>
        public static void InvalidatePhraseCache() {
            phraseCache.Clear();
        }
    }
}
