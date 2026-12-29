using System;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core;

public sealed class SetTrackAutomationCommand : UCommand {
    public UTrack Track { get; }
    internal readonly UTrackAutomation Before, After;
    public SetTrackAutomationCommand(UTrack track, UTrackAutomation after) : this(track, track.Automation, after) { }

    internal SetTrackAutomationCommand(UTrack track, UTrackAutomation before, UTrackAutomation after) {
        Track = track ?? throw new ArgumentNullException(nameof(track));
        Before = before ?? throw new ArgumentNullException(nameof(before));
        After = after ?? throw new ArgumentNullException(nameof(after));
    }

    public override bool AffectsSynthesis => false;
    public override ValidateOptions ValidateOptions => new() { SkipTiming = true, SkipPhonemizer = true };
    public override void Execute() => Track.Automation = After;
    public override void Unexecute() => Track.Automation = Before;
    public override string ToString() => $"Edit automation on {Track.TrackName}";
}
