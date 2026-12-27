using OpenUtau.Core;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Test.TestSupport;

// Exercise unsupported-edit boundaries independently of which built-in commands have codecs.
// The model really changes so a confirmed partial save must also refresh the time projection.
internal sealed class UnrecordedTimingEdit(UProject project, double bpm) : UCommand {
    readonly BpmCommand edit = new(project, bpm);
    public override void Execute() => edit.Execute();
    public override void Unexecute() => edit.Unexecute();
    public override string ToString() => "Timing edit without a persistence codec";
}
