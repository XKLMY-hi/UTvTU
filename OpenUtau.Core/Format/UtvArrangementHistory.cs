using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format {
    internal sealed partial class UtvHistory {
        internal sealed record WaveValue(int Track, int Tick, int Skip, int Trim, int FadeIn, int FadeOut) {
            internal static WaveValue Of(UWavePart wave) => new(wave.trackNo, wave.position, wave.skip,
                wave.trim, wave.fadein, wave.fadeout);
            internal void Apply(UWavePart wave) {
                wave.trackNo = Track;
                wave.position = Tick;
                wave.skip = Skip;
                wave.trim = Trim;
                wave.fadein = FadeIn;
                wave.fadeout = FadeOut;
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
            var waves = p.parts.OfType<UWavePart>().ToLookup(w => (WaveValue.Of(w),Path.GetFileName(w.FilePath)));
            var ordered = p.parts.OfType<UWavePart>().ToArray();
            if (serializedIds != null && serializedIds.Length != ordered.Length) throw new InvalidDataException("Invalid audio identity table.");
            var explicitIds = serializedIds?.Zip(ordered).ToDictionary(i => i.First,i => i.Second);
            foreach (var pair in body["clips"]!.AsObject()) {
                var clip = pair.Value!;
                var source = body["sources"]![(string)clip["source"]!]!;
                if ((string?)source["kind"] != "audio") continue;
                var resource = body["resources"]![(string)source["resource"]!]!;
                var state = new WaveValue(Array.IndexOf(order,Guid.Parse((string)clip["track"]!)),
                    (int)clip["tick"]!, (int)clip["skip_ticks"]!, (int)clip["trim_ticks"]!,
                    (int)clip["fadein_ticks"]!, (int)clip["fadeout_ticks"]!);
                var matches = waves[(state,(string)resource["sha256"]!)].ToArray();
                Guid id = Guid.Parse(pair.Key);
                if (explicitIds != null) {
                    if (!explicitIds.TryGetValue(id,out var wave) || !matches.Contains(wave))
                        throw new InvalidDataException("Audio identity table differs from arrangement.");
                    waveIds.Add(wave,id);
                } else if (matches.Length == 1) {
                    waveIds.Add(matches[0],id);
                } else {
                    // Older files can contain indistinguishable clips and no audio history.
                    // Keep the content readable and offer USTXP as the lossless save fallback.
                    unsupported = true;
                }
            }
            if (!unsupported && waveIds.Count != p.parts.OfType<UWavePart>().Count()) throw new InvalidDataException("Incomplete audio clip map.");
        }

        bool ExecuteArrangement(UCommand cmd) {
            if (cmd is PartCommand { part: UWavePart wave } &&
                cmd is (MovePartCommand or ResizeWavePartCommand or PartFadeInCommand or PartFadeOutCommand)) {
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
