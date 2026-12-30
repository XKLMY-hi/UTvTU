using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using YamlDotNet.RepresentationModel;

namespace OpenUtau.Core.Format {
    internal sealed partial class UtvHistory {
        internal sealed record TrackEdit(Guid Id, int Index, bool Add, Guid[] Waves, Guid? Neighbor = null, bool Swap = false, Guid[]? Voices = null) {
            internal void Verify(List<Guid> order, HashSet<Guid> present, Dictionary<Guid,WaveValue> states, bool forward) {
                var previous = order.ToArray();
                var owners = present.ToDictionary(clip => clip, clip => previous[states[clip].Track]);
                bool insert = forward == Add;
                if (Swap) {
                    var left = forward ? Id : Neighbor;
                    var right = forward ? Neighbor : Id;
                    if (Index < 0 || Index + 1 >= order.Count || order[Index] != left || order[Index + 1] != right)
                        throw new InvalidDataException("Track neighbors differ from recorded order.");
                    order.Reverse(Index, 2);
                } else if (insert) {
                    if (Index < 0 || Index > order.Count || (Index < order.Count ? (Guid?)order[Index] : null) != Neighbor || order.Contains(Id)) throw new InvalidDataException("Invalid track insertion.");
                    order.Insert(Index, Id);
                    foreach (var clip in Waves) {
                        if (!present.Add(clip) || states[clip].Track != -1) throw new InvalidDataException("Invalid restored clip.");
                        states[clip] = states[clip] with { Track = Index };
                    }
                } else {
                    if (Index < 0 || Index >= order.Count || order[Index] != Id || (Index + 1 < order.Count ? (Guid?)order[Index + 1] : null) != Neighbor ||
                        !present.Where(id => states[id].Track == Index).ToHashSet().SetEquals(Waves))
                        throw new InvalidDataException("Track removal does not match its clips.");
                    order.RemoveAt(Index);
                    foreach (var clip in Waves) {
                        present.Remove(clip);
                        states[clip] = states[clip] with { Track = -1 };
                    }
                }
                foreach (var (clip, owner) in owners) {
                    if (present.Contains(clip)) states[clip] = states[clip] with { Track = order.IndexOf(owner) };
                }
            }
        }

        bool TryTrack(TrackCommand cmd) {
            var project = cmd.project;
            var track = cmd.track;
            bool add = cmd is AddTrackCommand;
            int index = track.TrackNo;
            if (cmd is SetTrackSoundCommand or TrackChangeSingerCommand or TrackChangePhonemizerCommand or TrackChangeRenderSettingCommand) {
                if ((uint)index >= project.tracks.Count || !ReferenceEquals(project.tracks[index], track)) return false;
                var kind = cmd switch {
                    SetTrackSoundCommand => TrackSourceKind.Sound,
                    TrackChangeSingerCommand => TrackSourceKind.Singer,
                    TrackChangePhonemizerCommand => TrackSourceKind.Phonemizer,
                    _ => TrackSourceKind.Renderer,
                };
                var before = TrackSourceState.Read(track);
                cmd.Execute();
                var source = new TrackSourceEdit(TrackId(track), kind, before, TrackSourceState.Read(track));
                if (source.CanPersist())
                    steps.Add(cmd, new Step(Guid.Empty, 0, 0, Array.Empty<Change>(), Source: source));
                return true;
            }
            if (cmd is MoveTrackCommand move) {
                int left = move.index;
                if (left < 0 || left + 1 >= project.tracks.Count) return false;
                var edit = new TrackEdit(TrackId(project.tracks[left]),left,false,Array.Empty<Guid>(),TrackId(project.tracks[left + 1]),true);
                cmd.Execute();
                steps.Add(cmd,new Step(Guid.Empty,0,0,Array.Empty<Change>(),Track:edit));
                return true;
            }
            if (add ? index < 0 || index > project.tracks.Count :
                cmd is not RemoveTrackCommand || index < 0 || index >= project.tracks.Count ||
                project.parts.Any(part => part.trackNo == index && part is not (UWavePart or UVoicePart))) return false;
            int adjacent = add ? index : index + 1;
            Guid? neighbor = adjacent < project.tracks.Count ? TrackId(project.tracks[adjacent]) : null;
            var waves = cmd is RemoveTrackCommand remove
                ? remove.removedParts.OfType<UWavePart>().Select(WaveId).ToArray() : Array.Empty<Guid>();
            var voices = cmd is RemoveTrackCommand deletion ? deletion.removedParts.OfType<UVoicePart>().Select(PartId).ToArray() : null;
            if (!add && track.VstSlots.Any(slot => slot.IsLoaded))
                Vst.VstPluginManager.Inst.SaveAllStates(track);
            cmd.Execute();
            steps.Add(cmd,new Step(Guid.Empty,0,0,Array.Empty<Change>(),Track:new TrackEdit(TrackId(track),index,add,waves,neighbor,Voices:voices is { Length: > 0 } ? voices : null)));
            return true;
        }

        internal sealed record SavedTrack(Guid Id,int Index,string Yaml,
            [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
            UTrackAutomation? Automation = null,
            [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
            TrackRouting? Routing = null);
        internal SavedTrack[] InactiveTracks(UProject p,Document doc) {
            var mentioned = doc.Groups.SelectMany(group => group.Steps).Where(step => step.Track != null)
                .Select(step => step.Track!.Id).ToHashSet();
            return trackIds.Where(pair => mentioned.Contains(pair.Value) && !p.tracks.Contains(pair.Key)).Select(pair => {
                var track = pair.Key;
                var colors = track.VoiceColorNames;
                track.BeforeSave();
                if (track.Singer?.Found != true) {
                    track.VoiceColorNames = colors;
                    track.singer ??= track.Singer?.Name;
                }
                var node = UstxYaml.ParseTree(Yaml.DefaultSerializer.Serialize(track));
                if (track.Unknown != null)
                    foreach (var entry in track.Unknown.Entries)
                        if (!node.Children.ContainsKey(entry.Key)) node.Add(entry.Key,entry.Value);
                return new SavedTrack(pair.Value,track.TrackNo,UstxYaml.SerializeTree(node),
                    track.Automation.IsEmpty ? null : track.Automation,
                    track.Routing.IsDirect ? null : track.Routing);
            }).ToArray();
        }
        void RestoreTracks(UProject p,SavedTrack[]? inactive) {
            if (inactive == null) return;
            var used = trackIds.Values.ToHashSet();
            foreach (var saved in inactive) {
                if (!used.Add(saved.Id) || saved.Index < 0) throw new InvalidDataException("Invalid retained track.");
                var track = Yaml.DefaultDeserializer.Deserialize<UTrack>(saved.Yaml);
                var bare = UstxYaml.ParseTree(Yaml.DefaultSerializer.Serialize(track));
                foreach (var entry in UstxYaml.ParseTree(saved.Yaml).Children) {
                    if (!bare.Children.ContainsKey(entry.Key)) {
                        track.Unknown ??= new UnknownYaml();
                        track.Unknown.Add(entry.Key.ToString(),entry.Value);
                    }
                }
                track.AfterLoad(p);
                track.Automation = saved.Automation ?? UTrackAutomation.Empty;
                track.Routing = saved.Routing ?? TrackRouting.Direct;
                track.TrackNo = saved.Index;
                trackIds.Add(track,saved.Id);
            }
        }
    }
}
