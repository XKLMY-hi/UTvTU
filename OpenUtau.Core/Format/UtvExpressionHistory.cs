using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.UTVocal;

namespace OpenUtau.Core.Format {
    internal sealed partial class UtvHistory {
        // A sparse value at phoneme index 3 must not become four values, even when
        // phonemization has not run or the original singer is unavailable.
        sealed record IndexedValue(string Abbr, int? Index, float Value) {
            internal static string Encode(IEnumerable<IndexedValue> values) =>
                JsonSerializer.Serialize(values.OrderBy(e => e.Index).ThenBy(e => e.Abbr, StringComparer.Ordinal));

            internal static string Read(UNote note) =>
                Encode(note.phonemeExpressions.Select(e => new IndexedValue(e.abbr, e.index, e.value)));

            internal static IndexedValue[] Decode(string text) {
                var entries = JsonSerializer.Deserialize<IndexedValue[]>(text);
                if (entries == null || entries.Any(e => e == null || string.IsNullOrWhiteSpace(e.Abbr)
                        || e.Index < 0 || !float.IsFinite(e.Value)) || Encode(entries) != text)
                    throw new InvalidDataException("Invalid UTV indexed expressions.");
                return entries;
            }

            internal UExpression Restore() => new(Abbr) { index = Index, value = Value };
        }

        // v14 saved individual voice controls. They share storage with indexed data, so a
        // later Clear All must be checked against the state *at that gesture*, in either direction.
        static void VerifyVocalInExpressions(Dictionary<ParameterTarget, string> state, ParameterEdit edit,
                UNote note, bool forward) {
            var target = edit.Target;
            var all = target with { Kind = ParameterKind.Expressions, Key = "" };
            var entries = IndexedValue.Decode(state.TryGetValue(all, out var previous) ? previous : IndexedValue.Read(note));
            bool Matches(IndexedValue entry) => entry.Abbr == target.Key && entry.Index is null or 0;
            if (JsonSerializer.Serialize(entries.FirstOrDefault(Matches)?.Value) != (forward ? edit.Before : edit.After))
                throw new InvalidDataException("UTVocal history differs from note expressions.");
            var next = forward ? edit.After : edit.Before;
            target.Validate(next);
            var output = entries.Where(e => !Matches(e));
            if (JsonSerializer.Deserialize<float?>(next) is float value)
                output = output.Append(new IndexedValue(target.Key, 0, value));
            state[all] = IndexedValue.Encode(output);
        }

        static UCommand RestoreExpressions(UProject project, UVoicePart part, UNote[] affected, ParameterEdit[] edits) {
            var before = edits.Select(e => IndexedValue.Decode(e.Before)).ToArray();
            var after = edits.Select(e => IndexedValue.Decode(e.After)).ToArray();
            void Apply(IndexedValue[][] data) {
                lock (part) {
                    var track = project.tracks[part.trackNo];
                    for (int i = 0; i < affected.Length; ++i) {
                        // Bind descriptors only after assigning the raw value. A smaller bank must
                        // not clamp a stored voice, and a missing bank must keep its UTVocal data.
                        var note = affected[i];
                        note.phonemeExpressions = data[i].Select(entry => entry.Restore()).ToList();
                        note.AfterLoad(project, track, part);
                    }
                }
            }
            return new ExpressionReplay(part, () => Apply(after), () => Apply(before));
        }
    }
}
