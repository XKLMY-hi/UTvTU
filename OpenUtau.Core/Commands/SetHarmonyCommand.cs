using System;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core;

public sealed class SetHarmonyCommand : KeyCommand {
    internal UChordChart Before { get; }
    internal UChordChart After { get; }

    public SetHarmonyCommand(UProject project, int key, UChordChart chart)
        : this(project, project.key, key, project.Harmony, chart) { }

    internal SetHarmonyCommand(UProject project, int beforeKey, int afterKey,
            UChordChart before, UChordChart after) : base(project, beforeKey, afterKey) {
        Before = before ?? throw new ArgumentNullException(nameof(before));
        After = after ?? throw new ArgumentNullException(nameof(after));
    }

    public override void Execute() {
        base.Execute();
        project.Harmony = After;
    }
    public override void Unexecute() {
        base.Unexecute();
        project.Harmony = Before;
    }
    public override string ToString() => "Change key, scale and chords";
}
