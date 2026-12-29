using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format;

internal sealed partial class UtvHistory {
    internal sealed record MasterEdit([property: JsonRequired] MasterOutput Before,
                                      [property: JsonRequired] MasterOutput After) {
        internal MasterOutput Verify(MasterOutput value, bool forward) {
            Before.Validate();
            After.Validate();
            if (value != (forward ? Before : After))
                throw new InvalidDataException("Master output history does not match the mixer.");
            return forward ? After : Before;
        }
    }
}

public static partial class UtvProject {
    const string MasterKey = "utvtu_master";

    // Keep the exact position and the user's M separately. A consumer that
    // only understands the portable mixer must also silence the bottom stop.
    static void WriteMaster(UProject project, JsonObject body, int version) {
        var mixer = body["mixer"]!;
        var row = mixer["channels"]![(string)mixer["master"]!]!.AsObject();
        if (version < 29) {
            if (row.Remove(MasterKey)) {
                row.Remove("volume_db");
                row.Remove("mute");
            }
            return;
        }
        var value = project.Master;
        value.Validate();
        row[MasterKey] = JsonSerializer.SerializeToNode(value);
        row["volume_db"] = ChannelFader.EditDb(value.Position);
        row["mute"] = value.Gain == 0;
    }

    static void ReadMaster(UProject project, JsonObject body, int version) {
        var mixer = body["mixer"]!;
        var row = mixer["channels"]![(string)mixer["master"]!]?.AsObject();
        if (version < 29) {
            if (row?.ContainsKey(MasterKey) == true)
                throw new InvalidDataException("Master output requires UTV history version 29.");
            return;
        }
        if (row == null || (string?)row["role"] != "master" || row[MasterKey] is not JsonObject state)
            throw new InvalidDataException("Missing UTV master output.");
        var value = state.Deserialize<MasterOutput>();
        value.Validate();
        if ((double?)row["volume_db"] != ChannelFader.EditDb(value.Position) || (bool?)row["mute"] != (value.Gain == 0))
            throw new InvalidDataException("Inconsistent UTV master output.");
        project.Master = value;
    }
}
