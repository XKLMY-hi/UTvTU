using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format {
    internal sealed partial class UtvHistory {
        internal sealed record WaveValue(int Track, int Tick, int Skip, int Trim, int FadeIn, int FadeOut,
                UAudioEdit? Audio = null) {
            internal static WaveValue Of(UWavePart wave) => new(wave.trackNo, wave.position, wave.skip,
                wave.trim, wave.fadein, wave.fadeout, wave.audio);
            internal void Apply(UWavePart wave) {
                wave.trackNo = Track;
                wave.position = Tick;
                wave.skip = Skip;
                wave.trim = Trim;
                wave.fadein = FadeIn;
                wave.fadeout = FadeOut;
                wave.audio = Audio;
            }
        }
        internal sealed record WaveEdit(Guid Clip, WaveValue Before, WaveValue After);
        internal sealed record MixValue(double Volume, double Pan, bool Mute, bool Solo) {
            internal static MixValue Of(UTrack track) => new(track.Volume, track.Pan, track.Mute, track.Solo);
            internal void Apply(UTrack track) {
                track.Volume = Volume;
                track.Pan = Pan;
                track.Mute = Mute;
                track.Solo = Solo;
            }
        }
        internal sealed record MixEdit(Guid Track, MixValue Before, MixValue After);
        Dictionary<UWavePart, Guid> waveIds = new();
        Dictionary<UTrack, Guid> trackIds = new();
        internal Guid WaveId(UWavePart wave) => Identity(waveIds, wave);
        internal Guid TrackId(UTrack track) => Identity(trackIds, track);

        void BindArrangement(UProject p, JsonObject body, Guid[]? serializedIds) {
            var order = body["order"]!.AsArray().Select(n => Guid.Parse((string)n!)).ToArray();
            if (order.Length != p.tracks.Count || order.Distinct().Count() != order.Length)
                throw new InvalidDataException("Invalid UTV track order.");
            for (int i = 0; i < order.Length; i++) trackIds.Add(p.tracks[i], order[i]);
            var waves = p.parts.OfType<UWavePart>().ToLookup(w =>
                (WaveValue.Of(w), w.IsLiveInstrument ? w.instrument!.InstanceId.ToString() : Path.GetFileName(w.FilePath)));
            var ordered = p.parts.OfType<UWavePart>().ToArray();
            if (serializedIds != null && serializedIds.Length != ordered.Length) throw new InvalidDataException("Invalid audio identity table.");
            var explicitIds = serializedIds?.Zip(ordered).ToDictionary(i => i.First,i => i.Second);
            foreach (var pair in body["clips"]!.AsObject()) {
                var clip = pair.Value!;
                var source = body["sources"]![(string)clip["source"]!]!;
                bool live = (string?)source["kind"] == "midi" && source["utvtu_instance"] != null;
                if (!live && (string?)source["kind"] != "audio") continue;
                string key = live ? (string)source["utvtu_instance"]! :
                    (string)body["resources"]![(string)source["resource"]!]!["sha256"]!;
                var state = new WaveValue(Array.IndexOf(order,Guid.Parse((string)clip["track"]!)),
                    (int)clip["tick"]!, (int)clip["skip_ticks"]!, (int)clip["trim_ticks"]!,
                    (int)clip["fadein_ticks"]!, (int)clip["fadeout_ticks"]!,
                    clip["utvtu_audio"]?.Deserialize<UAudioEdit>());
                var matches = waves[(state,key)].ToArray();
                Guid id = Guid.Parse(pair.Key);
                if (explicitIds != null) {
                    if (!explicitIds.TryGetValue(id,out var wave) || !matches.Contains(wave))
                        throw new InvalidDataException("Audio identity table differs from arrangement.");
                    waveIds.Add(wave,id);
                } else if (matches.Length == 1) {
                    waveIds.Add(matches[0],id);
                } else {
                    // Older files can contain indistinguishable clips and no audio history.
                    // Keep the content readable without guessing which clip an edit targets.
                    unsupported = true;
                }
            }
            if (!unsupported && waveIds.Count != p.parts.OfType<UWavePart>().Count()) throw new InvalidDataException("Incomplete audio clip map.");
        }

        bool ExecuteArrangement(UCommand cmd) {
            if (cmd is TrackCommand trackCommand && TryTrack(trackCommand)) return true;
            if (cmd is PartCommand { part: UWavePart member } &&
                (cmd is AddPartCommand or RemovePartCommand || cmd is ReplacePartCommand { newPart: UWavePart })) {
                Guid? removed = cmd is AddPartCommand ? null : WaveId(member);
                Guid? added = cmd is ReplacePartCommand replace ? WaveId((UWavePart)replace.newPart) :
                    cmd is AddPartCommand ? WaveId(member) : null;
                cmd.Execute();
                steps.Add(cmd,new Step(Guid.Empty,0,0,Array.Empty<Change>(),Membership:new Membership(removed,added)));
                return true;
            }
            if (cmd is PartCommand { part: UWavePart wave } &&
                cmd is (MovePartCommand or ResizeWavePartCommand or PartFadeInCommand or PartFadeOutCommand or SetAudioClipCommand)) {
                var before = WaveValue.Of(wave);
                cmd.Execute();
                steps.Add(cmd,new Step(Guid.Empty,0,0,Array.Empty<Change>(),
                    Wave: new WaveEdit(WaveId(wave),before,WaveValue.Of(wave))));
                return true;
            }
            if (cmd is TrackMixCommand mix && mix.Property is (TrackMixProperty.Volume or TrackMixProperty.Pan or TrackMixProperty.Mute or TrackMixProperty.Solo)) {
                var before = mix.Tracks.Select(MixValue.Of).ToArray();
                cmd.Execute();
                var edits = mix.Tracks.Select((t,i) => new MixEdit(TrackId(t),before[i],MixValue.Of(t))).ToArray();
                steps.Add(cmd,new Step(Guid.Empty,0,0,Array.Empty<Change>(),Mix: edits,Property: mix.Property));
                return true;
            }
            return false;
        }

        static void VerifyArrangement(Step step, bool forward, Dictionary<Guid,WaveValue> waves,
            Dictionary<Guid,MixValue> tracks, int trackCount) {
            if (step.Wave is { } wave && step.Mix == null) {
                var next = forward ? wave.After : wave.Before;
                if (waves[wave.Clip] != (forward ? wave.Before : wave.After) || next.Track < 0 || next.Track >= trackCount)
                    throw new InvalidDataException("Invalid audio history transition.");
                next.Audio?.Validate();
                if (wave.Before.Audio?.Warp != wave.After.Audio?.Warp)
                    throw new InvalidDataException("A stretch must replace the decoded clip atomically.");
                waves[wave.Clip] = next;
                return;
            }
            if (step.Wave != null || step.Mix == null || step.Property is not
                (TrackMixProperty.Volume or TrackMixProperty.Pan or TrackMixProperty.Mute or TrackMixProperty.Solo))
                throw new InvalidDataException("Unsupported mixer history.");
            foreach (var change in step.Mix) {
                if (tracks[change.Track] != (forward ? change.Before : change.After))
                    throw new InvalidDataException("Invalid mixer history transition.");
                tracks[change.Track] = forward ? change.After : change.Before;
            }
        }

        UCommand? RestoreArrangement(UProject project, Step step) {
            if (step.Track is { } trackEdit) {
                var track = trackIds.Single(pair => pair.Value == trackEdit.Id).Key;
                if (trackEdit.Swap) return new MoveTrackCommand(project,track,trackEdit.Index);
                if (trackEdit.Add) return new AddTrackCommand(project,track);
                return new RemoveTrackCommand(project,track) {
                    removedParts = trackEdit.Waves.Select(id => (UPart)waveIds.Single(pair => pair.Value == id).Key)
                        .Concat((trackEdit.Voices ?? Array.Empty<Guid>()).Select(id => (UPart)parts.Single(pair => pair.Value == id).Key)).ToList()
                };
            }
            if (step.Membership is { } membership) {
                UWavePart Find(Guid id) => waveIds.Single(pair => pair.Value == id).Key;
                if (membership.Removed is Guid removed)
                    return membership.Added is Guid replacement
                        ? new ReplacePartCommand(project,Find(removed),Find(replacement))
                        : new RemovePartCommand(project,Find(removed));
                return new AddPartCommand(project,Find(membership.Added!.Value));
            }
            if (step.Wave is { } wave)
                return new WaveReplay(project,waveIds.Single(x => x.Value == wave.Clip).Key,wave);
            if (step.Mix is not { } edits) return null;
            var targets = edits.Select(edit => trackIds.Single(x => x.Value == edit.Track).Key).ToArray();
            void Apply(bool forward) {
                for (int i=0;i<edits.Length;i++) (forward ? edits[i].After : edits[i].Before).Apply(targets[i]);
                TrackMixCommands.RefreshMuted(project.tracks);
            }
            return new TrackMixCommand(targets,step.Property!.Value,() => Apply(true),() => Apply(false),"Edit track mix");
        }

        internal sealed record Membership(Guid? Removed, Guid? Added) {
            internal void Verify(HashSet<Guid> present, Dictionary<Guid,WaveValue> all, bool forward) {
                var remove = forward ? Removed : Added;
                var add = forward ? Added : Removed;
                if ((remove == null && add == null) || (remove is Guid r && (!all.ContainsKey(r) || !present.Remove(r))) ||
                    (add is Guid a && (!all.ContainsKey(a) || !present.Add(a))))
                    throw new InvalidDataException("Invalid audio clip membership transition.");
            }
        }

        internal sealed record Dormant(Guid Id,string Hash,string Name,string Comment,double Milliseconds,WaveValue Value,string? ExtraYaml = null,UInstrumentClip? Instrument = null) {
            internal static Dormant Capture(Guid id,string hash,UWavePart wave) {
                string? extras = null;
                if (wave.Unknown is { IsEmpty:false } unknown) {
                    var mapping = new YamlDotNet.RepresentationModel.YamlMappingNode();
                    foreach (var entry in unknown.Entries) mapping.Add(entry.Key,entry.Value);
                    extras = UstxYaml.SerializeTree(mapping);
                }
                return new Dormant(id,hash,wave.name,wave.comment,wave.fileDurationMs,WaveValue.Of(wave),extras,wave.instrument);
            }
        }
        internal IEnumerable<(Guid Id,UWavePart Wave)> Retained(UProject p, Document doc) {
            var referenced = doc.Groups.SelectMany(g => g.Steps).Where(s => s.Membership != null)
                .SelectMany(s => new[]{s.Membership!.Removed,s.Membership.Added}).Where(id => id.HasValue).ToHashSet();
            foreach (var step in doc.Groups.SelectMany(g => g.Steps))
                if (step.Track != null) foreach (var id in step.Track.Waves) referenced.Add(id);
            return waveIds.Where(pair => referenced.Contains(pair.Value) && !p.parts.Contains(pair.Key))
                .Select(pair => (pair.Value,pair.Key));
        }
        void RestoreDormant(UProject p,JsonObject body,Dormant[]? records) {
            if (records == null) return;
            var hashes = body["resources"]!.AsObject().Select(r => (string?)r.Value?["sha256"]).ToHashSet();
            var used = waveIds.Values.ToHashSet();
            foreach (var r in records) {
                bool live = r.Instrument?.Live == true;
                if (!used.Add(r.Id) || (live ? r.Hash != string.Empty :
                    r.Hash.Length != 64 || !r.Hash.All(Uri.IsHexDigit) || !hashes.Contains(r.Hash))
                    || r.Value.Track < -1 || r.Value.Track >= trackIds.Count)
                    throw new InvalidDataException("Invalid retained audio reference.");
                string relative = live ? string.Empty : "media/" + r.Hash;
                var wave = new UWavePart { relativePath=relative, instrument=r.Instrument, fileDurationMs=r.Milliseconds, comment=r.Comment };
                if (r.ExtraYaml != null) {
                    wave.Unknown = new UnknownYaml();
                    foreach (var entry in UstxYaml.ParseTree(r.ExtraYaml).Children)
                        wave.Unknown.Add(entry.Key.ToString(),entry.Value);
                }
                r.Value.Apply(wave);
                if (!live) {
                    var path = Path.Combine(Path.GetDirectoryName(p.FilePath)!,relative);
                    if (File.Exists(path)) {
                        using var stream = File.OpenRead(path);
                        if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant() != r.Hash)
                            throw new InvalidDataException("Retained media checksum mismatch.");
                    }
                    wave.FilePath = Path.GetFullPath(path);
                }
                wave.LoadRetained(p);
                wave.name = r.Name;
                waveIds.Add(wave,r.Id);
            }
        }

        sealed class WaveReplay : PartCommand {
            readonly UWavePart wave;
            readonly WaveEdit edit;
            internal WaveReplay(UProject project,UWavePart wave,WaveEdit edit) : base(project,wave) {
                this.wave = wave;
                this.edit = edit;
            }
            public override void Execute() => edit.After.Apply(wave);
            public override void Unexecute() => edit.Before.Apply(wave);
            public override string ToString() => "Edit audio clip";
        }
    }
}
