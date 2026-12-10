using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using YamlDotNet.RepresentationModel;

namespace OpenUtau.Core.Format {
    internal sealed partial class UtvHistory {
        internal sealed record TrackEdit(Guid Id, int Index, bool Add, Guid[] Waves) {
            internal void Verify(List<Guid> order, HashSet<Guid> present, Dictionary<Guid,WaveValue> states, bool forward) {
                bool insert = forward == Add;
                if (insert) {
                    if (Index != order.Count || order.Contains(Id)) throw new InvalidDataException("Invalid track insertion.");
                    order.Add(Id);
                    foreach (var clip in Waves) {
                        if (!present.Add(clip) || states[clip].Track != -1) throw new InvalidDataException("Invalid restored clip.");
                        states[clip] = states[clip] with { Track = Index };
                    }
                } else {
                    if (Index != order.Count - 1 || order[Index] != Id ||
                        !present.Where(id => states[id].Track == Index).ToHashSet().SetEquals(Waves))
                        throw new InvalidDataException("Track removal does not match its clips.");
                    order.RemoveAt(Index);
                    foreach (var clip in Waves) {
                        present.Remove(clip);
                        states[clip] = states[clip] with { Track = -1 };
                    }
                }
            }
        }

        bool TryTrack(TrackCommand cmd) {
            var project = cmd.project;
            var track = cmd.track;
            bool add = cmd is AddTrackCommand;
            int index = track.TrackNo;
            if (add ? index != project.tracks.Count :
                cmd is not RemoveTrackCommand || index != project.tracks.Count - 1 ||
                project.parts.Any(part => part.trackNo == index && part is not UWavePart)) return false;
            var waves = cmd is RemoveTrackCommand remove
                ? remove.removedParts.Cast<UWavePart>().Select(WaveId).ToArray() : Array.Empty<Guid>();
            if (!add && track.VstSlots.Any(slot => slot.IsLoaded))
                Vst.VstPluginManager.Inst.SaveAllStates(index);
            cmd.Execute();
            steps.Add(cmd,new Step(Guid.Empty,0,0,Array.Empty<Change>(),Track:new TrackEdit(TrackId(track),index,add,waves)));
            return true;
        }

        internal sealed record SavedTrack(Guid Id,int Index,string Yaml);
        internal SavedTrack[] InactiveTracks(UProject p,Document doc) {
            var mentioned = doc.Groups.SelectMany(group => group.Steps).Where(step => step.Track != null)
                .Select(step => step.Track!.Id).ToHashSet();
            return trackIds.Where(pair => mentioned.Contains(pair.Value) && !p.tracks.Contains(pair.Key)).Select(pair => {
                var track = pair.Key;
                track.BeforeSave();
                var node = UstxYaml.ParseTree(Yaml.DefaultSerializer.Serialize(track));
                if (track.Unknown != null)
                    foreach (var entry in track.Unknown.Entries)
                        if (!node.Children.ContainsKey(entry.Key)) node.Add(entry.Key,entry.Value);
                return new SavedTrack(pair.Value,track.TrackNo,UstxYaml.SerializeTree(node));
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
                track.TrackNo = saved.Index;
                trackIds.Add(track,saved.Id);
            }
        }
    }
}
