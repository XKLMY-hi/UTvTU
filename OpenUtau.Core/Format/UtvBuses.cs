using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format;

public static partial class UtvProject {
    // A standard output always exists for every channel. The optional UTV
    // extensions mark only buses and edges owned by this edition of the mixer.
    const string BusKey = "utvtu_bus";
    const string EdgeKey = "utvtu_bus_route";

    static double SendGain(double db) => db <= -60 ? 0 : Math.Pow(10, db / 20);
    static bool Tagged(JsonNode? value, string key) => value is JsonObject row && row[key] != null;

    sealed class MixerRows {
        public readonly Dictionary<string, JsonObject> Channels = new();
        public readonly Dictionary<(string, string), (string Id, JsonObject Data)> Edges = new();
    }

    // Detach only our graph while updating track order. Reuse IDs and
    // extension fields on unchanged connections. Foreign routing is untouched.
    static MixerRows DetachBuses(JsonObject body) {
        var saved = new MixerRows();
        var mixer = body["mixer"]!;
        var master = (string)mixer["master"]!;
        var channels = mixer["channels"]!.AsObject();
        var routes = mixer["routes"]!.AsObject();
        foreach (var pair in channels.Where(c => Tagged(c.Value, BusKey)).ToArray()) {
            saved.Channels.Add(pair.Key, pair.Value!.AsObject());
            channels.Remove(pair.Key);
        }
        if (saved.Channels.Count == 0) return saved;
        foreach (var pair in routes.ToArray()) {
            var route = pair.Value!.AsObject();
            string source = (string)route["source"]!, target = (string)route["target"]!;
            if (Tagged(route, EdgeKey)) {
                saved.Edges.Add((source, target), (pair.Key, route));
                routes.Remove(pair.Key);
            } else if (saved.Channels.ContainsKey(target) && (string?)route["role"] == "output") {
                route["target"] = master;
            } else if (saved.Channels.ContainsKey(target) || saved.Channels.ContainsKey(source)) {
                throw new NotSupportedException("Cannot change an external connection to a desktop bus.");
            }
        }
        return saved;
    }

    static void WriteBuses(UProject project, JsonObject body, MixerRows? saved = null) {
        var bank = project.MixBuses;
        if (bank.Buses.Count == 0 && project.tracks.All(t => t.Routing.IsDirect)) return;
        var mixer = body["mixer"]!;
        var master = (string)mixer["master"]!;
        var channels = mixer["channels"]!.AsObject();
        var routes = mixer["routes"]!.AsObject();
        var outputs = routes.Where(r => (string?)r.Value?["role"] == "output")
            .ToLookup(r => (string)r.Value!["source"]!, r => r.Value!.AsObject());

        void Wire(string source, string target, double? sendDb = null) {
            var (id, row) = saved != null && saved.Edges.TryGetValue((source, target), out var old)
                ? old : (Id(), new JsonObject());
            row[EdgeKey] = 1;
            row["source"] = source;
            row["target"] = target;
            row["role"] = sendDb.HasValue ? "send" : "output";
            if (sendDb is { } db) {
                row["gain_db"] = db;
                row["gain"] = SendGain(db);
                row["tap"] = "post_fader";
            }
            routes.Add(id, row);
        }

        for (int n = 0; n < bank.Buses.Count; ++n) {
            var bus = bank.Buses[n];
            string id = bus.Id.ToString();
            var row = saved?.Channels.GetValueOrDefault(id) ?? new JsonObject();
            row[BusKey] = 1;
            row["role"] = bus.Kind == MixBusKind.Group ? "group" : "aux";
            row["kind"] = bus.Kind.ToString().ToLowerInvariant();
            row["name"] = bus.Name;
            row["ordinal"] = n;
            row["volume_db"] = bus.GainDb;
            row["pan"] = bus.Pan;
            row["mute"] = bus.Muted;
            row["solo"] = bus.Solo;
            row["room_size"] = bus.RoomSize;
            row["delay_ms"] = bus.DelayMs;
            row["feedback"] = bus.Feedback;
            channels.Add(id, row);
            Wire(id, master);
        }
        for (int i = 0; i < project.tracks.Count; ++i) {
            var routing = project.tracks[i].Routing;
            bank.Validate(routing);
            if (routing.IsDirect) continue;
            string source = ChannelAt(body, i);
            if (routing.Group is { } group) {
                var output = outputs[source].Single();
                if ((string?)output["target"] != master)
                    throw new NotSupportedException("Cannot replace an external output connection.");
                output["target"] = group.ToString();
            }
            foreach (var send in routing.Sends) Wire(source, send.Bus.ToString(), send.LevelDb);
        }
    }

    static void ReadBuses(UProject project, JsonObject body, int version) {
        var mixer = body["mixer"]!;
        var channels = mixer["channels"]!.AsObject();
        var routes = mixer["routes"]!.AsObject();
        var rows = channels.Where(c => Tagged(c.Value, BusKey)).OrderBy(c => (int)c.Value!["ordinal"]!).ToArray();
        if (rows.Length == 0 && !routes.Any(r => Tagged(r.Value, EdgeKey))) return;
        if (version < 19) throw new InvalidDataException("Shared mix buses require UTV history version 19.");
        var ids = new Dictionary<string, Guid>();
        var buses = new List<UMixBus>();
        foreach (var pair in rows) {
            var row = pair.Value!;
            if ((int)row[BusKey]! != 1 || (int)row["ordinal"]! != buses.Count ||
                    !Guid.TryParseExact(pair.Key, "D", out var id) ||
                    !Enum.TryParse<MixBusKind>((string?)row["kind"], true, out var kind) ||
                    (string?)row["role"] != (kind == MixBusKind.Group ? "group" : "aux"))
                throw new InvalidDataException("Unknown mix bus type, ID, or order.");
            buses.Add(new(id, (string)row["name"]!, kind, (double)row["volume_db"]!, (double)row["pan"]!,
                (bool)row["mute"]!, (bool)row["solo"]!, (double)row["room_size"]!,
                (double)row["delay_ms"]!, (double)row["feedback"]!));
            ids.Add(pair.Key, id);
        }
        var bank = new MixBusBank(buses);
        var tracks = project.tracks.Select((track, i) => (track, channel: ChannelAt(body, i)))
            .ToDictionary(t => t.channel, t => t.track);
        var seen = new HashSet<string>();
        var sends = new Dictionary<UTrack, List<AuxSend>>();
        foreach (var pair in routes) {
            var row = pair.Value!;
            string source = (string)row["source"]!, target = (string)row["target"]!;
            bool owned = Tagged(row, EdgeKey);
            if (owned && (int)row[EdgeKey]! != 1)
                throw new InvalidDataException("Unknown mix bus routing version.");
            if (ids.ContainsKey(source)) {
                if (!owned || (string?)row["role"] != "output" || target != (string?)mixer["master"] ||
                        !seen.Add(source)) throw new InvalidDataException("Mix buses must feed the master exactly once.");
            } else if (ids.TryGetValue(target, out var dest) && tracks.TryGetValue(source, out var track)) {
                if ((string?)row["role"] == "output" && !owned && seen.Add(source)) {
                    track.Routing = track.Routing.Output(dest);
                } else if ((string?)row["role"] == "send" && owned && (string?)row["tap"] == "post_fader") {
                    double db = (double)row["gain_db"]!;
                    if (!(Math.Abs((double)row["gain"]! - SendGain(db)) < 1e-8))
                        throw new InvalidDataException("Inconsistent send gain.");
                    if (!sends.TryGetValue(track, out var list)) sends[track] = list = new();
                    list.Add(new(dest, db));
                } else throw new InvalidDataException("Invalid mix bus connection.");
            } else if (owned || ids.ContainsKey(target)) throw new InvalidDataException("Dangling mix bus connection.");
            else if (tracks.ContainsKey(source) && (string?)row["role"] == "output" && !seen.Add(source))
                throw new InvalidDataException("Duplicate channel output.");
        }
        if (seen.Count != tracks.Count + ids.Count)
            throw new InvalidDataException("Missing channel output.");
        foreach (var track in project.tracks) {
            if (sends.TryGetValue(track, out var list)) track.Routing = new(track.Routing.Group, list);
            bank.Validate(track.Routing);
        }
        project.MixBuses = bank;
    }
}
