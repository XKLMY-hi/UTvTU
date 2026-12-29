using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenUtau.Core.ExpressionGraph;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format {
    internal sealed partial class UtvHistory {
        // The graph editor addresses overrides by track position. A persisted gesture must also
        // identify those tracks after a reorder, including tracks now held only by undo/redo.
        internal sealed record GraphEdit(Guid[] Tracks, GraphImage Before, GraphImage After) {
            internal static GraphEdit Capture(UtvHistory ids, SetExpressionGraphsCommand edit) =>
                new(edit.Project.tracks.Select(ids.TrackId).ToArray(),
                    GraphImage.From(edit.Before), GraphImage.From(edit.After));

            internal SetExpressionGraphsCommand Restore(UProject project) =>
                new(project, Before.State(), After.State());
        }

        internal sealed record GraphImage(JsonObject Library, string?[] Overrides) {
            sealed record Catalog(IReadOnlyList<UExpressionGraph> Graphs, IReadOnlyDictionary<string, string> Defaults);

            internal static GraphImage From(ExpressionGraphState state) {
                var library = JsonSerializer.SerializeToNode(new Catalog(state.Graphs, state.Defaults), parameterJson)!;
                return new(library.AsObject(), state.TrackOverrides.ToArray());
            }

            internal ExpressionGraphState State() {
                var data = Library.Deserialize<Catalog>(parameterJson);
                if (data?.Graphs == null || data.Defaults == null || data.Defaults.Values.Any(id => id == null) ||
                    data.Graphs.Any(g => g == null || g.id == null || g.nodes == null || g.links == null ||
                        g.links.Any(link => link == null) || g.nodes.Any(node => node == null ||
                            node.parameters == null || node.parameters.Any(kv =>
                                kv.Key is "x" or "y" or "id" or "type" || kv.Value == null))))
                    throw new InvalidDataException("Invalid UTV expression graph catalog.");
                // Unknown node types and named ports are data. Do not compile them during history validation.
                return new ExpressionGraphState(data.Graphs, data.Defaults, Overrides);
            }
        }

        sealed class GraphVerifier {
            JsonObject library;
            readonly Dictionary<Guid, string?> bindings;

            internal GraphVerifier(UProject project, UtvHistory ids) {
                library = GraphImage.From(ExpressionGraphState.Capture(project)).Library;
                bindings = ids.trackIds.ToDictionary(p => p.Value, p => p.Key.ExpressionGraph);
            }

            internal void Verify(GraphEdit edit, List<Guid> order, bool forward) {
                var current = forward ? edit.Before : edit.After;
                var next = forward ? edit.After : edit.Before;
                if (edit.Tracks == null || !edit.Tracks.SequenceEqual(order) ||
                    current?.Overrides?.Length != order.Count || next?.Overrides?.Length != order.Count ||
                    current.Library == null || next.Library == null || !JsonNode.DeepEquals(library, current.Library) ||
                    !current.Overrides.SequenceEqual(order.Select(id => bindings[id])))
                    throw new InvalidDataException("Expression graph history differs from the active tracks.");
                // Reject incomplete or unrecognized history fields before a command can reach the editor.
                if (!JsonNode.DeepEquals(GraphImage.From(next.State()).Library, next.Library))
                    throw new InvalidDataException("Unexpected UTV expression graph fields.");
                library = next.Library;
                for (int i = 0; i < order.Count; i++) bindings[order[i]] = next.Overrides[i];
            }
        }
    }
}
