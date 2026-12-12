using System;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format {
    internal sealed partial class UtvHistory {
        internal sealed record VoiceMembership(Guid Part, Guid Owner, bool Add);
        internal sealed record VoicePosition(int Track, int Tick);
        internal sealed record VoiceMove(Guid Part, VoicePosition Before, VoicePosition After);

        bool ExecuteVoiceMembership(UCommand cmd) {
            if (cmd is MovePartCommand { part: UVoicePart moving } move) {
                var change = new VoiceMove(PartId(moving),new(move.oldTrackNo, move.oldPos),new(move.newTrackNo, move.newPos));
                cmd.Execute();
                steps.Add(cmd,new Step(Guid.Empty,0,0,Array.Empty<Change>(),Move:change));
                return true;
            }
            if (cmd is not PartCommand { part: UVoicePart part } edit || cmd is not (AddPartCommand or RemovePartCommand)) return false;
            var membership = new VoiceMembership(PartId(part),TrackId(edit.project.tracks[part.trackNo]),cmd is AddPartCommand);
            cmd.Execute();
            steps.Add(cmd,new Step(Guid.Empty,0,0,Array.Empty<Change>(),Voice:membership));
            return true;
        }
        UCommand? RestoreVoiceMembership(UProject project,Step step) {
            if (step.Move is { } move) {
                var moving = parts.Single(p => p.Value == move.Part).Key;
                return new MovePartCommand(project,moving,move.After.Tick,move.After.Track,move.Before.Tick,move.Before.Track);
            }
            if (step.Voice is not { } voice) return null;
            var part = parts.Single(p => p.Value == voice.Part).Key;
            var track = trackIds.Single(t => t.Value == voice.Owner).Key;
            // Resolve the ordinal only on insertion. The part may have moved since this gesture.
            return new VoiceReplay(project,part,track,voice.Add);
        }
        sealed class VoiceReplay : PartCommand {
            readonly UTrack owner;
            readonly bool add;
            internal VoiceReplay(UProject project,UVoicePart part,UTrack owner,bool add) : base(project,part) { this.owner=owner; this.add=add; }
            void Apply(bool insert) {
                if (insert) { part.trackNo=project.tracks.IndexOf(owner); project.parts.Add(part); }
                else project.parts.Remove(part);
            }
            public override void Execute() => Apply(add);
            public override void Unexecute() => Apply(!add);
            public override string ToString() => "Edit singing clip membership";
        }
    }
}
