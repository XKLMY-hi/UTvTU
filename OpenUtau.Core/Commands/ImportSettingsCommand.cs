using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core {
    internal sealed record ImportSettings(ImportSettings.Tempo[] Tempos, ImportSettings.Meter[] Meters) {
        internal sealed record Tempo(int Position, double Bpm);
        internal sealed record Meter(int Bar, int Beats, int Unit);

        internal static ImportSettings Read(UProject project) => new(
            project.tempos.Select(t => new Tempo(t.position, t.bpm)).ToArray(),
            project.timeSignatures.Select(m => new Meter(m.barPosition, m.beatPerBar, m.beatUnit)).ToArray());

        internal void Validate() {
            if (Tempos.Length == 0 || Tempos[0].Position != 0 || Meters.Length == 0 || Meters[0].Bar != 0 ||
                Tempos.Where((t,i) => !double.IsFinite(t.Bpm) || t.Bpm <= 0 || i > 0 && t.Position <= Tempos[i-1].Position).Any() ||
                Meters.Where((m,i) => m.Beats < 1 || m.Unit < 1 || i > 0 && m.Bar <= Meters[i-1].Bar).Any())
                throw new InvalidDataException("Invalid imported tempo or meter.");
        }

        internal void Apply(UProject project) {
            project.tempos.Clear();
            project.tempos.AddRange(Tempos.Select(t => new UTempo(t.Position, t.Bpm)));
            project.timeSignatures.Clear();
            project.timeSignatures.AddRange(Meters.Select(m => new UTimeSignature(m.Bar, m.Beats, m.Unit)));
        }
    }

    internal sealed record ImportEdit(ImportSettings? Before, ImportSettings? After, string[] Expressions) {
        internal UExpressionDescriptor[] Descriptors() => Expressions
            .Select(text => Yaml.DefaultDeserializer.Deserialize<UExpressionDescriptor>(text)).ToArray();

        internal void Verify(ref ImportSettings current, Dictionary<string, UExpressionDescriptor> expressions, bool forward) {
            if (Before != null || After != null) {
                var expected = forward ? Before : After;
                var next = forward ? After : Before;
                if (expected == null || next == null || !current.Tempos.SequenceEqual(expected.Tempos) ||
                        !current.Meters.SequenceEqual(expected.Meters))
                    throw new InvalidDataException("Imported timing differs from project.");
                next.Validate();
                current = next;
            }
            foreach (var descriptor in Descriptors()) {
                if (string.IsNullOrWhiteSpace(descriptor.abbr) ||
                        !(forward ? expressions.TryAdd(descriptor.abbr, descriptor) : expressions.Remove(descriptor.abbr)))
                    throw new InvalidDataException("Invalid imported expression.");
            }
        }
    }

    internal sealed class ImportSettingsCommand : ProjectCommand {
        internal readonly ImportEdit Edit;
        readonly UExpressionDescriptor[] added;
        internal ImportSettingsCommand(UProject project, ImportEdit edit) : base(project) {
            Edit = edit;
            added = edit.Descriptors();
        }
        public override void Execute() {
            Edit.After?.Apply(project);
            foreach (var descriptor in added) project.expressions.Add(descriptor.abbr, descriptor);
        }
        public override void Unexecute() {
            foreach (var descriptor in added) project.expressions.Remove(descriptor.abbr);
            Edit.Before?.Apply(project);
        }
        public override string ToString() => "Import project settings";
    }
}
