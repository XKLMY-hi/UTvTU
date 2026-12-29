using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace OpenUtau.Core.Ustx;

public enum MixBusKind { Group, Reverb, Delay }

/// <summary>A single stage of groups and parallel, wet-only returns. Buses
/// always feed the master. A send cannot feed itself or a second return.</summary>
public sealed record UMixBus(Guid Id, string Name, MixBusKind Kind, double GainDb = 0,
        double Pan = 0, bool Muted = false, bool Solo = false,
        double RoomSize = .65, double DelayMs = 300, double Feedback = .35) {
    public static UMixBus Create(string name, MixBusKind kind) =>
        new(Guid.NewGuid(), name.Trim(), kind, kind == MixBusKind.Group ? 0 : -6);

    internal void Validate() {
        if (Id == Guid.Empty || string.IsNullOrWhiteSpace(Name) || Name.Length > 96 ||
                Name.Any(char.IsControl) || !Enum.IsDefined(Kind) ||
                !(GainDb is >= -60 and <= 12) || !(Pan is >= -100 and <= 100) ||
                !(RoomSize is >= 0 and <= 1) || !(DelayMs is >= 10 and <= 1500) ||
                !(Feedback is >= 0 and <= .9))
            throw new InvalidDataException("Invalid mix bus identity, level, or effect value.");
    }
}

public readonly record struct AuxSend(Guid Bus, double LevelDb);

public sealed class TrackRouting {
    public static TrackRouting Direct { get; } = new(null, []);
    public Guid? Group { get; }
    public IReadOnlyList<AuxSend> Sends { get; }
    [JsonIgnore] public bool IsDirect => Group == null && Sends.Count == 0;

    public TrackRouting(Guid? group, IReadOnlyList<AuxSend> sends) {
        if (sends == null || group == Guid.Empty || sends.Count > MixBusBank.MaxCount)
            throw new InvalidDataException("Invalid track output.");
        var destinations = new HashSet<Guid>();
        foreach (var entry in sends) {
            if (entry.Bus == Guid.Empty || entry.Bus == group || !destinations.Add(entry.Bus) ||
                    !(entry.LevelDb is >= -60 and <= 12))
                throw new InvalidDataException("Invalid or duplicate send.");
        }
        Group = group;
        Sends = Array.AsReadOnly(sends.OrderBy(entry => entry.Bus).ToArray());
    }

    public bool Same(TrackRouting? other) => ReferenceEquals(this, other) ||
        other != null && Group == other.Group && Sends.SequenceEqual(other.Sends);
    public TrackRouting Output(Guid? group) => new(group, Sends);
    public TrackRouting Send(Guid bus, double? db) {
        var other = Sends.Where(s => s.Bus != bus);
        return new(Group, (db.HasValue ? other.Append(new AuxSend(bus, db.Value)) : other).ToArray());
    }
    public double? Level(Guid bus) => Sends.Where(s => s.Bus == bus).Select(s => (double?)s.LevelDb).FirstOrDefault();
    public TrackRouting Without(Guid bus) => Group == bus ? Output(null) : Send(bus, null);
}

public sealed class MixBusBank {
    public const int MaxCount = 32;
    public static MixBusBank Empty { get; } = new([]);
    public IReadOnlyList<UMixBus> Buses { get; }
    readonly Dictionary<Guid, UMixBus> byId = new();

    public MixBusBank(IReadOnlyList<UMixBus> buses) {
        if (buses == null || buses.Count > MaxCount) throw new InvalidDataException("Invalid mix bus count.");
        foreach (var bus in buses) {
            if (bus == null || !byId.TryAdd(bus.Id, bus)) throw new InvalidDataException("Duplicate or missing mix bus.");
            bus.Validate();
        }
        Buses = Array.AsReadOnly(buses.ToArray());
    }

    public bool Same(MixBusBank? other) => ReferenceEquals(this, other) ||
        other != null && Buses.SequenceEqual(other.Buses);
    public UMixBus? Find(Guid id) => byId.GetValueOrDefault(id);
    public MixBusBank Upsert(UMixBus bus) => new(byId.ContainsKey(bus.Id)
        ? Buses.Select(b => b.Id == bus.Id ? bus : b).ToArray() : Buses.Append(bus).ToArray());
    public MixBusBank Without(Guid id) => new(Buses.Where(b => b.Id != id).ToArray());

    public void Validate(TrackRouting path) {
        if (path == null || path.Group is { } group && Find(group)?.Kind != MixBusKind.Group ||
                path.Sends.Any(s => Find(s.Bus)?.Kind is not (MixBusKind.Delay or MixBusKind.Reverb)))
            throw new InvalidDataException("Missing mix bus or incorrect output/send destination.");
    }
}
