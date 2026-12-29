using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace OpenUtau.Core.Ustx;

// A section is a named, half-open range in project ticks. It can include silence,
// overlap a longer section or have the same name as another chorus.
public sealed record USection {
    public Guid Id { get; init; }
    public string Name { get; init; } = "";
    public int Start { get; init; }
    public int End { get; init; }

    public static USection Create(string name, int start, int end) {
        var result = new USection { Id = Guid.NewGuid(), Name = name.Trim(), Start = start, End = end };
        Validate([result]);
        return result;
    }

    internal static void Validate(USection[] sections) {
        if (sections == null) throw new InvalidDataException("Missing project sections.");
        var ids = new HashSet<Guid>();
        foreach (var item in sections) {
            if (item == null || item.Id == Guid.Empty || !ids.Add(item.Id) ||
                string.IsNullOrWhiteSpace(item.Name) || item.Name.Any(char.IsControl) ||
                item.Start < 0 || item.End <= item.Start)
                throw new InvalidDataException("Invalid project section.");
        }
    }
}
