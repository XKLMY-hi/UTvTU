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

    // Interpolate linear gains at 1/64 dB and equal-power pan at 1/8 unit.
    // Build the shared tables when the first lane is prepared off the audio
    // thread. Keep the -60 dB mute discontinuity out of the interpolator.
    const int DbSteps = 64;
    const int PanSteps = 8;
    static readonly float[] levels = new float[72 * DbSteps + 1];
    static readonly (float Left, float Right)[] pans = new (float, float)[200 * PanSteps + 1];

    static ChannelAutomation() {
        for (int i = 0; i < levels.Length; ++i)
            levels[i] = (float)Math.Pow(10, (i - 60 * DbSteps) / (20d * DbSteps));
        for (int i = 0; i < pans.Length; ++i)
            pans[i] = MusicMath.PanToChannelVolumes(i / (float)PanSteps - 100);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float Trim(float db) {
        if (db <= -60) return 0;
        if (db >= 12) return levels[^1];
        if (db == 0) return 1;
        float x = db * DbSteps;
        float lower = MathF.Floor(x);
        int i = (int)lower + 60 * DbSteps;
        float a = levels[i];
        return a + (x - lower) * (levels[i + 1] - a);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static (float, float) Balance(float pan) {
        if (pan <= -100) return pans[0];
        if (pan >= 100) return pans[^1];
        if (!float.IsFinite(pan)) return pans[100 * PanSteps];
        float x = pan * PanSteps;
        float lower = MathF.Floor(x);
        int i = (int)lower + 100 * PanSteps;
        var a = pans[i];
        var b = pans[i + 1];
        float fraction = x - lower;
        return (a.Left + fraction * (b.Left - a.Left), a.Right + fraction * (b.Right - a.Right));
    }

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
        // Limit both automation lanes to a common span. Within that span the
        // slope does not change, so the inner loop never searches for points.
        public int FramesUntilChange(int frame, int count) {
            while (next < points.Length && frame >= points[next].Frame) {
                from = points[next++];
                slope = next == points.Length ? 0 :
                    (double)(points[next].Value - from.Value) / (points[next].Frame - from.Frame);
            }
            return next < points.Length ? (int)Math.Min(count, points[next].Frame - frame) : count;
        }

        internal bool Constant => slope == 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Read(int frame) => (float)(from.Value + (frame - from.Frame) * slope);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Mix(int position, ReadOnlySpan<float> input, Span<float> output, float basePan,
            float target, ref float gain) {
        int frame = position / 2;
        var db = new Reader(volume, frame);
        var balance = new Reader(pan, frame);
        var normal = pan.Length == 0 ? MusicMath.PanToChannelVolumes(basePan) : default;
        int i = 0;
        while (i < input.Length) {
            // An odd slice may begin on the right channel or end on the left.
            int odd = (position + i) & 1;
            int length = db.FramesUntilChange(frame, (input.Length - i + odd + 1) / 2);
            length = balance.FramesUntilChange(frame, length);
            int end = Math.Min(input.Length, i + 2 * length - odd);
            float trim = db.Constant ? Trim(db.Read(frame)) : 1;
            var (left, right) = pan.Length == 0 ? normal :
                balance.Constant ? Balance(basePan + balance.Read(frame)) : default;
            for (; i < end; frame++) {
                if (!db.Constant) trim = Trim(db.Read(frame));
                if (!balance.Constant) (left, right) = Balance(basePan + balance.Read(frame));
                if (((position + i) & 1) == 0) {
                    output[i] += input[i] * Step(ref gain, target) * trim * left;
                    i++;
                }
                if (i < end) {
                    output[i] += input[i] * Step(ref gain, target) * trim * right;
                    i++;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float Step(ref float current, float target) {
        if (target > current) current = Math.Min(target, current + .0005f);
        else if (target < current) current = Math.Max(target, current - .0005f);
        return current;
    }
}
