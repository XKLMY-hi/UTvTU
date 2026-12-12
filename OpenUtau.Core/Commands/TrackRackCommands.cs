using System;
using System.Linq;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;

namespace OpenUtau.Core {
    public static class TrackRackCommands {
        public static UCommand Set(UTrack track, System.Collections.Generic.List<UTrackEffect>? next) {
            var old = track.EffectRack;
            return new TrackMixCommand(new[] { track }, TrackMixProperty.Effects,
                () => track.EffectRack = next, () => track.EffectRack = old, "Set MixFx rack") { StoresBuiltInEffects = true };
        }

        public static UCommand Add(UTrack track, TrackEffectKind kind) {
            if (kind == TrackEffectKind.Vst) throw new ArgumentException("Use the VST picker.");
            var next = TrackEffectRack.Read(track).Select(e => e.Clone()).ToList();
            next.Add(new UTrackEffect { Kind = kind, Settings = TrackEffectRack.Isolate(new UMixFx { Enabled = true }, kind) });
            return Set(track, next);
        }

        public static UCommand Settings(UTrack track, string id, UMixFx settings) {
            var next = TrackEffectRack.Read(track).Select(e => e.Clone()).ToList();
            var entry = next.FirstOrDefault(e => e.Id == id);
            if (entry == null || entry.Kind == TrackEffectKind.Vst) throw new InvalidOperationException("Effect no longer exists.");
            entry.Settings = TrackEffectRack.Isolate(settings, entry.Kind);
            return Set(track, next);
        }

        public static UCommand Power(UTrack track, string id, bool enabled) {
            var entry = TrackEffectRack.Read(track).First(e => e.Id == id);
            if (entry.Kind == TrackEffectKind.Vst) {
                var slot = track.VstSlots[entry.VstSlot];
                bool old = slot.Bypassed;
                void Apply(bool bypass) {
                    slot.Bypassed = bypass;
                    if (!bypass && VstPluginManager.Inst.GetEffect(track, entry.VstSlot) == null)
                        TrackMixCommands.LoadAndNotify(track, slot);
                }
                return new TrackMixCommand(new[] { track }, TrackMixProperty.Effects,
                    () => Apply(!enabled), () => Apply(old), "Power VST MixFx rack") { RackSlot = entry.VstSlot };
            }
            var fx = entry.Settings?.Clone() ?? new UMixFx();
            fx.Enabled = enabled;
            TrackMixCommands.SetModuleEnabled(fx, (MixFxModule)entry.Kind, enabled);
            return Settings(track, id, fx);
        }

        public static UCommand Move(UTrack track, string id, int delta) {
            var next = TrackEffectRack.Read(track).Select(e => e.Clone()).ToList();
            int at = next.FindIndex(e => e.Id == id);
            if (at < 0) throw new InvalidOperationException("Effect no longer exists.");
            int to = Math.Clamp(at + delta, 0, next.Count - 1);
            var entry = next[at]; next.RemoveAt(at); next.Insert(to, entry);
            return Set(track, next);
        }

        public static UCommand Remove(UTrack track, string id) {
            var old = track.EffectRack;
            var entries = TrackEffectRack.Read(track);
            var entry = entries.First(e => e.Id == id);
            var next = entries.Where(e => e.Id != id).Select(e => e.Clone()).ToList();
            if (entry.Kind != TrackEffectKind.Vst) return Set(track, next);
            var slot = track.VstSlots[entry.VstSlot];
            string uid = slot.PluginUid;
            bool bypass = slot.Bypassed;
            var state = new TrackMixCommand.InactiveState();
            return new TrackMixCommand(new[] { track }, TrackMixProperty.Effects, () => {
                VstPluginManager.Inst.UnloadEffect(track, entry.VstSlot);
                state.SwapValues(slot);
                state.Data = slot.StateData;
                slot.StateData = null;
                slot.Clear();
                track.EffectRack = next;
            }, () => {
                state.SwapValues(slot);
                slot.PluginUid = uid; slot.StateData = state.Data; state.Data = null; slot.Bypassed = bypass;
                track.EffectRack = old;
                TrackMixCommands.LoadAndNotify(track, slot);
            }, "Remove MixFx rack VST") { RackSlot = entry.VstSlot, UnloadedState = state };
        }

        internal static UCommand EditParameters(UTrack track, int index, VstParameterChange[] changes) {
            // The native controller already applied the initial edit.
            bool initial = true;
            void Apply(bool forward) {
                ApplyParameters(track,index,changes,forward,!initial);
                initial = false;
            }
            return new TrackMixCommand(new[] { track },TrackMixProperty.Effects,
                () => Apply(true),() => Apply(false),"Edit VST parameters") {
                    RackSlot = index, ParameterChanges = changes
                };
        }

        internal static void ApplyParameters(UTrack track, int index, VstParameterChange[] changes,
                bool forward, bool updateLive = true) {
            var slot = track.VstSlots[index];
            var values = new System.Collections.Generic.Dictionary<int,float>(slot.ParameterValues ?? new());
            var delta = changes.Select(c => new VstExportParameter(c.Id,forward ? c.After : c.Before)).ToArray();
            foreach (var p in delta) values[p.Id] = p.Value;
            slot.ParameterValues = values;
            if (updateLive) VstPluginManager.Inst.GetEffect(track,index)?.ApplyParameters(delta);
        }

        public static UCommand AssignVst(UTrack track, int index, string uid) {
            var old = track.EffectRack;
            if (index < 0 || index > track.VstSlots.Count) throw new ArgumentOutOfRangeException(nameof(index));
            var slot = index < track.VstSlots.Count ? track.VstSlots[index] : new VstPluginSlot(index);
            string oldUid = slot.PluginUid;
            Guid oldId = slot.InstanceId, newId = Guid.NewGuid();
            bool oldBypass = slot.Bypassed;
            var state = new TrackMixCommand.InactiveState();
            System.Collections.Generic.List<UTrackEffect>? next = null;
            return new TrackMixCommand(new[] { track }, TrackMixProperty.Effects, () => {
                if (track.VstSlots.Count == index) track.VstSlots.Add(slot);
                VstPluginManager.Inst.UnloadEffect(track, index);
                state.SwapValues(slot);
                (slot.StateData,state.Data) = (state.Data,slot.IsLoaded ? slot.StateData : null);
                slot.InstanceId = newId;
                slot.PluginUid = uid; slot.Bypassed = false;
                next ??= TrackEffectRack.Read(track).Select(e => e.Clone()).ToList();
                track.EffectRack = next;
                TrackMixCommands.LoadAndNotify(track, slot);
            }, () => {
                VstPluginManager.Inst.UnloadEffect(track, index);
                state.SwapValues(slot);
                (slot.StateData,state.Data) = (state.Data,slot.StateData);
                slot.InstanceId = oldId;
                slot.PluginUid = oldUid; slot.Bypassed = oldBypass;
                track.EffectRack = old;
                if (slot.IsLoaded) TrackMixCommands.LoadAndNotify(track, slot);
            }, "Set VST MixFx rack") { RackSlot = index, UnloadedState = state };
        }
    }
}
