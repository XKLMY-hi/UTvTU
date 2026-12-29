using OpenUtau.Core.Ustx;

namespace OpenUtau.Core;

public sealed class SetMasterOutputCommand : UCommand {
    public UProject Project { get; }
    public MasterOutput Before { get; }
    public MasterOutput After { get; }

    public SetMasterOutputCommand(UProject project, MasterOutput value) : this(project, project.Master, value) { }

    internal SetMasterOutputCommand(UProject project, MasterOutput before, MasterOutput after) {
        before.Validate();
        after.Validate();
        Project = project;
        Before = before;
        After = after;
    }

    public override bool AffectsSynthesis => false;
    public override ValidateOptions ValidateOptions => new() { SkipTiming = true, SkipPhonemizer = true };
    public override void Execute() => Project.Master = After;
    public override void Unexecute() => Project.Master = Before;
    public override string ToString() => "Change master output";
}
