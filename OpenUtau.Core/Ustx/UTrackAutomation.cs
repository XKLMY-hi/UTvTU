using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace OpenUtau.Core.Ustx;

public enum AutomationParameter { Volume, Pan }
public readonly record struct AutomationPoint(int Tick, double Value);

/// <summary>Immutable, tick-anchored trims. Zero means the channel fader and
/// pan knob remain at their current values. Endpoints hold beyond the line.</summary>
public sealed class UTrackAutomation {
    public static UTrackAutomation Empty { get; } = new([], []);
    public IReadOnlyList<AutomationPoint> Volume { get; }
    public IReadOnlyList<AutomationPoint> Pan { get; }
    [JsonIgnore] public bool IsEmpty => Volume.Count == 0 && Pan.Count == 0;

    public UTrackAutomation(IReadOnlyList<AutomationPoint> volume, IReadOnlyList<AutomationPoint> pan) {
        Volume = Freeze(volume, AutomationParameter.Volume);
        Pan = Freeze(pan, AutomationParameter.Pan);
    }

    public static (double Min, double Max) Limits(AutomationParameter parameter) => parameter switch {
        AutomationParameter.Volume => (-60, 12),
        AutomationParameter.Pan => (-100, 100),
        _ => throw new ArgumentOutOfRangeException(nameof(parameter)),
    };

    static IReadOnlyList<AutomationPoint> Freeze(IReadOnlyList<AutomationPoint> points, AutomationParameter parameter) {
        if (points == null) throw new InvalidDataException("A channel automation lane is missing.");
        var copy = points.ToArray();
        var (min, max) = Limits(parameter);
        int last = -1;
        foreach (var point in copy) {
            if (point.Tick <= last || !double.IsFinite(point.Value) || point.Value < min || point.Value > max)
                throw new InvalidDataException("Expected unique, ordered automation points within the lane range.");
            last = point.Tick;
        }
        return Array.AsReadOnly(copy);
    }

    public bool Same(UTrackAutomation? other) => ReferenceEquals(this, other) || other != null &&
        Volume.SequenceEqual(other.Volume) && Pan.SequenceEqual(other.Pan);

    public IReadOnlyList<AutomationPoint> Lane(AutomationParameter parameter) => parameter switch {
        AutomationParameter.Volume => Volume, AutomationParameter.Pan => Pan,
        _ => throw new ArgumentOutOfRangeException(nameof(parameter)),
    };

    public UTrackAutomation With(AutomationParameter parameter, IReadOnlyList<AutomationPoint> points) => parameter switch {
        AutomationParameter.Volume => new(points, Pan), AutomationParameter.Pan => new(Volume, points),
        _ => throw new ArgumentOutOfRangeException(nameof(parameter)),
    };

    public double At(AutomationParameter parameter, double tick) {
        var points = Lane(parameter);
        if (points.Count == 0) return 0;
        if (tick <= points[0].Tick) return points[0].Value;
        if (tick >= points[^1].Tick) return points[^1].Value;
        int a = 0, b = points.Count - 1;
        while (b > a + 1) {
            int middle = a + (b - a) / 2;
            if (points[middle].Tick <= tick) a = middle;
            else b = middle;
        }
        var left = points[a];
        var right = points[b];
        return left.Value + (right.Value - left.Value) * ((tick - left.Tick) / (right.Tick - left.Tick));
    }
}
