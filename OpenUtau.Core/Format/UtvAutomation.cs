using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format;

public static partial class UtvProject {
    const string LaneKey = "utvtu_channel_trim";

    static string ChannelAt(JsonObject body, int index) =>
        (string)body["tracks"]![(string)body["order"]![index]!]!["channel"]!;

    // Store the editable lines in UTV's automation table. Foreign device
    // automation stays opaque and keeps its IDs and additional properties.
    static void WriteAutomation(UProject project, JsonObject body) {
        var table = body["automation"]!.AsObject();
        var prior = table.Where(e => e.Value is JsonObject row && row[LaneKey] != null)
            .ToDictionary(e => ((string)e.Value!["target"]!, (string)e.Value["parameter"]!), e => e.Key);
        for (int i = 0; i < project.tracks.Count; i++) {
            var track = project.tracks[i];
            string channel = ChannelAt(body, i);
            Put(channel, "volume_trim_db", track.Automation.Volume);
            Put(channel, "pan_offset", track.Automation.Pan);
        }
        foreach (var id in prior.Values) table.Remove(id);

        void Put(string channel, string parameter, IReadOnlyList<AutomationPoint> points) {
            if (points.Count == 0) return;
            var values = new JsonArray();
            foreach (var point in points) values.Add(new JsonArray(point.Tick, point.Value));
            if (prior.Remove((channel, parameter), out var id)) {
                table[id]!["points"] = values;
            } else {
                table[Id()] = new JsonObject {
                    [LaneKey] = 1, ["target"] = channel, ["parameter"] = parameter,
                    ["anchor"] = "beat", ["interpolation"] = "linear", ["points"] = values,
                };
            }
        }
    }

    static void ReadAutomation(UProject project, JsonObject body, int version) {
        var lanes = body["automation"]!.AsObject().Where(item => item.Value is JsonObject row && row[LaneKey] != null).ToArray();
        if (lanes.Length == 0) return;
        if (version < 18) throw new InvalidDataException("UTV channel automation requires history version 18.");
        var channels = project.tracks.Select((track, i) => (Key: ChannelAt(body, i), track))
            .ToDictionary(pair => pair.Key, pair => pair.track);
        foreach (var entry in lanes) {
            var row = entry.Value!;
            if ((int)row[LaneKey]! != 1 || (string?)row["anchor"] != "beat" ||
                    (string?)row["interpolation"] != "linear" ||
                    !channels.TryGetValue((string?)row["target"] ?? "", out var track))
                throw new InvalidDataException("Unsupported UTV automation target or time base.");
            var parameter = (string?)row["parameter"] switch {
                "volume_trim_db" => AutomationParameter.Volume,
                "pan_offset" => AutomationParameter.Pan,
                _ => throw new InvalidDataException("Unsupported channel automation parameter."),
            };
            if (track.Automation.Lane(parameter).Count != 0 || row["points"] is not JsonArray { Count: > 0 } points)
                throw new InvalidDataException("Duplicate or empty UTV automation lane.");
            var values = points.Select(p => p is JsonArray { Count: 2 } pair
                ? new AutomationPoint((int)pair[0]!, (double)pair[1]!)
                : throw new InvalidDataException("Invalid automation point.")).ToArray();
            track.Automation = track.Automation.With(parameter, values);
        }
    }
}
