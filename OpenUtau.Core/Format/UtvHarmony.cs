using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format;

internal sealed partial class UtvHistory {
    internal sealed record HarmonyEdit(int BeforeKey, int AfterKey, UChordChart Before, UChordChart After) {
        internal void Verify(ref int key, ref UChordChart chart, bool forward) {
            if ((uint)BeforeKey >= 12 || (uint)AfterKey >= 12 || Before == null || After == null ||
                    key != (forward ? BeforeKey : AfterKey) || !chart.Same(forward ? Before : After))
                throw new InvalidDataException("Chord history does not match the project.");
            key = forward ? AfterKey : BeforeKey;
            chart = forward ? After : Before;
        }
    }
}

public static partial class UtvProject {
    // Chord positions and scale are UTV-native. Leave any other editor's
    // portable fields alone. The tonic already lives in the desktop snapshot.
    static void WriteHarmony(UProject p, JsonObject extension, int version) {
        if (version < 22) {
            extension.Remove("chord_chart");
            return;
        }
        if ((uint)p.key >= 12) throw new InvalidDataException("Invalid project key.");
        extension["chord_chart"] = JsonSerializer.SerializeToNode(p.Harmony);
    }

    static void ReadHarmony(UProject p, JsonObject extension, int version) {
        if (version < 22) {
            if (extension.ContainsKey("chord_chart")) throw new InvalidDataException("Unexpected UTV chord chart.");
            return;
        }
        if ((uint)p.key >= 12) throw new InvalidDataException("Invalid project key.");
        p.Harmony = extension["chord_chart"]?.Deserialize<UChordChart>()
            ?? throw new InvalidDataException("Missing UTV chord chart.");
    }
}
