using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core;

public sealed class SetSectionsCommand : ProjectCommand {
    internal readonly USection[] Before, After;

    public SetSectionsCommand(UProject project, IEnumerable<USection> sections)
        : this(project, project.sections, sections.OrderBy(s => s.Start).ThenBy(s => s.End).ToArray()) { }

    internal SetSectionsCommand(UProject project, USection[] before, USection[] after) : base(project) {
        USection.Validate(before);
        USection.Validate(after);
        Before = before.ToArray();
        After = after.ToArray();
    }
    public override ValidateOptions ValidateOptions => new() { SkipTiming = true, SkipPhonemizer = true };
    public override void Execute() => project.sections = After.ToArray();
    public override void Unexecute() => project.sections = Before.ToArray();
    public override string ToString() => "Edit sections";
}
