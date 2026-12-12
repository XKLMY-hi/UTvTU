using System.Collections.Generic;
using System.Collections.Concurrent;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Audio;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.Vst {
    /// <summary>
    /// Global VST instance registry.
    /// UI thread: LoadEffect / UnloadEffect.
    /// Audio thread: GetActiveEffects (lock-free read via volatile).
    /// </summary>
    public class VstPluginManager {
        private static VstPluginManager? _inst;
        public static VstPluginManager Inst => _inst ??= new();

        /// <summary>Test seam: inject a fake bridge for unit-testing VST lifecycle.</summary>
        public IVstBridge Bridge { get; set; } = RealVstBridge.Instance;

        private readonly object _lock = new();
        // A UTrack belongs to one live document and follows edits to the track order.
        private readonly ConcurrentDictionary<UTrack, VstTrackInstances> owned = new(ReferenceEqualityComparer.Instance);
        private readonly List<VstTrackInstances> retired = new();
        // Ordinal API retained for standalone callers and the legacy plug-in API.
        private readonly ConcurrentDictionary<int, VstTrackInstances> _tracks = new();

        VstTrackInstances GetOrCreate(UTrack track) {
            lock (_lock) {
                var host = owned.GetOrAdd(track, static t => new VstTrackInstances(t.TrackNo));
                host.Bridge = Bridge;
                return host;
            }
        }

        public VstEffect? LoadEffect(UTrack track, VstPluginSlot slot) =>
            GetOrCreate(track).LoadAt(slot.SlotIndex,slot);
        public Task<VstEffect?> LoadEffectAsync(UTrack track, VstPluginSlot slot, CancellationToken ct = default) =>
            GetOrCreate(track).LoadAtAsync(slot.SlotIndex,slot,ct);

        public VstEffect? GetEffect(UTrack track, int index) {
            if ((uint)index >= (uint)track.VstSlots.Count) return null;
            if (!owned.TryGetValue(track,out var host)) _tracks.TryGetValue(track.TrackNo,out host);
            var fx = host?[index];
            return fx != null && ReferenceEquals(fx.Slot,track.VstSlots[index]) &&
                fx.InstanceId == fx.Slot.InstanceId && fx.Entry.Uid == fx.Slot.PluginUid ? fx : null;
        }

        public IReadOnlyList<VstEffect> GetActiveEffects(UTrack track) =>
            track.VstSlots.Select(s => GetEffect(track,s.SlotIndex)).OfType<VstEffect>()
                .Where(fx => !fx.IsBypassed).ToArray();

        public void UnloadEffect(UTrack track,int index) {
            if (owned.TryGetValue(track,out var host)) host.UnloadAt(index);
            else if (GetEffect(track,index) != null) UnloadEffect(track.TrackNo,index);
        }

        public void SaveAllStates(UTrack track,TimeSpan? budget = null) {
            if (owned.TryGetValue(track,out var host)) SaveStates(host,budget);
            else if (_tracks.TryGetValue(track.TrackNo,out var legacy))
                SaveStates(legacy,budget,track);
        }

        internal void Detach(UTrack track) {
            lock (_lock) {
                if (!owned.TryRemove(track,out var host)) return;
                host.UnloadAll();
                retired.Add(host);
            }
        }

        // ── Scanning ────────────────────────────────────────────

        public List<VstPluginInfo> ScanPlugins() {
            if (!OperatingSystem.IsWindows()) return new List<VstPluginInfo>();
            VstPluginRegistry.Inst.Rescan();
            return KnownPlugins.Values.ToList();
        }
        public Dictionary<string, VstPluginInfo> KnownPlugins => VstPluginRegistry.Inst.All
            .ToDictionary(e => e.Uid, e => new VstPluginInfo {
                PluginUid = e.Uid, PluginName = e.Name, PluginPath = e.Path,
                PluginType = e.Type, Vendor = e.Vendor,
                Subs = e.SubCategories.ToList(), IsEffect = e.IsEffect,
            });

        // ── Track instances ─────────────────────────────────────

        VstTrackInstances GetOrCreate(int trackNo) {
            lock (_lock) {
                if (!_tracks.TryGetValue(trackNo, out var ti)) {
                    ti = new VstTrackInstances(trackNo) { Bridge = Bridge };
                    _tracks[trackNo] = ti;
                } else {
                    ti.Bridge = Bridge;
                }
                return ti;
            }
        }

        /// <summary>Load/reload a VST effect. Called from UI thread.</summary>
        public VstEffect? LoadEffect(int trackNo, VstPluginSlot slot) {
            if (!OperatingSystem.IsWindows() && ReferenceEquals(Bridge, RealVstBridge.Instance)) return null;
            var ti = GetOrCreate(trackNo);
            return ti.LoadAt(slot.SlotIndex, slot);
        }

        /// <summary>
        /// Async load/reload — 原生 Load/Setup/RestoreState 移出 UI 线程（秒级阻塞消除），
        /// 同 track 并发加载由 _loadGate 串行化。返回加载后的实例（失败返回 null）。
        /// </summary>
        public Task<VstEffect?> LoadEffectAsync(int trackNo, VstPluginSlot slot, CancellationToken ct = default) {
            if (!OperatingSystem.IsWindows() && ReferenceEquals(Bridge, RealVstBridge.Instance))
                return Task.FromResult<VstEffect?>(null);
            var ti = GetOrCreate(trackNo);
            return ti.LoadAtAsync(slot.SlotIndex, slot, ct);
        }

        /// <summary>Unload an effect. Called from UI thread.</summary>
        public void UnloadEffect(int trackNo, int slotIndex) {
            if (_tracks.TryGetValue(trackNo, out var ti))
                ti.UnloadAt(slotIndex);
        }

        /// <summary>Get active effects for a track (audio thread safe).</summary>
        public IReadOnlyList<VstEffect> GetActiveEffects(int trackNo) {
            if (_tracks.TryGetValue(trackNo, out var ti))
                return ti.GetActiveEffects();
            return System.Array.Empty<VstEffect>();
        }

        /// <summary>Get a specific slot's effect.</summary>
        public VstEffect? GetEffect(int trackNo, int slotIndex) {
            foreach (var pair in owned)
                if (pair.Key.TrackNo == trackNo) return GetEffect(pair.Key,slotIndex);
            if (_tracks.TryGetValue(trackNo, out var ti))
                return ti[slotIndex];
            return null;
        }

        /// <summary>Save state for all loaded effects on a track（含旁通槽——旁通时 GUI 调参也必须持久化）。</summary>
        public void SaveAllStates(int trackNo) => SaveAllStates(trackNo, null);

        public void SaveAllStates(int trackNo, TimeSpan? budget = null) {
            if (!_tracks.TryGetValue(trackNo, out var ti)) return;
            SaveStates(ti,budget);
        }

        static void SaveStates(VstTrackInstances ti,TimeSpan? budget,UTrack? owner = null) {
            var all = ti.GetAllEffects();
            var elapsed = Stopwatch.StartNew();
            foreach (var fx in all) {
                if (owner != null && !owner.VstSlots.Contains(fx.Slot)) continue;
                if (!ReferenceEquals(ti[fx.Slot.SlotIndex], fx) || fx.InstanceId != fx.Slot.InstanceId || fx.Slot.PluginUid != fx.Entry.Uid) continue;
                var state = budget.HasValue ? fx.TrySaveState(budget.Value - elapsed.Elapsed) : fx.SaveState();
                if (state != null && ReferenceEquals(ti[fx.Slot.SlotIndex], fx) && fx.InstanceId == fx.Slot.InstanceId && fx.Slot.PluginUid == fx.Entry.Uid)
                    fx.Slot.StateData = state;
            }
        }

        public void RemoveTrack(int trackNo) {
            lock (_lock) {
                foreach (var track in owned.Keys.Where(t => t.TrackNo == trackNo)) Detach(track);
                if (_tracks.TryGetValue(trackNo, out var ti)) {
                    ti.Dispose(); _tracks.TryRemove(trackNo, out _);
                }
            }
        }
        /// <summary>Safe-dispose all effects queued for removal on all tracks.
        /// 仅在所有渲染/导出消费段退出（RenderGate.InFlight == 0）且输出未播放、
        /// 且非录制式导出中（录制期间主输出是 Dummy，OutputActive 恒 false，
        /// 但录制 WasapiOut 回调仍在消费 VST 链）时执行；
        /// 否则跳过并记日志，延迟到下一安全点（B1 竞态修复——禁止在音频线程仍可
        /// 触碰旧 handle 时 vst_unload）。</summary>
        public bool TryFlushAllPendingDispose() {
            if (RenderGate.InFlight != 0 || PlaybackManager.Inst.OutputActive || PlaybackManager.Inst.IsRecording) {
                return false;
            }
            lock (_lock) {
                foreach (var kv in _tracks) kv.Value.FlushPendingDispose();
                foreach (var kv in owned) kv.Value.FlushPendingDispose();
                foreach (var host in retired) host.Dispose();
                retired.Clear();
            }
            return true;
        }

        /// <summary>
        /// Unload all tracks' slots（延迟销毁，无 UI 线程原生 Dispose）。
        /// 工程切换时替代 ClearAll——原生 Dispose 收敛到安全点（Flush）。
        /// </summary>
        public void UnloadAllTracks() {
            lock (_lock) {
                foreach (var kv in _tracks) kv.Value.UnloadAll();
                foreach (var track in owned.Keys) Detach(track);
            }
        }

        public void ClearAll() {
            lock (_lock) {
                foreach (var kv in _tracks) kv.Value.Dispose();
                foreach (var host in owned.Values.Concat(retired)) host.Dispose();
                owned.Clear();
                retired.Clear();
                _tracks.Clear();
            }
        }
        public static List<VstPluginSlot> CreateDefaultSlots(int count = 3) {
            var s = new List<VstPluginSlot>();
            for (int i = 0; i < count; i++) s.Add(new VstPluginSlot(i));
            return s;
        }
    }

    public class VstPluginInfo {
        public string PluginUid { get; set; } = "";
        public string PluginName { get; set; } = "";
        public string PluginPath { get; set; } = "";
        public VstPluginType PluginType { get; set; }
        public string Vendor { get; set; } = "";
        public List<string> Subs { get; set; } = new();
        public bool IsEffect { get; set; } = true;
        public override string ToString() => $"[{PluginType}] {PluginName}";
    }
}
