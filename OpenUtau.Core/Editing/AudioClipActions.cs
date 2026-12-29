using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Editing;

public static class AudioClipActions {
    public static UCommand[] Split(UProject project, UWavePart part, int tick) {
        if (part.instrument != null || !project.parts.Contains(part) || part.position >= tick || tick >= part.End)
            throw new ArgumentOutOfRangeException(nameof(tick));
        var left = PartRegion.Copy(project, part, part.position, tick, part.position);
        var right = PartRegion.Copy(project, part, tick, part.End, tick);
        return [new RemovePartCommand(project, part), new AddPartCommand(project, left), new AddPartCommand(project, right)];
    }

    public static UCommand[] Crossfade(UProject project, UWavePart part, IEnumerable<UPart> selection) {
        if (part.instrument != null || part.Missing || !project.parts.Contains(part)) return [];
        var selected = selection.OfType<UWavePart>().ToArray();
        var candidates = (selected.Length == 2 && selected.Contains(part) ? selected : project.parts.OfType<UWavePart>())
            .Where(other => other != part && other.trackNo == part.trackNo && other.instrument == null && !other.Missing &&
                other.position < part.End && other.End > part.position).Take(2).ToArray();
        if (candidates.Length != 1 || !project.parts.Contains(candidates[0])) return [];
        var neighbor = candidates[0];
        var (first, second) = part.position < neighbor.position ? (part, neighbor) : (neighbor, part);
        if (first.position >= second.position || first.End >= second.End) return [];
        int overlap = first.End - second.position;
        return [new PartFadeOutCommand(project, first, overlap), new PartFadeInCommand(project, second, overlap)];
    }
}
