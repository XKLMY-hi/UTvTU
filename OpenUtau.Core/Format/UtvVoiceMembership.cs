using System;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format {
    internal sealed partial class UtvHistory {
        internal sealed record VoiceMembership(Guid Part, Guid Owner, bool Add);
        internal sealed record VoicePosition(int Track, int Tick);
        internal sealed record VoiceMove(Guid Part, VoicePosition Before, VoicePosition After);

        bool ExecuteVoiceMembership(UCommand cmd) {
            if (cmd is ResizeVoicePartCommand { FromStart: false } trim) {
                // Extending the end can be one step of a larger paste or note edit.
                int length = trim.part.Duration;
                trim.Execute();
                steps.Add(cmd, new Step(PartId(trim.part), length, trim.part.Duration, []));
                return true;
            }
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
        // One left-edge drag can touch several parts and hundreds of curve points per frame.
        // Encode the final shift once per part using existing v12 move, note and curve steps.
        // A mixed command group must never infer earlier curve data from its final state.
        bool CompleteLeadingEdgeDrag(UCommandGroup group) {
            if (group.Commands.Count == 0 || !group.Commands.All(c => c is ResizeVoicePartCommand { FromStart: true }))
                return false;
            var result = new List<Step>();
            foreach (var changes in group.Commands.Cast<ResizeVoicePartCommand>().GroupBy(c => c.part)) {
                var part = changes.Key;
                var id = PartId(part);
                int delta = changes.Sum(c => c.Delta);
                result.Add(new Step(Guid.Empty, 0, 0, [], Move: new VoiceMove(id,
                    new(part.trackNo, part.position + delta), new(part.trackNo, part.position))));
                result.Add(new Step(id, part.Duration - delta, part.Duration,
                    part.notes.Select(note => {
                        var after = Value.Of(note);
                        return new Change(NoteId(note), after with { Tick = after.Tick - delta }, after);
                    }).ToArray()));

                if (!part.VocalTakes.IsEmpty) {
                    result.Add(new Step(Guid.Empty, 0, 0, [], Takes: new TakeEdit(id,
                        References(VocalTake.Shift(part.VocalTakes, -delta)), References(part.VocalTakes))));
                }

                void RecordCurve(ParameterKind kind, string key, string before) {
                    var target = new ParameterTarget(kind, id, key);
                    result.Add(new Step(id, 0, 0, [], Parameters:
                        [new ParameterEdit(target, before, target.ReadPart(part, null))]));
                }
                foreach (var curve in part.curves.Where(c => c.xs.Count > 0)) {
                    var before = new Points(curve.xs.Select(x => x - delta).ToArray(), curve.ys.ToArray());
                    RecordCurve(ParameterKind.Curve, curve.abbr, JsonSerializer.Serialize(before));
                }
                foreach (var curve in part.maskedCurves.Where(c => !c.IsEmpty)) {
                    var runs = curve.runs.Select(run => new UMaskedRun { x = run.x - delta, ys = run.ys });
                    RecordCurve(ParameterKind.Masked, curve.abbr, JsonSerializer.Serialize(runs, parameterJson));
                }
            }
            completed.Add(group, new Gesture(group.NameKey, result.ToArray()));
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
