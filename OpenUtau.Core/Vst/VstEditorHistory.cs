using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Serilog;

namespace OpenUtau.Core.Vst {
    internal sealed record VstParameterChange(int Id, float Before, float After);

    // VST3 group edits may contain nested beginEdit/endEdit pairs.
    internal sealed class VstGesture {
        readonly Dictionary<int,float> baseline = new();
        readonly Dictionary<int,float> pending = new();
        int depth;
        internal bool Active => depth > 0;

        internal void SetBaseline(VstExportParameter value) {
            baseline[value.Id] = value.Value;
            pending.Remove(value.Id);
        }

        internal void Begin() => depth++;
        internal void Change(int id, float value) {
            if (value is >= 0 and <= 1 && baseline.TryGetValue(id,out var old)) {
                if (old == value) pending.Remove(id);
                else pending[id] = value;
            }
        }

        internal VstParameterChange[] End() {
            if (depth > 0 && --depth > 0) return Array.Empty<VstParameterChange>();
            var changes = pending.Select(p => new VstParameterChange(p.Key,baseline[p.Key],p.Value)).ToArray();
            foreach (var pair in pending) baseline[pair.Key] = pair.Value;
            pending.Clear();
            return changes;
        }
    }

    internal sealed class VstEditorHistory : IDisposable {
        readonly VstEffect effect;
        readonly VstGesture gesture = new();
        readonly Timer idle;
        bool disposed;
        bool refresh;
        internal readonly VstBridge.EditCallback Callback;

        readonly Func<VstExportParameter[]> capture;

        internal VstEditorHistory(VstEffect effect, Func<VstExportParameter[]> capture) {
            this.capture = capture;
            this.effect = effect;
            Callback = OnEdit; // Root the delegate until native unregistration.
            foreach (var value in capture())
                SetBaseline(value);
            idle = new Timer(_ => FlushIdle());
        }

        internal void SetBaseline(VstExportParameter value) => gesture.SetBaseline(value);

        void OnEdit(int kind, int id, float value) {
            try {
                switch (kind) {
                    case 0: gesture.Begin(); break;
                    case 1: gesture.Change(id,value); break;
                    case 2: Publish(gesture.End()); break;
                    case 3: refresh = true; break;
                }
                // Some controllers send only performEdit, or only dirty/restart for a preset.
                if (!gesture.Active && (kind == 1 || refresh)) idle.Change(200,Timeout.Infinite);
            } catch (Exception ex) {
                Log.Warning(ex,"VST edit callback failed");
            }
        }

        async void FlushIdle() {
            try {
                await VstThread.Shared.InvokeAsync(() => {
                    if (disposed || gesture.Active) return false;
                    if (refresh) {
                        refresh = false;
                        foreach (var p in capture())
                            gesture.Change(p.Id,p.Value);
                    }
                    Publish(gesture.End());
                    return true;
                });
            } catch (Exception ex) {
                Log.Warning(ex,"VST parameter refresh failed");
            }
        }

        void Publish(VstParameterChange[] changes) {
            if (changes.Length == 0) return;
            var manager = DocManager.Inst;
            manager.PostOnUIThread?.Invoke(() => manager.RecordVstEdit(() => {
                int index = effect.Slot.SlotIndex;
                var track = manager.Project.tracks.FirstOrDefault(t =>
                    VstPluginManager.Inst.GetEffect(t,index) == effect);
                if (track == null) return;
                manager.StartUndoGroup();
                try {
                    manager.ExecuteCmd(TrackRackCommands.EditParameters(track,index,changes));
                } finally {
                    manager.EndUndoGroup();
                }
            }));
        }

        public void Dispose() {
            disposed = true;
            idle.Dispose();
        }
    }
}
