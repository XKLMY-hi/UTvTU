using System.Collections.Immutable;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core;

// Storing/renaming versions never changes the performance being played.
internal sealed class SetVocalTakesCommand : UCommand {
    internal readonly UVoicePart Part;
    internal readonly ImmutableArray<VocalTake> Before, After;

    internal SetVocalTakesCommand(UVoicePart part, ImmutableArray<VocalTake> before, ImmutableArray<VocalTake> after) =>
        (Part, Before, After) = (part, before, after);

    public override bool AffectsSynthesis => false;
    public override ValidateOptions ValidateOptions => new() { SkipTiming = true, Part = Part, SkipPhonemizer = true, SkipPhoneme = true };
    public override void Execute() => Part.VocalTakes = After;
    public override void Unexecute() => Part.VocalTakes = Before;
    public override string ToString() => "Edit vocal versions";
}
