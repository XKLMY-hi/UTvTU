using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.UTVocal;

namespace OpenUtau.Core.Format {
    internal sealed partial class UtvHistory {
        internal sealed record ParameterEdit(ParameterTarget Target, string Before, string After, SlotEdit? Slot = null);
        internal sealed record SlotIdentity(Guid Id, string Uid, bool Bypassed) {
            internal static SlotIdentity? Read(UTrack track, int index) =>
                track.VstSlots.ElementAtOrDefault(index) is { IsLoaded:true } s
                    ? new(s.InstanceId,s.PluginUid,s.Bypassed) : null;
        }
        internal sealed record SlotEdit(int Index, SlotIdentity? Before, SlotIdentity? After, TrackMixCommand.InactiveState? State,
                Vst.VstParameterChange[]? Changes = null) {
            internal Action<bool> Replay(UTrack track) {
                return forward => {
                    var next = forward ? After : Before;
                    var slot = track.VstSlots[Index];
                    if (Changes != null) {
                        TrackRackCommands.ApplyParameters(track,Index,Changes,forward);
                        return;
                    }
                    if (Before?.Id != After?.Id) {
                        State!.SwapValues(slot);
                        Vst.VstPluginManager.Inst.UnloadEffect(track,Index);
                        (slot.StateData,State!.Data) = (State.Data,slot.IsLoaded ? slot.StateData : null);
                        if (next == null) {
                            slot.Clear();
                            return;
                        }
                        slot.InstanceId = next.Id;
                        slot.PluginUid = next.Uid;
                    }
                    slot.Bypassed = next!.Bypassed;
                    if (!slot.Bypassed && Vst.VstPluginManager.Inst.GetEffect(track,Index) == null)
                        TrackMixCommands.LoadAndNotify(track,slot);
                };
            }
        }
        // Serialized numerically. Keep existing IDs stable.
        internal enum ParameterKind { Curve, Masked, Pitch, Effects, Vocal, Tuning, Phonemizer, Vibrato, Phonemes, Expressions, Performance }
        sealed record Points(int[] X, int[] Y);
        sealed record Effects(UMixFx? Mix, List<UTrackEffect>? Rack);
        static readonly JsonSerializerOptions parameterJson = new() { IncludeFields = true, IgnoreReadOnlyProperties = true };

        internal sealed record ParameterTarget(ParameterKind Kind, Guid Owner, string Key, Guid? Note = null) {
            [JsonIgnore] internal bool IsSetting => Kind is ParameterKind.Tuning or ParameterKind.Phonemizer
                or ParameterKind.Vibrato or ParameterKind.Phonemes or ParameterKind.Performance;
            [JsonIgnore] internal bool IsEffect => Kind == ParameterKind.Effects;
            internal string Read(Dictionary<Guid,UVoicePart> parts, Dictionary<Guid,UNote> notes, Dictionary<UTrack,Guid> tracks) =>
                IsEffect ? ReadTrack(tracks.Single(t => t.Value == Owner).Key) :
                ReadPart(parts[Owner], Note is Guid id ? notes[id] : null);

            internal static string ReadTrack(UTrack track) =>
                JsonSerializer.Serialize(new Effects(track.MixFx,track.EffectRack));

            internal string ReadPart(UVoicePart part, UNote? note) {
                if (Kind == ParameterKind.Expressions && note != null) return IndexedValue.Read(note);
                if (IsSetting && note != null) return ReadSetting(Kind, note);
                if (Kind == ParameterKind.Curve) {
                    var curve = part.curves.FirstOrDefault(c => c.abbr == Key);
                    return JsonSerializer.Serialize(new Points(curve?.xs.ToArray() ?? Array.Empty<int>(),
                        curve?.ys.ToArray() ?? Array.Empty<int>()));
                }
                if (Kind == ParameterKind.Masked)
                    return JsonSerializer.Serialize(part.maskedCurves.FirstOrDefault(c => c.abbr == Key)?.runs,parameterJson);
                if (Kind == ParameterKind.Vocal && note != null)
                    return JsonSerializer.Serialize(UTVControls.Read(note, Key));
                if (Kind == ParameterKind.Pitch && note != null) {
                    // Validation derives the snapped first Y from the preceding note.
                    var pitch = note.pitch;
                    return JsonSerializer.Serialize(new {
                        pitch.snapFirst,
                        data = pitch.data.Select((p,i) => new { p.X, Y = i == 0 && pitch.snapFirst ? 0 : p.Y, p.shape, p.autoCompleted })
                    });
                }
                throw new InvalidDataException("Unknown UTV expression target.");
            }

            internal void Validate(string value) {
                if (Kind == ParameterKind.Expressions) {
                    if (Key != "" || Note == null) throw new InvalidDataException("Invalid UTV expression target.");
                    IndexedValue.Decode(value);
                    return;
                }
                if (IsSetting) {
                    if (Key != "" || Note == null) throw new InvalidDataException("Invalid UTV note setting target.");
                    var probe = new UNote();
                    DecodeSetting(Kind, value)(probe);
                    if (ReadSetting(Kind, probe) != value) throw new InvalidDataException("Noncanonical UTV note setting.");
                    return;
                }
                if ((Kind is ParameterKind.Pitch or ParameterKind.Vocal) != Note.HasValue)
                    throw new InvalidDataException("Invalid UTV note target.");
                switch (Kind) {
                    case ParameterKind.Vocal:
                        if (!UTVControls.TryStorageDescriptor(Key, out var descriptor)) break;
                        var number = JsonSerializer.Deserialize<float?>(value);
                        if (number == null || ValidVocalValue(descriptor, number.Value)) return;
                        break;
                    case ParameterKind.Curve:
                        var points = JsonSerializer.Deserialize<Points>(value);
                        if (points != null && points.X.Length == points.Y.Length) return;
                        break;
                    case ParameterKind.Masked:
                        var runs = JsonSerializer.Deserialize<List<UMaskedRun>>(value,parameterJson);
                        if (runs == null || runs.All(r => r.ys.Length > 0)) return;
                        break;
                    case ParameterKind.Pitch:
                        var pitch = JsonSerializer.Deserialize<UPitch>(value,parameterJson);
                        if (pitch != null && pitch.data.Count > 0 && pitch.data.All(p => Enum.IsDefined(p.shape))) return;
                        break;
                    case ParameterKind.Effects:
                        var fx = JsonSerializer.Deserialize<Effects>(value);
                        if (fx != null && (fx.Rack == null || fx.Rack.All(e => Enum.IsDefined(e.Kind)))) return;
                        break;
                }
                throw new InvalidDataException("Invalid UTV expression or rack data.");
            }
        }

        static bool CanStoreVocal(UNote note, UExpressionDescriptor descriptor) {
            bool found = false;
            foreach (var exp in note.phonemeExpressions) {
                if (exp.abbr != descriptor.abbr || exp.index is not (null or 0)) continue;
                if (found || exp.index == null || !ValidVocalValue(descriptor, exp.value)) return false;
                found = true;
            }
            return true;
        }

        static bool ValidVocalValue(UExpressionDescriptor descriptor, float value) =>
            float.IsFinite(value) && value >= descriptor.min && value <= descriptor.max &&
            (descriptor.abbr != "uvc" && descriptor.type != UExpressionType.Options || value == MathF.Truncate(value));

        bool ExecuteParameters(UCommand cmd) {
            if (cmd is TrackMixCommand { Tracks.Count:1 } mix && (mix.StoresBuiltInEffects || mix.RackSlot != null)) {
                var track = mix.Tracks[0];
                var target = new ParameterTarget(ParameterKind.Effects,TrackId(track),"");
                string old = ParameterTarget.ReadTrack(track);
                var previous = mix.RackSlot is int at ? SlotIdentity.Read(track,at) : null;
                cmd.Execute();
                steps.Add(cmd,new Step(Guid.Empty,0,0,Array.Empty<Change>(),Parameters:
                    new[] { new ParameterEdit(target,old,ParameterTarget.ReadTrack(track),
                        mix.RackSlot is int index ? new SlotEdit(index,previous,SlotIdentity.Read(track,index),
                            mix.UnloadedState,mix.ParameterChanges) : null) }));
                return true;
            }
            if (cmd is not ExpCommand expression) return false;
            var part = expression.Part;
            string? key = cmd switch {
                SetCurveCommand c => c.abbr,
                MergedSetCurveCommand { setReal:false } c => c.abbr,
                PasteCurveCommand c => c.abbr,
                ClearCurveCommand c => c.abbr,
                MaskedCurveCommand c => c.Key,
                _ => null
            };
            ParameterTarget[] targets;
            UNote?[] affected;
            if (key != null) {
                var kind = cmd is MaskedCurveCommand ? ParameterKind.Masked : ParameterKind.Curve;
                targets = new[] { new ParameterTarget(kind,PartId(part),key) };
                affected = new UNote?[] { null };
            } else if (cmd is PitchExpCommand pitch) {
                affected = cmd switch {
                    SetPitchPointsCommand set => set.Notes,
                    SetPitchPointShapeCommand shape => shape.Notes,
                    MovePitchPointCommand move => part.notes.Where(n => n.pitch.data.Contains(move.point)).ToArray(),
                    ChangePitchPointShapeCommand change => part.notes.Where(n => n.pitch.data.Contains(change.Point)).ToArray(),
                    _ => new[] { pitch.Note }
                };
                if (affected.Length == 0 || affected.Any(n => n == null)) return false;
                targets = affected.Select(n => new ParameterTarget(ParameterKind.Pitch,PartId(part),"",NoteId(n!))).ToArray();
            } else if (cmd is SetNoteExpressionCommand or SetNotesSameExpressionCommand
                    or SetPhonemeExpressionCommand or ResetExpressionsCommand) {
                affected = cmd is SetNotesSameExpressionCommand many ? many.notes.Distinct().ToArray() : [expression.Note];
                if (affected.Length == 0 || affected.Any(n => n == null)) return false;
                // v14 represents just one value at index zero. Older projects can omit the
                // index or have a value outside today's range. Keep the exact v26 form for those.
                bool compact = (cmd is SetNoteExpressionCommand { track.Singer: UTVSinger { Capabilities.FixedNoteLayout: true } } or
                        SetNotesSameExpressionCommand { track.Singer: UTVSinger { Capabilities.FixedNoteLayout: true } }) &&
                    UTVControls.TryStorageDescriptor(expression.Key, out var descriptor) &&
                    affected.All(n => CanStoreVocal(n!, descriptor));
                targets = affected.Select(n => compact
                    ? new ParameterTarget(ParameterKind.Vocal, PartId(part), expression.Key, NoteId(n!))
                    : new ParameterTarget(ParameterKind.Expressions, PartId(part), "", NoteId(n!))).ToArray();
            } else return false;
            var before = targets.Select((t,i) => t.ReadPart(part,affected[i])).ToArray();
            cmd.Execute();
            var edits = targets.Select((t,i) => new ParameterEdit(t,before[i],t.ReadPart(part,affected[i]))).ToArray();
            steps.Add(cmd,new Step(PartId(part),0,0,Array.Empty<Change>(),Parameters:edits));
            return true;
        }

        static UCommand? RestoreParameters(UProject project, Step step, Dictionary<Guid,UVoicePart> parts,
                Dictionary<Guid,UNote> notes, Dictionary<UTrack,Guid> tracks) {
            if (step.Parameters is not { } edits) return null;
            var target = edits[0].Target;
            if (edits.Any(e => e.Target.Kind != target.Kind || e.Target.Owner != target.Owner) ||
                    edits.Select(e => e.Target).Distinct().Count() != edits.Length)
                throw new InvalidDataException("Mixed UTV expression targets.");
            if (target.IsEffect) {
                var track = tracks.Single(t => t.Value == target.Owner).Key;
                var edit = edits.Single();
                var replay = edit.Slot?.Replay(track);
                void Apply(string value, bool forward) {
                    replay?.Invoke(forward);
                    var fx = JsonSerializer.Deserialize<Effects>(value)!;
                    track.MixFx = fx.Mix!;
                    track.EffectRack = fx.Rack;
                }
                return new TrackMixCommand(new[] { track },TrackMixProperty.Effects,
                    () => Apply(edit.After,true),() => Apply(edit.Before,false),"Edit track effects");
            }
            var part = parts[target.Owner];
            if (target.Kind == ParameterKind.Curve) {
                var edit = edits.Single();
                var before = JsonSerializer.Deserialize<Points>(edit.Before)!;
                var after = JsonSerializer.Deserialize<Points>(edit.After)!;
                return new MergedSetCurveCommand(project,part,target.Key,before.X,before.Y,after.X,after.Y);
            }
            if (target.Kind == ParameterKind.Masked) {
                var edit = edits.Single();
                void Apply(string value) {
                    var runs = JsonSerializer.Deserialize<List<UMaskedRun>>(value,parameterJson);
                    part.maskedCurves.RemoveAll(c => c.abbr == target.Key);
                    if (runs != null) part.maskedCurves.Add(new UMaskedCurve(target.Key) { runs = runs });
                }
                return new ExpressionReplay(part,() => Apply(edit.After),() => Apply(edit.Before));
            }
            var affected = edits.Select(e => notes[e.Target.Note!.Value]).ToArray();
            if (target.IsSetting) return new SettingReplay(part, affected, edits);
            if (target.Kind == ParameterKind.Expressions) return RestoreExpressions(project, part, affected, edits);
            if (target.Kind == ParameterKind.Vocal) {
                if (edits.Any(e => e.Target.Key != target.Key) ||
                        !UTVControls.TryStorageDescriptor(target.Key, out var descriptor))
                    throw new InvalidDataException("Invalid UTVocal expression gesture.");
                // A null value removes an override. Explicit zero remains distinguishable
                // from absence even if the original bank is no longer installed.
                var before = edits.Select(e => JsonSerializer.Deserialize<float?>(e.Before)).ToArray();
                var after = edits.Select(e => JsonSerializer.Deserialize<float?>(e.After)).ToArray();
                void Apply(float?[] values) {
                    lock (part) {
                        for (int i = 0; i < affected.Length; ++i)
                            affected[i].SetVocalExpression(descriptor, values[i]);
                    }
                }
                return new ExpressionReplay(part, () => Apply(after), () => Apply(before)) { Key = target.Key };
            }
            // Swap instances so later live drags keep their references to individual pitch points.
            UPitch[]? alternate = null;
            void Swap(bool forward) {
                lock (part) {
                    alternate ??= edits.Select(e => JsonSerializer.Deserialize<UPitch>(
                        forward ? e.After : e.Before,parameterJson)!).ToArray();
                    for (int i=0; i<affected.Length; i++)
                        (affected[i].pitch,alternate[i]) = (alternate[i],affected[i].pitch);
                }
            }
            return new ExpressionReplay(part,() => Swap(true),() => Swap(false));
        }

        sealed class ExpressionReplay : ExpCommand, IRestoredNoteEdit {
            public UVoicePart AffectedPart => Part;
            readonly Action apply, revert;
            internal ExpressionReplay(UVoicePart part,Action apply,Action revert) : base(part) {
                this.apply = apply;
                this.revert = revert;
            }
            public override void Execute() => apply();
            public override void Unexecute() => revert();
            public override string ToString() => "Edit expression";
        }
    }
}
