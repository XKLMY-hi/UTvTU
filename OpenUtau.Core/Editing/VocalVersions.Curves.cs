using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Editing;

public static partial class VocalVersions {
    // Intersect a linear curve with [start, end). Keep its native points and
    // only sample an edge where a segment crosses the boundary.
    static TakeCurve Slice(UCurve source, int start, int end) {
        var x = new List<int>();
        var y = new List<int>();
        void Edge(int at) {
            if (source.xs.Count == 0 || source.xs[0] >= at || source.xs[^1] <= at ||
                    source.xs.BinarySearch(at) >= 0) return;
            x.Add(at - start);
            y.Add(source.Sample(at));
        }
        Edge(start);
        for (int i = 0; i < source.xs.Count; ++i) {
            if (source.xs[i] < start || source.xs[i] >= end) continue;
            x.Add(source.xs[i] - start);
            y.Add(source.ys[i]);
        }
        if (end - start > 1) Edge(end - 1);
        return new(source.abbr, x.ToArray(), y.ToArray());
    }

    static TakeCurve[] CopyCurves(UVoicePart part, int start, int end) =>
        part.curves.Select(c => Slice(c, start, end)).Where(c => c.X.Length > 0)
            .OrderBy(c => c.Key, StringComparer.Ordinal).ToArray();

    static TakeMask[] CopyMasks(UVoicePart part, int start, int end) => part.maskedCurves.Select(c => {
        var steps = c.ToSteps().Where(s => s.Key >= start && s.Key < end).ToArray();
        return new TakeMask(c.abbr, steps.Select(s => s.Key - start).ToArray(), steps.Select(s => s.Value).ToArray());
    }).Where(c => c.X.Length > 0).OrderBy(c => c.Key, StringComparer.Ordinal).ToArray();

    static IEnumerable<UCommand> ReplaceMasks(UVoicePart part, TakeImage before, VocalTake take) {
        var target = take.Image.Masks.ToDictionary(c => c.Key);
        var old = before.Masks.ToDictionary(c => c.Key);
        foreach (string key in old.Keys.Union(target.Keys)) {
            target.TryGetValue(key, out var next);
            if (old.TryGetValue(key, out var previous) && next != null &&
                    previous.X.SequenceEqual(next.X) && previous.Y.SequenceEqual(next.Y)) continue;
            var points = part.maskedCurves.FirstOrDefault(c => c.abbr == key)?.ToSteps() ?? new();
            if (previous != null)
                foreach (int tick in previous.X) points.Remove(tick + take.Start);
            if (next != null)
                for (int i = 0; i < next.X.Length; ++i) points.Add(next.X[i] + take.Start, next.Y[i]);
            var mask = new UMaskedCurve(key);
            mask.SetSteps(points);
            yield return new ReplaceMaskedCurveCommand(part, key, mask);
        }
    }

    static IEnumerable<UCommand> ReplaceCurves(UProject project, UVoicePart part, TakeImage before, VocalTake take) {
        var target = take.Image.Curves.ToDictionary(c => c.Key);
        var old = before.Curves.ToDictionary(c => c.Key);
        foreach (string key in old.Keys.Union(target.Keys)) {
            target.TryGetValue(key, out var next);
            if (old.TryGetValue(key, out var previous) && next != null &&
                    previous.X.SequenceEqual(next.X) && previous.Y.SequenceEqual(next.Y)) continue;
            var curve = part.curves.FirstOrDefault(c => c.abbr == key);
            if (curve == null) {
                if (!project.expressions.TryGetValue(key, out var descriptor))
                    throw new InvalidOperationException("takes.expression");
                curve = new UCurve(descriptor);
            }
            if (curve.descriptor == null) throw new InvalidOperationException("takes.expression");
            var x = new List<int>();
            var y = new List<int>();
            void Add(int at, int value) { x.Add(at); y.Add(value); }
            // A gap between independent segments is silence/default. Without
            // guard samples a new point can bend the preceding or next phrase.
            void Join(int at) {
                if (x.Count == 0 || (long)x[^1] + 1 >= at) return;
                int neutral = (int)curve.descriptor.defaultValue;
                Add(x[^1] + 1, neutral);
                if (x[^1] < at - 1) Add(at - 1, neutral);
            }
            int first = take.Start, end = take.End;
            int index = 0;
            while (index < curve.xs.Count && curve.xs[index] < first) {
                Add(curve.xs[index], curve.ys[index]);
                index++;
            }
            if (index > 0 && index < curve.xs.Count && curve.xs[index - 1] < first - 1)
                Add(first - 1, curve.Sample(first - 1));
            if (next != null) {
                Join(first + next.X[0]);
                for (int i = 0; i < next.X.Length; ++i) Add(first + next.X[i], next.Y[i]);
            }
            while (index < curve.xs.Count && curve.xs[index] < end) ++index;
            if (index < curve.xs.Count) {
                if (index > 0 && curve.xs[index] > end) {
                    Join(end);
                    Add(end, curve.Sample(end));
                } else Join(curve.xs[index]);
            }
            for (; index < curve.xs.Count; ++index) Add(curve.xs[index], curve.ys[index]);
            yield return new MergedSetCurveCommand(project, part, key, curve.xs.ToArray(), curve.ys.ToArray(), x.ToArray(), y.ToArray());
        }
    }
}
