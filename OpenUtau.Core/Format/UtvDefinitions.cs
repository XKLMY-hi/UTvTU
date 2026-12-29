using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format {
    internal sealed partial class UtvHistory {
        // Descriptor objects are shared by many notes and curves. Store their definitions
        // only on configuration changes, never per note, and bind new instances on replay.
        internal sealed record Definition(string Key, string? Name, UExpressionType Kind,
                float Min, float Max, float Default, float? Custom, bool IsFlag, string? Flag,
                string[]? Options, bool SkipDefault) {
            internal static Definition From(UExpressionDescriptor d) =>
                new(d.abbr, d.name, d.type, d.min, d.max, d.defaultValue, d._customDefaultValue,
                    d.isFlag, d.flag, d.options?.ToArray(), d.skipOutputIfDefault);

            internal UExpressionDescriptor Make() {
                if (string.IsNullOrWhiteSpace(Key) || !Enum.IsDefined(Kind) ||
                    (Kind == UExpressionType.Options ? Options == null || Options.Any(o => o == null) : Min > Max) ||
                    !float.IsFinite(Min) || !float.IsFinite(Max) || !float.IsFinite(Default) ||
                    Custom.HasValue && !float.IsFinite(Custom.Value))
                    throw new InvalidDataException("Invalid UTV expression definition.");
                // Older YAML omits empty flags, names or option lists. They must stay
                // absent on round trip even though the model predates nullable annotations.
                return new UExpressionDescriptor {
                    abbr = Key, name = Name!, type = Kind, min = Min, max = Max,
                    defaultValue = Default, _customDefaultValue = Custom,
                    isFlag = IsFlag, flag = Flag!, options = Options?.ToArray()!,
                    skipOutputIfDefault = SkipDefault,
                };
            }
        }

        internal sealed record Definitions(Definition[] Project, Definition[]? Local) {
            internal static Definitions Read(UProject p, UTrack? track) =>
                new(p.expressions.Values.Select(Definition.From).ToArray(),
                    track?.TrackExpressions.Select(Definition.From).ToArray());

            static UExpressionDescriptor[] Decode(Definition[] entries) {
                if (entries.Any(e => e == null) || entries.Select(e => e.Key).Distinct().Count() != entries.Length)
                    throw new InvalidDataException("Duplicate or missing UTV expression definition.");
                return entries.Select(e => e.Make()).ToArray();
            }

            internal (UExpressionDescriptor[] Global, UExpressionDescriptor[]? Local) Decode(bool track) {
                if (Project == null || track != (Local != null))
                    throw new InvalidDataException("Invalid UTV expression scope.");
                return (Decode(Project), Local == null ? null : Decode(Local));
            }
        }

        internal sealed record DefinitionEdit(Guid? Track, Definitions Before, Definitions After) {
            internal void Verify(IReadOnlyList<Guid> order, Dictionary<string, UExpressionDescriptor> global,
                    Dictionary<Guid, IReadOnlyList<UExpressionDescriptor>> tracks, bool forward) {
                if (Before == null || After == null || Track is Guid owner && !order.Contains(owner))
                    throw new InvalidDataException("Missing UTV expression owner.");
                var current = (forward ? Before : After).Decode(Track.HasValue);
                var next = (forward ? After : Before).Decode(Track.HasValue);
                if (global.Count != current.Global.Length ||
                    current.Global.Any(d => !global.TryGetValue(d.abbr, out var active) || !active.Equals(d)) ||
                    Track is Guid id && !tracks[id].SequenceEqual(current.Local!))
                    throw new InvalidDataException("Expression definitions differ from the recorded project.");
                global.Clear();
                foreach (var descriptor in next.Global) global.Add(descriptor.abbr, descriptor);
                if (Track is Guid target) tracks[target] = next.Local!;
            }

            internal ConfigureExpressionsCommand Restore(UProject p, Dictionary<UTrack, Guid> tracks) {
                var before = Before.Decode(Track.HasValue);
                var after = After.Decode(Track.HasValue);
                return new ConfigureExpressionsCommand(p,
                    Track is Guid id ? tracks.Single(entry => entry.Value == id).Key : null,
                    before.Global, after.Global, before.Local, after.Local);
            }
        }

        void ExecuteDefinitions(ConfigureExpressionsCommand cmd) {
            var before = Definitions.Read(cmd.project, cmd.Track);
            Guid? owner = cmd.Track == null ? null : TrackId(cmd.Track);
            cmd.Execute();
            var after = Definitions.Read(cmd.project, cmd.Track);
            steps.Add(cmd, new Step(Guid.Empty, 0, 0, [], Definitions: new DefinitionEdit(owner, before, after)));
        }
    }
}
