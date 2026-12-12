using System;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format {
    internal sealed partial class UtvHistory {
        internal sealed record VoiceMembership(Guid Part, Guid Owner, bool Add);
        bool ExecuteVoiceMembership(UCommand cmd) {
            if (cmd is not PartCommand { part: UVoicePart part } edit || cmd is not (AddPartCommand or RemovePartCommand)) return false;
            var membership = new VoiceMembership(PartId(part),TrackId(edit.project.tracks[part.trackNo]),cmd is AddPartCommand);
            cmd.Execute();
            steps.Add(cmd,new Step(Guid.Empty,0,0,Array.Empty<Change>(),Voice:membership));
            return true;
        }
        UCommand? RestoreVoiceMembership(UProject project,Step step) {
            if (step.Voice is not { } voice) return null;
            var part = parts.Single(p => p.Value == voice.Part).Key;
            var track = trackIds.Single(t => t.Value == voice.Owner).Key;
            // Archived parts have a neutral ordinal; resolve it from the owner's stable identity.
            part.trackNo = project.tracks.IndexOf(track);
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
