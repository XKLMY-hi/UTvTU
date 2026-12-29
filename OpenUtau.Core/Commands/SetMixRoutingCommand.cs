using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core;

/// <summary>One atomic change can remove a bus and restore all its inputs on undo.</summary>
public sealed class SetMixRoutingCommand : UCommand {
    internal sealed record Feed(UTrack Track, TrackRouting Before, TrackRouting After);
    internal readonly UProject Project;
    internal readonly MixBusBank Before, After;
    internal readonly Feed[] Feeds;
    public bool HasChanges => !Before.Same(After) || Feeds.Length > 0;

    public SetMixRoutingCommand(UProject project, MixBusBank bank, IReadOnlyDictionary<UTrack, TrackRouting>? changes = null) {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(bank);
        Project = project;
        Before = project.MixBuses;
        After = bank;
        if (changes != null && changes.Keys.Any(t => !project.tracks.Contains(t)))
            throw new ArgumentException("Only active tracks can be routed.");
        var feeds = new List<Feed>();
        foreach (var track in project.tracks) {
            TrackRouting routing;
            if (changes != null && changes.TryGetValue(track, out var changed)) routing = changed;
            else {
                routing = track.Routing;
                foreach (var old in Before.Buses)
                    if (bank.Find(old.Id) == null) routing = routing.Without(old.Id);
            }
            bank.Validate(routing);
            if (!track.Routing.Same(routing)) feeds.Add(new(track, track.Routing, routing));
        }
        Feeds = feeds.ToArray();
    }

    internal SetMixRoutingCommand(UProject project, MixBusBank before, MixBusBank after, Feed[] feeds) {
        Project = project;
        Before = before;
        After = after;
        Feeds = feeds;
    }

    public override bool AffectsSynthesis => false;
    public override ValidateOptions ValidateOptions => new() { SkipTiming = true, SkipPhonemizer = true };
    public override void Execute() => Apply(true);
    public override void Unexecute() => Apply(false);
    void Apply(bool forward) {
        foreach (var change in Feeds) change.Track.Routing = forward ? change.After : change.Before;
        Project.MixBuses = forward ? After : Before;
    }
    public override string ToString() => "Edit groups and sends";
}
