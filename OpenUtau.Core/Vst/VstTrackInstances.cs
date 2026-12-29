using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.SignalChain;
using Serilog;

namespace OpenUtau.Core.Vst {
    /// <summary>
    /// Per-track VST effect instances — load/unload on demand, read-only during rendering.
    /// UI thread calls LoadAt/UnloadAt; audio thread calls GetActiveEffects (lock-free read).
    /// </summary>
    public class VstTrackInstances : IDisposable {
        private readonly int _trackNo;
        private readonly object _writeLock = new();
        public IVstBridge Bridge { get; set; } = RealVstBridge.Instance;

        // Array of loaded effects (null = empty slot). Only modified under _writeLock.
        // Audio thread reads snapshot via GetActiveEffects which copies references.
        private volatile VstEffect?[] _effects = Array.Empty<VstEffect?>();

        // Effects unloaded via UnloadAt are moved here to avoid disposing while
        // the audio thread may still hold a snapshot reference.  Call FlushPendingDispose()
        // from the render cycle entry point after the previous cycle is guaranteed done.
        private readonly List<VstEffect?> _pendingDispose = new();

        // 串行化同 track 的并发原生加载（Load/Setup/RestoreState 秒级，锁外执行）
        private readonly SemaphoreSlim _loadGate = new(1, 1);

        // Dispose 标记——在飞的 LoadAtAsync 完成后复查，禁止写入已销毁的实例
        private bool _disposed;
        readonly Dictionary<int,long> generations = new();
        long serial;

        public VstTrackInstances(int trackNo) => _trackNo = trackNo;

        /// <summary>
        /// Load or reload the effect at a given slot index.
        /// Disposes old instance, creates new one, restores saved state.
        /// Called from UI thread (TrackEffectRack).
        /// </summary>
        public VstEffect? LoadAt(int index, VstPluginSlot slot) {
            lock (_writeLock) {
                if (_disposed) return null;
                generations[index] = ++serial;
                UnloadAtLocked(index);

                if (!slot.IsLoaded || slot.Bypassed) return null;

                try {
                    var fx = new VstEffect(slot, Bridge);
                    fx.Load();
                    fx.Setup(AudioSettings.SampleRate, AudioSettings.BlockSize);

                    // Restore saved state if available
                    if (slot.StateData != null)
                        fx.RestoreState(slot.StateData);
                    fx.ApplyParameters(slot.SnapshotParameters());

                    EnsureCapacity(index + 1);
                    _effects[index] = fx;
                    Log.Information($"[VstTrack] T{_trackNo}S{index}: {fx.DisplayName}");
                    return fx;
                } catch (Exception ex) {
                    Log.Warning($"[VstTrack] T{_trackNo}S{index} load failed: {ex.Message}");
                    return null;
                }
            }
        }

        /// <summary>
        /// Async load: 原生调用（Load/Setup/RestoreState，秒级）在 _writeLock 外执行，
        /// _loadGate 串行化同 track 并发加载；仅数组替换在锁内。
        /// 加载期间音频线程继续使用旧实例（平滑过渡），完成后旧实例进延迟销毁队列。
        /// </summary>
        public async Task<VstEffect?> LoadAtAsync(int index, VstPluginSlot slot, CancellationToken ct = default) {
            long generation;
            lock (_writeLock) {
                if (_disposed) return null;
                generation = generations[index] = ++serial;
            }
            await _loadGate.WaitAsync(ct).ConfigureAwait(false);
            VstEffect? fx = null;
            try {
                if (ct.IsCancellationRequested) return null;
                byte[]? state;
                Dictionary<int, float>? overrides;
                VstExportParameter[] parameters;
                lock (_writeLock) {
                    if (_disposed || generations.GetValueOrDefault(index) != generation) return null;
                    if (!slot.IsLoaded || slot.Bypassed) {
                        UnloadAtLocked(index);
                        return null;
                    }
                    // Replace and undo reuse the slot. Bind each native load to its
                    // own state before releasing the lock, including during Setup.
                    fx = new VstEffect(slot, Bridge);
                    state = slot.StateData;
                    overrides = slot.ParameterValues;
                    parameters = slot.SnapshotParameters();
                }
                await Task.Run(() => {
                    fx.Load();
                    fx.Setup(AudioSettings.SampleRate, AudioSettings.BlockSize);
                    if (state != null) fx.RestoreState(state);
                    fx.ApplyParameters(parameters);
                }, ct).ConfigureAwait(false);

                lock (_writeLock) {
                    // 复查：加载期间可能被撤销/清空（uid 已空）/轨道已删除/uid 被替换——丢弃实例
                    if (ct.IsCancellationRequested || _disposed || generations.GetValueOrDefault(index) != generation ||
                            !slot.IsLoaded || slot.Bypassed || slot.InstanceId != fx.InstanceId || slot.PluginUid != fx.Entry.Uid) {
                        fx.Dispose();
                        return null;
                    }
                    UnloadAtLocked(index);
                    EnsureCapacity(index + 1);
                    _effects[index] = fx;
                }
                // An undo during async loading replaces the override dictionary.
                if (!ReferenceEquals(overrides,slot.ParameterValues))
                    fx.RefreshSlotParameters();
                Log.Information($"[VstTrack] T{_trackNo}S{index}: {fx.DisplayName} (async)");
                return fx;
            } catch (OperationCanceledException) {
                // 加载中被取消：已构造的原生实例必须释放（防 handle 泄漏）
                fx?.Dispose();
                return null;
            } catch (Exception ex) {
                fx?.Dispose();
                Log.Warning($"[VstTrack] T{_trackNo}S{index} load failed: {ex.Message}");
                return null;
            } finally {
                _loadGate.Release();
            }
        }

        /// <summary>Unload the effect at a slot index.</summary>
        public void UnloadAt(int index) {
            lock (_writeLock) {
                generations.Remove(index);
                UnloadAtLocked(index);
            }
        }

        /// <summary>
        /// Unload all slots（延迟销毁——旧实例进 pendingDispose，原生 Dispose 在
        /// 安全点 Flush 执行，不在调用线程）。工程切换时替代 ClearAll 使用：
        /// ClearAll 在 UI 线程同步 vst_unload（原生 GUI 打开时会 native 崩溃）。
        /// </summary>
        public void UnloadAll() {
            lock (_writeLock) {
                generations.Clear();
                for (int i = 0; i < _effects.Length; i++) {
                    UnloadAtLocked(i);
                }
            }
        }

        private void UnloadAtLocked(int index) {
            if (index < 0 || index >= _effects.Length) return;
            var fx = _effects[index];
            if (fx != null) {
                // Save state before disposal so user params persist across reloads
                // Slot objects are reused by replace/reorder commands. An old instance
                // must never overwrite the incoming plugin's serialized state.
                if (fx.InstanceId == fx.Slot.InstanceId && fx.Slot.PluginUid == fx.Entry.Uid) {
                    var state = fx.TrySaveState(TimeSpan.FromMilliseconds(100));
                    if (state != null && fx.InstanceId == fx.Slot.InstanceId && fx.Slot.PluginUid == fx.Entry.Uid) fx.Slot.StateData = state;
                }

                // Defer Dispose — audio thread may still be processing this effect.
                _effects[index] = null;
                _pendingDispose.Add(fx);
            }
        }

        /// <summary>
        /// Safely dispose all effects queued for removal.  Must only be called when
        /// the audio render cycle is not using any snapshot of the old _effects array.
        /// </summary>
        public void FlushPendingDispose() {
            List<VstEffect?>? toDispose = null;
            lock (_writeLock) {
                if (_pendingDispose.Count == 0) return;
                toDispose = new List<VstEffect?>(_pendingDispose);
                _pendingDispose.Clear();
            }
            if (toDispose != null) {
                foreach (var fx in toDispose) fx?.Dispose();
            }
        }

        private void EnsureCapacity(int size) {
            if (_effects.Length >= size) return;
            var next = new VstEffect?[size];
            Array.Copy(_effects, next, _effects.Length);
            _effects = next;
        }

        /// <summary>
        /// Get non-null, non-bypassed effects snapshot. Called from audio thread.
        /// Volatile read ensures visibility of latest _effects reference.
        /// </summary>
        public IReadOnlyList<VstEffect> GetActiveEffects() {
            var src = _effects; // volatile read, snapshot
            var list = new List<VstEffect>(src.Length);
            for (int i = 0; i < src.Length; i++) {
                var fx = src[i];
                if (fx != null && !fx.IsBypassed)
                    list.Add(fx);
            }
            return list;
        }

        /// <summary>
        /// Get ALL loaded effects snapshot (including bypassed)——保存状态用：
        /// 旁通槽的 GUI 调参也必须捕获（GetActiveEffects 过滤 bypassed 会静默丢参）。
        /// </summary>
        public IReadOnlyList<VstEffect> GetAllEffects() {
            var src = _effects; // volatile read, snapshot
            var list = new List<VstEffect>(src.Length);
            for (int i = 0; i < src.Length; i++) {
                var fx = src[i];
                if (fx != null)
                    list.Add(fx);
            }
            return list;
        }

        /// <summary>Get effect at slot index (null if empty).</summary>
        public VstEffect? this[int i] {
            get {
                var src = _effects;
                return i >= 0 && i < src.Length ? src[i] : null;
            }
        }

        public void Dispose() {
            lock (_writeLock) {
                _disposed = true;
            }
            FlushPendingDispose();
            lock (_writeLock) {
                for (int i = 0; i < _effects.Length; i++) {
                    _effects[i]?.Dispose();
                    _effects[i] = null;
                }
            }
        }
    }
}
