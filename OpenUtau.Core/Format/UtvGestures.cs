using System.Collections.Generic;

namespace OpenUtau.Core.Format {
    internal sealed partial class UtvHistory {
        internal bool CanPersist(UCommandGroup group) => completed.TryGetValue(group, out _);

        // Freeze the portable gesture before the live undo queue merges commands.
        // A gesture without a replay codec defines a new snapshot boundary.
        internal void CompleteGesture(UCommandGroup group) {
            if (CompleteLeadingEdgeDrag(group)) return;
            var result = new List<Step>();
            UCommand? previous = null;
            foreach (var cmd in group.Commands) {
                if (!steps.TryGetValue(cmd, out var next)) {
                    // A later branch may remove this group from the redo stack
                    // after its timing changes reached a partial snapshot.
                    ImportedTiming = true;
                    return;
                }
                if (previous != null && (previous.GetType() == cmd.GetType() ||
                        previous is ResizeNoteCommand or VibratoLengthCommand && cmd is ResizeNoteCommand or VibratoLengthCommand) &&
                        CombineDrag(cmd, result[^1], next) is { } combined) {
                    result[^1] = combined;
                } else {
                    result.Add(next);
                }
                previous = cmd;
            }
            completed.Add(group, new Gesture(group.NameKey, result.ToArray()));
            foreach (var cmd in group.Commands) steps.Remove(cmd);
            if (result.Count == 1 && result[0].Mix != null) group.Merge();
            if (result.Count == 1 && result[0].Master is { } output && group.Commands.Count > 1 &&
                group.Commands[0] is SetMasterOutputCommand first) {
                group.Commands.Clear();
                group.Commands.Add(new SetMasterOutputCommand(first.Project, output.Before, output.After));
            }
        }

        static Step? CombineDrag(UCommand cmd, Step first, Step next) {
            // Keep discontinuities visible to the history validator.
            if (first.Master is { } initialGain && next.Master is { } finalGain && initialGain.After == finalGain.Before)
                return first with { Master = initialGain with { After = finalGain.After } };
            if (first.Parameters is { } startValues && next.Parameters is { } endValues &&
                    startValues.Length == endValues.Length) {
                var edits = new ParameterEdit[startValues.Length];
                for (int i = 0; i < edits.Length; i++) {
                    if (startValues[i].Slot != null || endValues[i].Slot != null) return null;
                    if (startValues[i].Target != endValues[i].Target || startValues[i].After != endValues[i].Before) return null;
                    edits[i] = startValues[i] with { After = endValues[i].After };
                }
                return first with { Parameters = edits };
            }
            if (first.Move is { } move && next.Move is { } destination &&
                    move.Part == destination.Part && move.After == destination.Before)
                return first with { Move = move with { After = destination.After } };
            if (cmd is MoveNoteCommand or ResizeNoteCommand or VibratoLengthCommand or ResizeVoicePartCommand &&
                    first.Part == next.Part && first.AfterLength == next.BeforeLength &&
                    first.Notes.Length == next.Notes.Length) {
                var changes = new Change[first.Notes.Length];
                for (int i = 0; i < changes.Length; i++) {
                    var a = first.Notes[i];
                    var b = next.Notes[i];
                    if (a.Id != b.Id || a.After != b.Before || a.AfterTicks != b.BeforeTicks || a.AfterVibrato != b.BeforeVibrato) return null;
                    changes[i] = a with { After = b.After, AfterTicks = b.AfterTicks, AfterVibrato = b.AfterVibrato };
                }
                return first with { AfterLength = next.AfterLength, Notes = changes };
            }
            if (first.Wave is { } wave && next.Wave is { } end &&
                    wave.Clip == end.Clip && wave.After == end.Before) {
                return first with { Wave = wave with { After = end.After } };
            }
            if (first.Property is TrackMixProperty.Volume or TrackMixProperty.Pan &&
                    first.Property == next.Property && first.Mix is { } start && next.Mix is { } finish &&
                    start.Length == finish.Length) {
                var mix = new MixEdit[start.Length];
                for (int i = 0; i < mix.Length; i++) {
                    if (start[i].Track != finish[i].Track || start[i].After != finish[i].Before) return null;
                    mix[i] = start[i] with { After = finish[i].After };
                }
                return first with { Mix = mix };
            }
            return null;
        }
    }
}
