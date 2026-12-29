using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Editing;

public sealed record SectionTransfer(USection Result, IReadOnlyList<UPart> Copies, IReadOnlyList<UCommand> Commands) {
    public static int AppendPosition(UProject project, USection section) {
        int end = Math.Max(project.EndTick, project.sections.Select(s => s.End).DefaultIfEmpty(section.End).Max());
        end = Math.Max(end, project.Harmony.EndTick);
        project.timeAxis.TickPosToBarBeat(end, out int bar, out int beat, out int offset);
        return beat == 0 && offset == 0 ? end : project.timeAxis.BarBeatToTickPos(bar + 1, 0);
    }

    public static SectionTransfer Plan(UProject project, USection section, int destination, bool move) {
        if (!project.sections.Contains(section)) throw new InvalidOperationException("section.changed");
        int end = checked(destination + (section.End - section.Start));
        if (destination < 0 || destination < section.End && end > section.Start)
            throw new InvalidOperationException("section.overlap");
        var target = section with { Id = move ? section.Id : Guid.NewGuid(), Start = destination, End = end };
        var commands = new List<UCommand>();
        var chart = project.Harmony;
        var chords = chart.InRange(section.Start, section.End).Select(item => item with {
            Id = move && item.Start >= section.Start && item.End <= section.End ? item.Id : Guid.NewGuid(),
            Start = destination + (Math.Max(item.Start, section.Start) - section.Start),
            End = destination + (Math.Min(item.End, section.End) - section.Start)
        }).ToArray();
        if (chords.Length != 0) {
            if (chords.Any(item => chart.InRange(item.Start, item.End).Any()))
                throw new InvalidOperationException("section.chordsOccupied");
            var rest = move ? chart.Replace(section.Start, section.End) : chart;
            commands.Add(new SetHarmonyCommand(project, project.key,
                new UChordChart(chart.Scale, rest.Events.Concat(chords).ToArray())));
        }
        var copies = new List<UPart>();
        var remaining = new List<UPart>();
        foreach (var part in project.parts) {
            int from = Math.Max(part.position, section.Start);
            int to = Math.Min(part.End, section.End);
            if (to <= from) { remaining.Add(part); continue; }
            copies.Add(PartRegion.Copy(project, part, from, to, checked(destination + (from - section.Start))));
            if (!move) { remaining.Add(part); continue; }
            commands.Add(new RemovePartCommand(project, part));
            void Keep(int left, int right) {
                if (left >= right) return;
                var kept = PartRegion.Copy(project, part, left, right, left);
                remaining.Add(kept);
                commands.Add(new AddPartCommand(project, kept));
            }
            Keep(part.position, from);
            Keep(to, part.End);
        }
        foreach (var copy in copies) {
            if (remaining.Any(p => p.trackNo == copy.trackNo && p.position < copy.End && p.End > copy.position))
                throw new InvalidOperationException("section.occupied");
            commands.Add(new AddPartCommand(project, copy));
        }
        var sections = move ? project.sections.Where(s => s.Id != section.Id) : project.sections;
        commands.Add(new SetSectionsCommand(project, sections.Append(target)));
        return new(target, copies, commands);
    }
}
