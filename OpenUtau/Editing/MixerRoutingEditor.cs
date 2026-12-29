using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Editing;

// Short-lived views and detached mixer windows may outlive an open project.
// All routes are edited by identity and one gesture publishes one final graph.
internal sealed class MixerRoutingEditor(UProject project) {
    public UProject Project { get; } = project;
    public bool Current => ReferenceEquals(Project, DocManager.Inst.Project);
    public MixBusBank Bank => Project.MixBuses;
    public bool CanAdd => Current && Bank.Buses.Count < MixBusBank.MaxCount;
    public bool Active(UTrack? track) => Current && track != null && Project.tracks.Contains(track);
    public static string KindName(MixBusKind kind) => ThemeManager.GetString(kind switch {
        MixBusKind.Group => "routing.group",
        MixBusKind.Reverb => "routing.reverb",
        _ => "routing.delay",
    });

    public UMixBus? Add(MixBusKind kind, UTrack? input) {
        if (!CanAdd || input != null && !Active(input)) return null;
        var prefix = KindName(kind);
        int number = 1;
        while (Bank.Buses.Any(b => b.Name == $"{prefix} {number}")) number++;
        var bus = UMixBus.Create($"{prefix} {number}", kind);
        var changes = new Dictionary<UTrack, TrackRouting>();
        if (input != null) changes[input] = kind == MixBusKind.Group
            ? input.Routing.Output(bus.Id) : input.Routing.Send(bus.Id, -12);
        return Apply(new SetMixRoutingCommand(Project, Bank.Upsert(bus), changes)) ? bus : null;
    }

    public bool Remove(UMixBus bus) => Current && ReferenceEquals(Bank.Find(bus.Id), bus) &&
        Apply(new SetMixRoutingCommand(Project, Bank.Without(bus.Id)));

    public bool Edit(UMixBus original, UMixBus updated, bool preview = false) =>
        Current && original.Id == updated.Id && original.Kind == updated.Kind &&
        ReferenceEquals(Bank.Find(original.Id), original) &&
        Apply(new SetMixRoutingCommand(Project, Bank.Upsert(updated)), preview);

    public bool Output(UTrack track, Guid? bus) =>
        Active(track) && (bus == null || Bank.Find(bus.Value)?.Kind == MixBusKind.Group) &&
        Set(track, track.Routing.Output(bus), false);

    public bool Send(UTrack track, Guid bus, double? level, bool preview = false) =>
        Active(track) && Bank.Find(bus)?.Kind is MixBusKind.Delay or MixBusKind.Reverb &&
        Set(track, track.Routing.Send(bus, level), preview);

    bool Set(UTrack track, TrackRouting routing, bool preview) => Apply(new SetMixRoutingCommand(Project,
        Bank, new Dictionary<UTrack, TrackRouting> { [track] = routing }), preview);

    bool Apply(SetMixRoutingCommand change, bool preview = false) {
        using var edit = new DocumentEditGesture(Project, "routing.undo");
        if (!edit.CanExecute) return false;
        if (preview) {
            PlaybackManager.Inst.PreviewMixRouting(change);
            return true;
        }
        if (!change.HasChanges) return false;
        return edit.Execute(change);
    }

    public void CancelPreview() {
        if (Current) PlaybackManager.Inst.PreviewMixRouting();
    }
}
