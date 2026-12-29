using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.SignalChain;

// Immutable playback data, prepared outside the real-time callback. Insert
// tempo boundaries so a straight line in beats stays straight across BPM changes.
internal sealed class ChannelAutomation {
    readonly record struct Target(long Frame, float Value);
    readonly Target[] volume, pan;

    public ChannelAutomation(UProject project, UTrackAutomation data) {
        volume = Compile(project, data, AutomationParameter.Volume);
        pan = Compile(project, data, AutomationParameter.Pan);
    }

    static Target[] Compile(UProject project, UTrackAutomation data, AutomationParameter parameter) {
        var points = data.Lane(parameter);
        if (points.Count == 0) return [];
        var ticks = points.Select(p => p.Tick).Concat(project.tempos.Select(t => t.position)
            .Where(t => t > points[0].Tick && t < points[^1].Tick)).Distinct().Order();
        var line = new List<Target>(points.Count);
        foreach (int tick in ticks) {
            long frame = checked((long)Math.Round(project.timeAxis.TickPosToMsPos(tick) * AudioSettings.SampleRate / 1000));
            var next = new Target(frame, (float)data.At(parameter, tick));
            if (line.Count > 0 && line[^1].Frame == frame) line[^1] = next;
            else line.Add(next);
        }
        return line.ToArray();
    }

    // Seek once per block. Using absolute frame positions keeps a loop wrap
    // and a render starting mid-phrase identical to the same slice of a full mix.
    struct Reader {
        readonly Target[] points;
        int next;
        Target from;
        double slope;
        public Reader(Target[] points, int frame) {
            this.points = points;
            if (points.Length == 0) return;
            int lo = 0, hi = points.Length;
            while (lo < hi) {
                int mid = lo + (hi - lo) / 2;
                if (points[mid].Frame < frame) lo = mid + 1;
                else hi = mid;
            }
            next = Math.Max(0, lo - 1);
            from = points[0];
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Read(int frame) {
            while (next < points.Length && frame >= points[next].Frame) {
                from = points[next++];
                slope = next == points.Length ? 0 :
                    (double)(points[next].Value - from.Value) / (points[next].Frame - from.Frame);
            }
            return (float)(from.Value + (frame - from.Frame) * slope);
        }
    }

    public void Mix(int position, ReadOnlySpan<float> input, Span<float> output, float basePan,
            float target, ref float gain) {
        int frame = position / 2;
        var db = new Reader(volume, frame);
        var balance = new Reader(pan, frame);
        var normal = MusicMath.PanToChannelVolumes(basePan);
        int i = 0;
        while (i < input.Length) {
            float v = db.Read(frame);
            float trim = v <= -60 ? 0 : v == 0 ? 1 : MathF.Pow(10, v * .05f);
            var (left, right) = pan.Length == 0 ? normal : MusicMath.PanToChannelVolumes(basePan + balance.Read(frame));
            if (((position + i) & 1) == 0) {
                output[i] += input[i] * Step(ref gain, target) * trim * left;
                i++;
            }
            if (i < input.Length) {
                output[i] += input[i] * Step(ref gain, target) * trim * right;
                i++;
            }
            frame++;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float Step(ref float current, float target) {
        if (target > current) current = Math.Min(target, current + .0005f);
        else if (target < current) current = Math.Max(target, current - .0005f);
        return current;
    }
}
