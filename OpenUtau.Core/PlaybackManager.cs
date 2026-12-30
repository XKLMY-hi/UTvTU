using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using OpenUtau.Audio;
using OpenUtau.Core.Render;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.Core.Format;
using Serilog;

namespace OpenUtau.Core {
    public class SineGenerator : ISampleProvider {
        public WaveFormat WaveFormat => waveFormat;
        private WaveFormat waveFormat;

        private readonly double attackSampleCount;
        private readonly double releaseSampleCount;
        private int startSampleOffset;

        public double freq { get; set; }

        private int position;
        private int releasePosition = 0;
        private float gain = 1;

        public bool isActive { get; private set; } = true;
        public bool isPlaying { get; private set; } = true;

        public SineGenerator(double freq, float gain, int attackMs = 25, int releaseMs = 25) {
            waveFormat = SignalChain.AudioSettings.CreateIeeeFloatWaveFormat();
            this.freq = freq;
            this.gain = gain;
            position = 0;

            // Number of samples the attack & release fades take
            attackSampleCount = (attackMs / 1000.0f) * waveFormat.SampleRate;
            releaseSampleCount = (releaseMs / 1000.0f) * waveFormat.SampleRate;
        }

        public SineGenerator(double freq, float gain, int attackMs, int releaseMs, int startSampleOffset)
            : this(freq, gain, attackMs, releaseMs) {
            this.startSampleOffset = Math.Max(0, startSampleOffset);
        }

        public void SetGain(float gain) {
            this.gain = gain;
        }

        public int Read(float[] buffer, int offset, int count) {
            // Duplicate sample across two channels
            for (int i = 0; i < count / 2; i++) {
                float sample = i < startSampleOffset ? 0 : GetNextSample();
                buffer[offset + (i * 2)] += (float)sample * gain;
                buffer[offset + (i * 2) + 1] += (float)sample * gain;
            }
            startSampleOffset = Math.Max(0, startSampleOffset - count / 2);
            return count;
        }

        private float GetNextSample() {
            double delta = 2 * Math.PI * freq / waveFormat.SampleRate;
            double sample = Math.Sin(position * delta);

            // Calculate attack envelope
            sample *= Math.Clamp(position / attackSampleCount, 0, 1);

            // Calculate release envelope
            double releaseEnvelope = 1;
            if (!isActive) {
                releaseEnvelope = Math.Clamp(1.0f - ((position - releasePosition) / releaseSampleCount), 0, 1);
            }
            sample *= releaseEnvelope;

            if (releaseEnvelope < double.Epsilon) {
                // Stop sampling this generator if release is completed
                // Instance will be cleaned up later
                isPlaying = false;
            }

            position++;
            return (float)sample * gain;
        }

        // Rebuild a metronome impulse in its existing buffer when the user
        // changes a frequency or the monitor level. Preserve the preview envelope.
        internal void MixImpulse(double frequency, float level, float[] target) {
            freq = frequency;
            gain = level;
            position = releasePosition = startSampleOffset = 0;
            isActive = false;
            isPlaying = true;
            Read(target, 0, target.Length);
        }

        public void Stop() {
            if (!isActive) return;

            isActive = false;
            releasePosition = position;
        }
    }

    public class ToneGenerator : ISignalSource {
        private Dictionary<double, SineGenerator> activeFrequencies = new Dictionary<double, SineGenerator>();
        private List<SineGenerator> inactiveFrequencies = new List<SineGenerator>();
        private float gain = 0.4f;

        private readonly object _lockObj = new object();

        public ToneGenerator() {}

        public ToneGenerator(float gain) {
            this.gain = gain;
        }

        public void SetGain(float gain) {
            this.gain = gain;
            lock (_lockObj) {
                foreach (var generator in activeFrequencies.Values) {
                    generator.SetGain(gain);
                }
                foreach (var generator in inactiveFrequencies) {
                    generator.SetGain(gain);
                }
            }
        }

        public bool IsReady(int position, int count) {
            return true;
        }

        public int Mix(int position, float[] buffer, int offset, int count) {
            lock (_lockObj) {
                foreach (var freqEntry in activeFrequencies) {
                    if (freqEntry.Value.isPlaying) {
                        freqEntry.Value.Read(buffer, offset, count);
                    }
                }
                foreach (var generator in inactiveFrequencies) {
                    if (generator.isPlaying) {
                        generator.Read(buffer, offset, count);
                    }
                }
            }

            return position + count;
        }
        public void StartTone(double freq) {
            lock (_lockObj) {
                if (activeFrequencies.ContainsKey(freq)) {
                    if (activeFrequencies[freq].isActive) {
                        // Don't cut off tone to replace with the same frequency
                        // Should never happen
                        return;
                    }
                }
                activeFrequencies[freq] = new SineGenerator(freq, gain);
            }
        }

        public void StartTone(double freq, int attackMs, int releaseMs, int startSampleOffset) {
            lock (_lockObj) {
                if (activeFrequencies.ContainsKey(freq)) {
                    if (activeFrequencies[freq].isActive) {
                        return;
                    }
                }
                activeFrequencies[freq] = new SineGenerator(freq, gain, attackMs, releaseMs, startSampleOffset);
            }
        }

        public void StartTones(int startSampleOffset, params (double freq, int attackMs, int releaseMs)[] tones) {
            foreach (var tone in tones) {
                StartTone(tone.freq, tone.attackMs, tone.releaseMs, startSampleOffset);
            }
        }

        public void EndTones(params double[] freqs) {
            foreach (var freq in freqs) {
                EndTone(freq);
            }
        }

        public void EndTone(double freq) {
            lock (_lockObj) {
                if (activeFrequencies.ContainsKey(freq)) {
                    activeFrequencies[freq].Stop();
                    // Move to inactive frequencies list
                    inactiveFrequencies.Add(activeFrequencies[freq]);
                    activeFrequencies.Remove(freq);
                }
            }
            CleanupTones();
        }

        public void EndAllTones() {
            lock (_lockObj) {
                foreach (var tone in activeFrequencies.Values) {
                    tone.Stop();
                    inactiveFrequencies.Add(tone);
                }
                activeFrequencies.Clear();
            }
            CleanupTones();
        }

        private void CleanupTones() {
            lock (_lockObj) {
                inactiveFrequencies.RemoveAll(gen => !gen.isPlaying);
            }
        }
    }

    /// <summary>
    /// 节拍器叠加层：包住主混音（MasterAdapter），先混主输出，再按有效播放位置
    /// （扣除渲染等待静音）把节拍器 click 叠加进同一 buffer，返回 master 的读取数。
    /// master 耗尽（n=0）即输出自然停止——无需上游 MasterExhausted/playbackEndTick 逻辑。
    /// </summary>
    class PlaybackOverlay : ISampleProvider {
        private readonly MasterAdapter master;
        private readonly MetronomeEngine metronome;
        // 播放起点对应的全局样本位置（float 数），供节拍器换算全局时间轴毫秒
        private readonly int startOffsetSamples;
        private int position;

        public WaveFormat WaveFormat => master.WaveFormat;

        public PlaybackOverlay(MasterAdapter master, MetronomeEngine metronome, double startMs) {
            this.master = master;
            this.metronome = metronome;
            startOffsetSamples = (int)Math.Round(startMs * master.WaveFormat.SampleRate / 1000.0) * master.WaveFormat.Channels;
        }

        // The very first call into a live graph can take many buffer periods
        // to compile the filters, automation, and effect chain. Run it once on
        // the transport worker and deliver those exact samples to the device.
        // Keep the prefix before rate conversion. Input, recording, and preview
        // providers never go through this overlay.
        private float[]? prefix;
        private int consumed, available = -1;

        internal void PrepareStart() {
            int count = 128 * WaveFormat.Channels;
            if (available >= 0 || !master.ReadyForPlayback(count)) return;
            var block = new float[count];
            available = ReadMusic(block, 0, count);
            prefix = block;
        }

        public int Read(float[] buffer, int offset, int count) {
            if (prefix is not { } block) return ReadMusic(buffer, offset, count);
            int n = Math.Min(count, available - consumed);
            Array.Copy(block, consumed, buffer, offset, n);
            consumed += n;
            if (consumed == available) prefix = null;
            // Preserve a short last block, including an empty project.
            if (n == count || available < block.Length) return n;
            return n + ReadMusic(buffer, offset + n, count - n);
        }

        private int ReadMusic(float[] buffer, int offset, int count) {
            int cursor = master.Position;
            int n = master.Read(buffer, offset, count);
            // A render stall produces a silent block. Neither the cursor nor
            // pending clicks should advance until the music is available.
            if (master.IsWaiting || n == 0) return n;
            if (master.Loop is { } loop) {
                if (!metronome.Enabled) return n;
                int remaining = n;
                while (remaining > 0) {
                    int chunk = loop.Span(cursor, remaining);
                    if (cursor == loop.First * 2) metronome.Wrap(loop.FirstTick);
                    metronome.Mix(cursor, buffer, offset, chunk);
                    cursor = loop.Sample(cursor + chunk);
                    remaining -= chunk;
                    offset += chunk;
                }
                return n;
            }
            // 有效全局位置 = 起点偏移 + 已读样本数 - 渲染等待静音（等待期间播放时间冻结）
            int effective = startOffsetSamples + position;
            metronome.Mix(effective, buffer, offset, n);
            position += n;
            return n;
        }
    }

    public partial class PlaybackManager : SingletonBase<PlaybackManager>, ICmdSubscriber {
        private PlaybackManager() {
            DocManager.Inst.AddSubscriber(this);
            try {
                Directory.CreateDirectory(PathManager.Inst.CachePath);
                RenderEngine.ReleaseSourceTemp();
            } catch (Exception e) {
                Log.Error(e, "Failed to release source temp.");
            }

            toneGenerator = new ToneGenerator();
            metronomeEngine = new MetronomeEngine();
            metronomeEngine.SetEnabled(Preferences.Default.Metronome);
            editingMix = new MasterAdapter(new WaveMix([toneGenerator, LiveInstruments.KeyInput(null)]));
        }

        public readonly ToneGenerator toneGenerator;
        private readonly MetronomeEngine metronomeEngine;
        // 短语渲染缓存由合成层（RenderEngine）自己持有——播放层只通过静态门面触发
        // 整体失效（RenderEngine.InvalidatePhraseCache），不再持有合成内部状态。
        List<Fader> faders;
        MasterAdapter? masterMix;
        MasterAdapter editingMix;
        
        double startMs;
        public int StartTick => DocManager.Inst.Project.timeAxis.MsPosToTickPos(startMs);
        CancellationTokenSource renderCancellation;
        // 播放渲染周期号：旧周期完成时校验是否已被更新请求取代（TOCTOU 防护）
        int renderEpoch;

        // Loop playback state
        private int loopStartTick = 0;
        private int loopEndTick = -1;

        public Audio.IAudioOutput AudioOutput { get; set; } = new Audio.DummyAudioOutput();
        public bool OutputActive => AudioOutput.PlaybackState == PlaybackState.Playing;
        public bool StartingToPlay { get; private set; }
        public bool PlayingMaster { get; private set; }
        public bool Metronome {
            get => metronomeEngine.Enabled;
            set {
                if (metronomeEngine.Enabled == value) {
                    return;
                }
                Preferences.Default.Metronome = value;
                Preferences.Save();
                metronomeEngine.SetEnabled(
                    value,
                    PlayingMaster ? DocManager.Inst.Project.timeAxis : null,
                    PlayingMaster ? DocManager.Inst.playPosTick : -1);
            }
        }

        // 当前 Init 的 provider 包装层——Stop 后靠它确认音频回调线程已退出在飞 Read（B1 竞态屏障）
        private Audio.CallbackTrackedSampleProvider? trackedProvider;
        private volatile bool editingOutput;

        /// <summary>统一换源入口：包装 provider 供 drain 追踪。</summary>
        private void InitOutput(ISampleProvider provider, CancellationToken token = default) {
            editingOutput = ReferenceEquals(provider, editingMix);
            if (editingOutput == false && !PlayingMaster) LiveInstruments.EndKeys();
            var tracked = new Audio.CallbackTrackedSampleProvider(provider);
            trackedProvider = tracked;
            tracked.PreparePlayback(token);
            token.ThrowIfCancellationRequested();
            AudioOutput.Init(tracked);
        }

        /// <summary>
        /// 阻塞直到音频回调线程退出在飞 Read（须在 AudioOutput.Stop() 之后调用）。
        /// Stop 后设备不再拉取新数据，在飞的 Read 会在毫秒级完成退出；
        /// 超时保护（回调卡死时不阻塞 UI），超时记日志继续。
        /// </summary>
        private void WaitForCallbackDrain() {
            var provider = trackedProvider;
            if (provider == null) return;
            var sw = new System.Diagnostics.Stopwatch();
            sw.Start();
            var spin = new System.Threading.SpinWait();
            while (provider.InCallback) {
                if (sw.ElapsedMilliseconds > 2000) {
                    Log.Warning("WaitForCallbackDrain timed out — audio callback stuck in Read.");
                    return;
                }
                spin.SpinOnce();
            }
        }

        // The open document owns both the level and mute. A new project must
        // never inherit the output state of the preceding session.
        public double ExportMasterGain => DocManager.Inst.Project.Master.Gain;
        public bool MasterMuted => DocManager.Inst.Project.Master.Muted;

        /// <summary>主输出峰值 dB（-60..0，主推子后实际输出），混音台主电平表用。</summary>
        public float ReadMasterLevelDb() {
            return masterMix?.ReadAndResetPeakDb() ?? -60f;
        }

        // A mixer drag may audition a graph without publishing intermediate
        // project states or adding a command per mouse move. Null restores it.
        public void PreviewMixRouting(SetMixRoutingCommand? preview = null) {
            var current = faders;
            var project = DocManager.Inst.Project;
            if (current is { Count: > 0 } && (preview == null || ReferenceEquals(preview.Project, project)))
                current[0].BusMix?.Reconfigure(preview?.After ?? project.MixBuses, preview);
        }

        public ProgramLevels MasterLevels => masterMix?.Levels ?? default;

        public (float Left, float Right) ReadMasterChannels() =>
            masterMix?.ReadAndResetChannels() ?? (-60f, -60f);

        public (float Left, float Right) ReadBusChannels(Guid bus) {
            var current = faders;
            return current is { Count: > 0 } ? current[0].BusMix?.ReadAndResetChannels(bus) ?? (-60f, -60f) : (-60f, -60f);
        }

        public float ReadBusLevelDb(Guid bus) {
            var current = faders;
            return current is { Count: > 0 } ? current[0].BusMix?.ReadAndResetPeakDb(bus) ?? -60f : -60f;
        }

        public void PlayTestSound() {
            masterMix = null;
            PlayingMaster = false;
            AudioOutput.Stop();
            InitOutput(new SignalGenerator(SignalChain.AudioSettings.SampleRate, 1).Take(TimeSpan.FromSeconds(1)));
            AudioOutput.Play();
        }

        public void PlayMetronomeClick() {
            masterMix = null;
            PlayingMaster = false;
            toneGenerator.EndAllTones();
            AudioOutput.Stop();
            InitOutput(new MixingSampleProvider(new ISampleProvider[] {
                CreateMetronomePreviewTone(Preferences.Default.MetronomeHighFrequency, TimeSpan.Zero),
                CreateMetronomePreviewTone(Preferences.Default.MetronomeLowFrequency, TimeSpan.FromMilliseconds(300)),
            }) {
                ReadFully = true,
            });
            AudioOutput.Play();
        }

        private static ISampleProvider CreateMetronomePreviewTone(double frequency, TimeSpan delay) {
            return new OffsetSampleProvider(new SineGenerator(frequency, GetMetronomePreviewGain(), 5, 80)) {
                DelayBy = delay,
                Take = TimeSpan.FromMilliseconds(120),
            };
        }

        private static float GetMetronomePreviewGain() {
            return MathF.Sqrt(Math.Clamp(Preferences.Default.MetronomeVolume / 100f, 0f, 1f));
        }

        public static float GetMetronomeGain() {
            return GetMetronomePreviewGain();
        }

        /// <summary>
        /// Windows 自带钢琴音源（MIDI 合成器 GM 钢琴）——可用时优先；无 MIDI 设备
        /// 时回退默认正弦波（ToneGenerator）。
        /// </summary>
        private readonly MidiTonePlayer _midiTone = new();

        public void PlayTone(double freq) {
            if (_midiTone.IsAvailable) {
                // MIDI 路径独立发声，无需 editingMix 音频链
                _midiTone.PlayTone(FreqToNote(freq));
                return;
            }
            toneGenerator.StartTone(freq);

            // If nothing is playing, start editing mix
            if (!OutputActive) {
                AudioOutput.Stop();
                InitOutput(editingMix);
                AudioOutput.Play();
            }
        }

        public void EndTone(double freq) {
            if (_midiTone.IsAvailable) {
                _midiTone.EndTone(FreqToNote(freq));
                return;
            }
            toneGenerator.EndTone(freq);
        }

        public void EndAllTones() {
            LiveInstruments.EndKeys();
            if (_midiTone.IsAvailable) {
                _midiTone.EndAllTones();
                return;
            }
            toneGenerator.EndAllTones();
        }

        static int FreqToNote(double freq) {
            // MIDI note = 69 + 12*log2(freq/440)
            return (int)Math.Clamp(Math.Round(69 + 12 * Math.Log2(freq / 440.0)), 0, 127);
        }

        public void PlayFile(string file) {
            masterMix = null;
            if (AudioOutput.PlaybackState == PlaybackState.Playing) {
                AudioOutput.Stop();
            }
            try{
                var playSound = Wave.OpenFile(file);
                InitOutput(playSound.ToSampleProvider());
            } catch (Exception ex) {
                Log.Error(ex, $"Failed to load sample {file}.");
                return;
            }
            AudioOutput.Play();
        }

        // ── 独立试听通道（NAudio WaveOutEvent，不影响主 AudioOutput/工程播放）──

#if WINDOWS
        private WaveOutEvent? previewOutput;
#endif
        private string? previewPath;
        /// <summary>当前试听文件（null = 无试听）。</summary>
        public string? PreviewPath => previewPath;
        /// <summary>试听状态变化（开始/停止/播完）——参数为当前试听文件或 null。</summary>
        public event Action<string?>? PreviewChanged;

        public void PlayPreview(string file) {
#if WINDOWS
            StopPreview();
            try {
                var playSound = Wave.OpenFile(file);
                var output = new WaveOutEvent();
                output.Init(playSound);
                output.PlaybackStopped += (_, _) => {
                    if (ReferenceEquals(previewOutput, output)) {
                        previewOutput = null;
                        previewPath = null;
                        PreviewChanged?.Invoke(null);
                    }
                    output.Dispose();
                };
                previewOutput = output;
                previewPath = file;
                output.Play();
                PreviewChanged?.Invoke(previewPath);
            } catch (Exception ex) {
                Log.Error(ex, $"Failed to play preview {file}.");
                StopPreview();
            }
#else
            DocManager.Inst.ExecuteCmd(new ErrorMessageNotification("Independent sample preview is currently available only on Windows."));
#endif
        }

        public void StopPreview() {
#if WINDOWS
            if (previewOutput is { } output) {
                previewOutput = null;
                previewPath = null;
                output.Stop();
                output.Dispose();
                PreviewChanged?.Invoke(null);
            }
#endif
        }

        public void PlayOrPause(int tick = -1, int endTick = -1, int trackNo = -1) {
            // 导出录制中：禁止播放操作（防止打断录制通道/双渲染并发）
            if (IsRecording) return;
            if (PlayingMaster) {
                PausePlayback();
            } else {
                int rangeStart = DocManager.Inst.rangeStartTick;
                int rangeEnd = DocManager.Inst.rangeEndTick;
                if (rangeEnd > rangeStart) {
                    int playPos = DocManager.Inst.playPosTick;
                    loopStartTick = rangeStart;
                    loopEndTick = rangeEnd;
                    Play(
                        DocManager.Inst.Project,
                        tick: tick == -1 ? ((playPos >= rangeStart && playPos < rangeEnd) ? playPos : rangeStart) : tick,
                        endTick: endTick == -1 ? rangeEnd : endTick,
                        trackNo: trackNo);
                } else {
                    loopEndTick = -1;
                    Play(
                        DocManager.Inst.Project,
                        tick: tick == -1 ? DocManager.Inst.playPosTick : tick,
                        endTick: endTick,
                        trackNo: trackNo);
                }
            }
        }

        public void Play(UProject project, int tick, int endTick = -1, int trackNo = -1) {
            if (IsRecording) return;
            LiveInstruments.EndKeys();
            if (AudioOutput.PlaybackState == PlaybackState.Paused) {
                PlayingMaster = true;
                metronomeEngine.StartPlayback(project.timeAxis, DocManager.Inst.playPosTick);
                AudioOutput.Play();
                return;
            }
            AudioOutput.Stop();
            StartingToPlay = true;
            PlayingMaster = true;
            // Publish the starting state before a warm-cache render can finish on its worker.
            playingEnd = endTick;
            playingTrack = trackNo;
            Render(project, tick, endTick, trackNo);
        }

        public void StopPlayback() {
            LiveInstruments.EndKeys();
            Interlocked.Increment(ref renderEpoch);
            RenderCancellationLease.Retire(ref renderCancellation);
            AudioOutput.Stop();
            // 旧回调线程退出后才允许释放其引用的资源（VST 延迟销毁的 Flush 安全点之一）
            WaitForCallbackDrain();
            masterMix?.EndMetering();
            // 频谱总线清零（drain 后安全——无在飞 AddSamples）
            SignalChain.SpectrumBus.Inst.Reset();
            PlayingMaster = false;
            StartingToPlay = false;
            metronomeEngine.Stop();
            loopEndTick = -1;
            TrackLevels.Clear();
            // 失效旧渲染的 faders 引用（OnNext 已有 null 检查——seek/停止后音量/声像通知不再写入过期链）
            faders = null;
            // 安全点：输出已停 + 回调已 drain，可释放延迟销毁的 VST handle
            Vst.VstPluginManager.Inst.TryFlushAllPendingDispose();
            // A pass deferred while playback was active/paused has nothing to protect any more.
            RunDeferredPreRender();
        }

        public void PausePlayback() {
            LiveInstruments.EndKeys();
            if (StartingToPlay) {
                StopPlayback();
                return;
            }
            AudioOutput.Pause();
            // 暂停期间回调已停——清频谱，避免恢复时显示旧帧
            SignalChain.SpectrumBus.Inst.Reset();
            PlayingMaster = false;
            metronomeEngine.Stop();
            loopEndTick = -1;
        }

        private void StartPlayback(double startMs, MasterAdapter masterAdapter, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            toneGenerator.EndAllTones();

            AudioOutput.Stop();
            // 换源前确认旧回调线程已退出（B1 竞态屏障——旧链上的 VST handle 可安全延迟销毁）
            WaitForCallbackDrain();
            // 频谱总线清零（seek/循环重渲染——清掉旧链残块，避免新播放头显示上一渲染的频谱）
            SignalChain.SpectrumBus.Inst.Reset();
            // 安全点：换源完成、新链 Init 前，释放旧链延迟销毁的 VST handle
            Vst.VstPluginManager.Inst.TryFlushAllPendingDispose();
            token.ThrowIfCancellationRequested();
            this.startMs = startMs;
            metronomeEngine.StartPlayback(DocManager.Inst.Project.timeAxis, StartTick);
            Log.Information($"StartPlayback at {TimeSpan.FromMilliseconds(startMs)}");
            masterAdapter.BeginMetering();
            masterAdapter.Scale = ExportMasterGain;
            masterMix = masterAdapter;
            InitOutput(new PlaybackOverlay(masterAdapter, metronomeEngine, startMs), token);
            // A stop or a newer seek can retire us during the first mix or device setup.
            token.ThrowIfCancellationRequested();
            AudioOutput.Play();
        }

        private void Render(UProject project, int tick, int endTick, int trackNo) {
            // Own the request before queuing it. A stop or another play can then cancel a
            // pending decode even if this worker has not started yet.
            int myEpoch = Interlocked.Increment(ref renderEpoch);
            var lifetime = RenderCancellationLease.Replace(ref renderCancellation);
            int? loop = loopEndTick == endTick && loopEndTick > loopStartTick ? loopStartTick : null;
            Task.Run(() => {
                using var operation = lifetime;
                var token = lifetime.Source.Token;
                try {
                    if (token.IsCancellationRequested || myEpoch != Volatile.Read(ref renderEpoch)) return;
                    var result = RenderEngine.RenderPlayback(project, lifetime, tick, endTick, trackNo,
                        error => RenderNotificationPublisher.Queue(project, token, new ErrorMessageNotification(error)),
                        rack: LiveInstruments, loopStart: loop);
                    if (result == null) {
                        // 被新渲染周期取消——不启动旧链（C-3 两批策略的取消保护）
                        return;
                    }
                    // 周期校验：本周期开始后有更新的播放请求（周期号前进）→ 不启动旧链
                    if (myEpoch != Volatile.Read(ref renderEpoch)) {
                        return;
                    }
                    faders = result.Item2;
                    // 顺序修正（上游 e34dbb43）：先切输出、后落 StartingToPlay——反序会让
                    // "首次播放瞬间被判已停止"（UI 立刻回落停止态，表现为按下播放立即停）。
                    StartPlayback(project.timeAxis.TickPosToMsPos(tick), result.Item1, token);
                    if (myEpoch == Volatile.Read(ref renderEpoch)) StartingToPlay = false;
                } catch (Exception e) {
                    if (token.IsCancellationRequested || myEpoch != Volatile.Read(ref renderEpoch)) return;
                    Log.Error(e, "Failed to render.");
                    StopPlayback();
                    var customEx = e as MessageCustomizableException ??
                        new MessageCustomizableException("Failed to render.", "<translate:errors.failed.render>", e);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                }
            });
        }

        public void UpdatePlayPos() => UpdatePlayPos(true);

        public void UpdatePlayPos(bool publish = true) {
            if (!PlayingMaster || StartingToPlay || AudioOutput == null ||
                !AudioOutput.TryGetPlaybackPosition(out var state, out var position)) return;
            var master = masterMix;
            if (state == PlaybackState.Playing && master != null) {
                // 硬件位置（字节）→ float 采样数 → 扣除等待静音（帧数）→ ms（格式显式化）
                double ms = (position / sizeof(float) - master.Waited / master.WaveFormat.Channels)
                    * 1000.0 / master.WaveFormat.SampleRate;
                double absoluteMs = startMs + ms;
                if (master.Loop is { } loop) {
                    int rate = master.WaveFormat.SampleRate;
                    long frame = (long)(startMs * rate / 1000) + (long)Math.Round(ms * rate / 1000);
                    absoluteMs = loop.MapFrame(frame) * 1000d / rate;
                }
                int tick = DocManager.Inst.Project.timeAxis.MsPosToTickPos(absoluteMs);
                if (!master.Loop.HasValue && loopEndTick > 0 && tick >= loopEndTick) {
                    // Loop back to range start
                    Play(DocManager.Inst.Project, tick: loopStartTick, endTick: loopEndTick);
                    return;
                }
                // Keep loop/transport timing alive while minimized, without scheduling hidden
                // editor redraws. The first visible tick publishes the current device position.
                if (publish && ReferenceEquals(master, masterMix))
                    DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(tick, master.IsWaiting));
            } else if (state == PlaybackState.Stopped) {
                // Playback stopped (e.g. silence at end). Check if we should loop.
                if (loopEndTick > 0) {
                    Play(DocManager.Inst.Project, tick: loopStartTick, endTick: loopEndTick);
                    return;
                }
            }
        }

        public static float DecibelToVolume(double db) {
            return ChannelFader.LinearGain(db);
        }

        // Exporting mixdown
        public async Task RenderMixdown(UProject project, string exportPath) {
            try {
                var options = new Export.ExportAudioOptions {
                    Format = Export.ExportWaveFormat.Float32,
                    SampleRate = SignalChain.AudioSettings.SampleRate,
                    MasterGain = project.Master.Gain,
                };
                var plan = new Export.ExportDeliveryPlan(project, exportPath, false, options, project.tracks);
                await new Export.ConfiguredExportSession(plan).RunAsync(new Progress<Export.ExportDeliveryProgress>());
            } catch (IOException ioe) {
                var customEx = new MessageCustomizableException($"Failed to export {exportPath}.", $"<translate:errors.failed.export>: {exportPath}", ioe);
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
            } catch (Exception e) {
                // 渲染取消/无设备/路径不可写等——async void 菜单入口无捕获，这里必须转用户可见错误
                var customEx = new MessageCustomizableException("Failed to render.", $"<translate:errors.failed.render>: {exportPath}", e);
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
            }
        }

        /// <summary>混音导出或麦克风录音占用传输时，禁止其他播放操作。</summary>
        int recordingSession;
        public bool IsRecording => Volatile.Read(ref recordingSession) != 0;

        /// <summary>
        /// 录制式混音导出：导出期间**直接禁用前台音频管线**（主 AudioOutput 临时换
        /// Dummy——彻底无声，任何播放操作都无声），录制用独立 WasapiOut 通道驱动
        /// 信号链（与预览完全同路径的 VST 激活时序）——RecordingAdapter 分流写文件。
        /// 独立通道转 PCM16（设备格式匹配，避免 float 播放破音）+ silentOutput 静音
        /// （双保险前台无声）；文件为 float 32bit WAV，与预览一致（含 VST 效果）。
        /// </summary>
        public Task RecordMixdown(UProject project, string exportPath, int startTick = 0, int endTick = -1,
                                  IProgress<double>? progress = null, CancellationToken ct = default) {
            // 同步置位（Task.Run 调度窗口内 PlayOrPause 可能放行一次播放渲染互踩）
            if (ct.IsCancellationRequested) return Task.FromCanceled(ct);
#if WINDOWS
            if (Interlocked.CompareExchange(ref recordingSession, 1, 0) != 0) {
                return Task.FromException(new InvalidOperationException("An export recording is already running."));
            }
            var task = Task.Run(() => {
                var savedOutput = AudioOutput;
                CancellationTokenSource recordingCancellation = null;
                try {
                    ct.ThrowIfCancellationRequested();
                    StopPlayback();
                    // ── 直接禁用前台音频管线：主输出换 Dummy（彻底静音） ──
                    AudioOutput = new Audio.DummyAudioOutput();

                    if (ct.IsCancellationRequested) {
                        throw new OperationCanceledException(ct);
                    }
                    var result = RenderEngine.RenderProject(
                        project, DocManager.Inst.MainScheduler, ref recordingCancellation, ct,
                        startTick: startTick, endTick: endTick);
                    if (result == null) {
                        throw new OperationCanceledException(ct);
                    }
                    if (ct.IsCancellationRequested) {
                        // 渲染阶段取消（等批 1 完成才返回）——不写文件
                        throw new OperationCanceledException(ct);
                    }
                    faders = result.Item2;
                    StartingToPlay = false;
                    var master = result.Item1;
                    master.Scale = project.Master.Gain;

                    // 录制时长（endTick=-1 → 全曲）
                    int realEnd = endTick == -1 ? project.EndTick : endTick;
                    double startMs = project.timeAxis.TickPosToMsPos(startTick);
                    double endMs = project.timeAxis.TickPosToMsPos(realEnd);
                    double totalMs = Math.Max(0, endMs - startMs);

                    AtomicFile.Write(exportPath, temporaryPath => {
                        using var writer = new WaveFileWriter(File.Create(temporaryPath), master.WaveFormat);
                        // 静音输出（双保险）——设备播放静音，用户听不到
                        var recorder = new SignalChain.RecordingAdapter(master, writer, silentOutput: true);
                        // 独立音频线路：PCM16 转换（设备格式匹配，杜绝 float 破音）+ WasapiOut
                        using var output = new NAudio.Wave.WasapiOut(NAudio.CoreAudioApi.AudioClientShareMode.Shared, 100);
                        output.Init(new NAudio.Wave.SampleProviders.SampleToWaveProvider16(recorder));
                        output.Play();

                        // 录制消费段进入在飞计数——Flush 不得释放正在被录制回调消费的 VST handle
                        //（TryFlush 另有 IsRecording 条件，双保险）
                        bool cancelled = false;
                        using (RenderGate.Enter()) {
                            // 等待录制完成（时长或取消）
                            var sw = System.Diagnostics.Stopwatch.StartNew();
                            while (sw.ElapsedMilliseconds < totalMs && !ct.IsCancellationRequested) {
                                Thread.Sleep(50);
                                if (progress != null) {
                                    progress.Report(Math.Min(1.0, sw.ElapsedMilliseconds / totalMs));
                                }
                            }
                            cancelled = ct.IsCancellationRequested;
                        }
                        output.Stop();
                        if (cancelled) {
                            throw new OperationCanceledException(ct);
                        }
                        ct.ThrowIfCancellationRequested();
                    });
                    progress?.Report(1.0);
                } finally {
                    AudioOutput = savedOutput;
                    // 失效导出链的 faders 引用（防 Volume/Pan 通知写入死链）
                    faders = null;
                    RenderCancellationLease.Retire(ref recordingCancellation);
                    Volatile.Write(ref recordingSession, 0);
                }
            }); // Always execute cleanup, even when cancellation wins before scheduling.
            return task;
#else
            return Task.FromException(new PlatformNotSupportedException("Real-time export is currently available only on Windows. Use offline export on Linux."));
#endif
        }

        /// <summary>Device-paced VST delivery, with a finite sample count and an independent export chain.</summary>
        public Task RecordExport(UProject project, string floatPath, Export.ExportAudioOptions options,
            double startSeconds, double durationSeconds, IProgress<double>? progress, CancellationToken ct) {
            options.Validate();
            if (ct.IsCancellationRequested) return Task.FromCanceled(ct);
#if WINDOWS
            if (Interlocked.CompareExchange(ref recordingSession, 1, 0) != 0)
                return Task.FromException(new InvalidOperationException("An export recording is already running."));
            return Task.Run(() => {
                var savedOutput = AudioOutput;
                CancellationTokenSource cancellation = null;
                try {
                    ct.ThrowIfCancellationRequested();
                    StopPlayback();
                    AudioOutput = new Audio.DummyAudioOutput();
                    using var gate = RenderGate.Enter();
                    var mix = RenderEngine.RenderExport(project, DocManager.Inst.MainScheduler, ref cancellation, options, ct);
                    var source = new Export.ExportRangeProvider(mix, startSeconds, durationSeconds, options.MasterGain, ct);
                    progress?.Report(.1);
                    AtomicFile.Write(floatPath, temporary => {
                        using var writer = new WaveFileWriter(temporary, source.WaveFormat);
                        var recorder = new RecordingAdapter(source, writer, silentOutput: true);
                        using var finished = new ManualResetEventSlim();
                        Exception failure = null;
                        using var output = new WasapiOut(NAudio.CoreAudioApi.AudioClientShareMode.Shared, 100);
                        output.PlaybackStopped += (_, args) => { failure = args.Exception; finished.Set(); };
                        output.Init(new SampleToWaveProvider16(recorder));
                        output.Play();
                        try {
                            long previous = 0;
                            var stalled = System.Diagnostics.Stopwatch.StartNew();
                            while (!finished.Wait(50)) {
                                ct.ThrowIfCancellationRequested();
                                long written = recorder.SamplesWritten;
                                if (written != previous) { previous = written; stalled.Restart(); }
                                if (stalled.Elapsed.TotalSeconds > 30) throw new IOException("The export audio device stopped delivering samples.");
                                progress?.Report(.1 + .8 * written / source.TotalSamples);
                            }
                            ct.ThrowIfCancellationRequested();
                            if (failure != null) throw new IOException("The export audio device failed.", failure);
                            if (recorder.SamplesWritten != source.TotalSamples)
                                throw new IOException("The export audio device ended before the delivery was complete.");
                        } finally { output.Stop(); }
                    });
                    progress?.Report(1);
                } finally {
                    AudioOutput = savedOutput;
                    RenderCancellationLease.Retire(ref cancellation);
                    Volatile.Write(ref recordingSession, 0);
                }
            });
#else
            return Task.FromException(new PlatformNotSupportedException("Real-time export is currently available only on Windows. Use offline export on Linux."));
#endif
        }

        // Exporting each tracks
        public async Task RenderToFiles(UProject project, string exportPath) {
            var session = new Export.ExportSession(project, exportPath,
                new Export.ExportSession.Options { PerTrack = true, ApplyMixFx = false });
            await RunExportSession(session, exportPath);
        }

        /// <summary>分轨导出（干轨，无 VST——与播放路径无关，离线安全）。</summary>
        private async Task RunExportSession(Export.ExportSession session, string exportPath) {
            await Task.Run(() => {
                string file = "";
                try {
                    session.RunAsync(new Progress<Export.ExportSession.ProgressInfo>(info => {
                        string msg = info.Percent >= 1
                            ? $"Exported to {info.CurrentFile}."
                            : $"Exporting to {info.CurrentFile}.";
                        DocManager.Inst.ExecuteCmd(new ProgressBarNotification(info.Percent * 100, msg));
                    })).GetAwaiter().GetResult();
                    file = exportPath;
                    // 安全点：导出消费段已退出
                    Vst.VstPluginManager.Inst.TryFlushAllPendingDispose();
                } catch (IOException ioe) {
                    var customEx = new MessageCustomizableException($"Failed to export {file}.", $"<translate:errors.failed.export>: {file}", ioe);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                    DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Failed to export {file}."));
                } catch (Exception e) {
                    var customEx = e as MessageCustomizableException ??
                        new MessageCustomizableException("Failed to render.", "<translate:errors.failed.render>", e);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                    DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Failed to render."));
                }
            });
        }

        // Interactive ONNX edits share the render lane's session (and DirectML) lock, so a
        // pre-render pass in flight makes them wait one audio phrase render per phrase.
        readonly object preRenderGate = new object();
        int preRenderHolders;
        bool preRenderDeferred;

        /// <summary>
        /// Keeps the background pre-render off the ONNX locks until the token is disposed:
        /// the pass in flight is cancelled and a fresh one is scheduled on release.
        /// </summary>
        public IDisposable HoldPreRender() {
            lock (preRenderGate) {
                preRenderHolders++;
                if (!PlayingMaster && !OutputActive && !IsRecording && RenderEngine.CancelPreRender()) {
                    preRenderDeferred = true;
                }
            }
            return new PreRenderHold(this);
        }

        void ReleasePreRender() {
            lock (preRenderGate) {
                if (preRenderHolders > 0) {
                    preRenderHolders--;
                }
            }
            RunDeferredPreRender();
        }

        void RunDeferredPreRender() {
            lock (preRenderGate) {
                if (preRenderHolders > 0 || !preRenderDeferred || OutputActive || PlayingMaster || IsRecording) {
                    return;
                }
                preRenderDeferred = false;
            }
            if (Preferences.Default.PreRender) {
                SchedulePreRender();
            }
        }

        sealed class PreRenderHold : IDisposable {
            PlaybackManager? owner;

            public PreRenderHold(PlaybackManager owner) {
                this.owner = owner;
            }

            public void Dispose() {
                Interlocked.Exchange(ref owner, null)?.ReleasePreRender();
            }
        }

        void SchedulePreRender() {
            lock (preRenderGate) {
                if (preRenderHolders > 0) {
                    preRenderDeferred = true;
                    return;
                }
                if (OutputActive || PlayingMaster || IsRecording) {
                    preRenderDeferred = true;
                    return;
                }
                Log.Information("SchedulePreRender");
                RenderEngine.PreRender(DocManager.Inst.Project);
            }
        }

        #region ICmdSubscriber

        public void OnNext(UCommand cmd, bool isUndo) {
            if (cmd is SeekPlayPosTickNotification) {
                var _cmd = cmd as SeekPlayPosTickNotification;
                StopPlayback();
                int tick = _cmd!.playPosTick;
                DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(tick, false, _cmd.pause));
            } else if (cmd is SetMixRoutingCommand routing) {
                var current = faders;
                if (current is { Count: > 0 }) current[0].BusMix?.Reconfigure(routing.Project.MixBuses);
            } else if (cmd is SetTrackAutomationCommand automation) {
                if (faders != null) {
                    foreach (var fader in faders) {
                        if (ReferenceEquals(fader.Owner, automation.Track))
                            fader.SetAutomation(DocManager.Inst.Project, automation.Track, automation.Track.Automation);
                    }
                }
            } else if (cmd is VolumeChangeNotification) {
                var _cmd = cmd as VolumeChangeNotification;
                if (faders != null && faders.Count > _cmd.TrackNo) {
                    faders[_cmd.TrackNo].Scale = DecibelToVolume(_cmd.Volume);
                }
            } else if (cmd is PanChangeNotification) {
                var _cmd = cmd as PanChangeNotification;
                if (faders != null && faders.Count > _cmd!.TrackNo) {
                    faders[_cmd.TrackNo].Pan = (float)_cmd.Pan;
                }
            } else if (cmd is SetMasterOutputCommand output && ReferenceEquals(output.Project, DocManager.Inst.Project)) {
                if (masterMix is { } master) master.Scale = output.Project.Master.Gain;
            } else if (cmd is ProjectCommand { ChangesTiming: true }) {
                if (faders != null)
                    foreach (var fader in faders)
                        if (fader.Owner is { } track && !track.Automation.IsEmpty)
                            fader.SetAutomation(DocManager.Inst.Project, track, track.Automation);
                if (PlayingMaster && Metronome) {
                    metronomeEngine.UpdateSchedule(DocManager.Inst.Project.timeAxis, DocManager.Inst.playPosTick);
                }
            } else if (cmd is LoadProjectNotification) {
                StopPlayback();
                masterMix = null;
                // 工程切换：合成层短语缓存整体失效（hash 含 Timestamp 已兜底，这里显式清空防膨胀）
                RenderEngine.InvalidatePhraseCache();
                // 工程切换卸载全部槽位实例（延迟销毁：无 UI 线程原生 Dispose——
                // ClearAll 同步 vst_unload 在原生 GUI 打开时会 native 崩溃退出进程；
                // 原生 Dispose 收敛到安全点 Flush）
                Vst.VstPluginManager.Inst.UnloadAllTracks();
                DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(0));
            }
            UpdateInstruments(cmd);
            if (cmd is PreRenderNotification || cmd is LoadProjectNotification) {
                if (Util.Preferences.Default.PreRender) {
                    SchedulePreRender();
                }
            }
        }

        #endregion
    }
}
