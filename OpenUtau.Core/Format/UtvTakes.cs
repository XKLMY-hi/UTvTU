using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format;

internal sealed partial class UtvHistory {
    internal sealed record TakeRef(Guid Id, string Name, int Start);
    internal sealed record TakeBinding(Guid Part, TakeRef[] Versions);
    internal sealed record TakeArchive(TakeBinding[] Clips, TakeImage[] Images);
    internal sealed record TakeEdit(Guid Part, TakeRef[] Before, TakeRef[] After) {
        internal void Verify(Dictionary<Guid, TakeRef[]> current, Dictionary<Guid, Guid> active, bool forward) {
            if (!active.ContainsKey(Part) || !current[Part].SequenceEqual(forward ? Before : After))
                throw new InvalidDataException("Vocal take history does not match the clip.");
            current[Part] = forward ? After : Before;
        }

        internal UCommand Restore(Dictionary<Guid, UVoicePart> parts, Dictionary<Guid, TakeImage> images) =>
            new SetVocalTakesCommand(parts[Part], Resolve(Before, images), Resolve(After, images));
    }

    static TakeRef[] References(IEnumerable<VocalTake> takes) =>
        takes.Select(t => new TakeRef(t.Id, t.Name, t.Start)).ToArray();

    static ImmutableArray<VocalTake> Resolve(TakeRef[] items, Dictionary<Guid, TakeImage> images) {
        var result = ImmutableArray.CreateBuilder<VocalTake>(items.Length);
        foreach (var item in items) {
            if (item == null || !images.TryGetValue(item.Id, out var image))
                throw new InvalidDataException("Missing vocal take.");
            result.Add(new VocalTake(image, item.Name, item.Start));
        }
        return result.MoveToImmutable();
    }

    // Store each performance once including those now reachable only via
    // redo, an inactive clip or a deleted track. Never serialize the bank
    // inside the voice snapshot itself or into a USTX exchange copy.
    TakeArchive? ArchiveTakes(UProject p, Document doc, UCommandGroup[] groups) {
        if (doc.Inactive == null && !p.parts.OfType<UVoicePart>().Any(v => !v.VocalTakes.IsEmpty) &&
                !doc.Groups.Any(g => g.Steps.Any(s => s.Takes != null))) return null;
        var kept = doc.Parts.Select(b => b.Id).ToHashSet();
        if (doc.Inactive != null) kept.UnionWith(doc.Inactive.Select(v => v.Binding.Id));
        var images = new Dictionary<Guid, TakeImage>();
        void Keep(ImmutableArray<VocalTake> takes) {
            foreach (var t in takes) {
                if (!images.TryAdd(t.Id, t.Image) && !ReferenceEquals(images[t.Id], t.Image))
                    throw new InvalidDataException("Conflicting vocal take identity.");
            }
        }
        var clips = new List<TakeBinding>();
        foreach (var (part, id) in parts) {
            if (!kept.Contains(id) || part.VocalTakes.IsEmpty) continue;
            Keep(part.VocalTakes);
            clips.Add(new TakeBinding(id, References(part.VocalTakes)));
        }
        foreach (var edit in groups.SelectMany(g => g.Commands).OfType<SetVocalTakesCommand>()) {
            Keep(edit.Before);
            Keep(edit.After);
        }
        return images.Count == 0 ? null : new TakeArchive(clips.ToArray(), images.Values.ToArray());
    }

    static Dictionary<Guid, TakeImage> BindTakes(Document doc, Dictionary<Guid, UVoicePart> parts) {
        var images = new Dictionary<Guid, TakeImage>();
        if (doc.Takes == null) return images;
        if (doc.Version < 24 || doc.Takes.Images is not { Length: > 0 } || doc.Takes.Clips == null)
            throw new InvalidDataException("Invalid vocal take archive.");
        foreach (var image in doc.Takes.Images) {
            if (image == null || !images.TryAdd(image.Id, image))
                throw new InvalidDataException("Duplicate vocal take.");
            image.Validate();
        }
        var referenced = new HashSet<Guid>();
        void Check(TakeRef[] items) {
            var ids = new HashSet<Guid>();
            foreach (var item in items) {
                if (item == null || !ids.Add(item.Id) || !images.ContainsKey(item.Id))
                    throw new InvalidDataException("Invalid vocal take reference.");
                referenced.Add(item.Id);
            }
        }
        var seen = new HashSet<Guid>();
        foreach (var clip in doc.Takes.Clips) {
            if (!seen.Add(clip.Part) || !parts.TryGetValue(clip.Part, out var part))
                throw new InvalidDataException("Unknown vocal take owner.");
            Check(clip.Versions);
            // Capture also uses Bind for validation. Keep the live objects
            // stable so an open picker survives a save or checkpoint.
            if (part.VocalTakes.IsEmpty) part.VocalTakes = Resolve(clip.Versions, images);
            else if (!References(part.VocalTakes).SequenceEqual(clip.Versions))
                throw new InvalidDataException("Vocal take owner mismatch.");
        }
        foreach (var step in doc.Groups.SelectMany(g => g.Steps)) {
            if (step.Takes is not { } edit) continue;
            Check(edit.Before);
            Check(edit.After);
        }
        if (referenced.Count != images.Count) throw new InvalidDataException("Unreferenced vocal take.");
        return images;
    }
}
