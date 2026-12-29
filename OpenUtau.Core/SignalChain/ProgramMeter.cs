using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace OpenUtau.Core.SignalChain;

/// <summary>LUFS and dBTP. Null means that the window is incomplete or no block passed the gate.</summary>
public readonly record struct ProgramLevels(double? Momentary, double? ShortTerm, double? Integrated, double? TruePeak);

/// <summary>
/// Stereo playback meter after the master fader. ITU-R BS.1770-5 Annexes 1 and 2,
/// EBU Tech 3341 windows. Never retain the recording or change the samples.
/// The callback owns the filters. The UI only reads the four published numbers.
/// </summary>
internal sealed class ProgramMeter {
    readonly int hop;
    readonly Weighting left, right;
    readonly Interpolator peakL = new(), peakR = new();
    readonly double[] energy = new double[30];
    readonly Gate gate = new();
    int index, filled, frames;
    double sum;
    float peak, pendingLeft;
    bool pending, finished;
    double momentary = double.NaN, shortTerm = double.NaN, integrated = double.NaN, truePeak = double.NaN;

    internal ProgramMeter(int rate) {
        hop = Math.Max(1, (int)Math.Round(rate * .1));
        left = new Weighting(rate);
        right = new Weighting(rate);
    }

    static double? Read(ref double value) {
        double db = Volatile.Read(ref value);
        return double.IsNaN(db) ? null : db;
    }

    internal ProgramLevels Reading => new(Read(ref momentary), Read(ref shortTerm), Read(ref integrated), Read(ref truePeak));

    // Optimize the per-frame filters from the first block. In tier 0 the
    // interpolators otherwise run several times slower until promotion.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Add(float[] data, int offset, int count, int position) {
        if (count <= 0 || finished) return;
        int end = offset + count;
        if ((position & 1) != 0) Frame(pending ? pendingLeft : 0, data[offset++]);
        while (offset + 1 < end) {
            Frame(data[offset], data[offset + 1]);
            offset += 2;
        }
        pending = offset < end;
        if (pending) pendingLeft = data[offset];
        PublishPeak();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void Frame(float l, float r) {
        if (!float.IsFinite(l)) l = 0;
        if (!float.IsFinite(r)) r = 0;
        sum += left.Power(l) + right.Power(r);
        peak = MathF.Max(peak, MathF.Max(peakL.Push(l), peakR.Push(r)));
        if (++frames == hop) Advance();
    }

    // Count every complete 400 ms window once, independent of callback size.
    void Advance() {
        energy[index] = sum / hop;
        index = (index + 1) % energy.Length;
        filled = Math.Min(filled + 1, energy.Length);
        frames = 0;
        sum = 0;
        left.FlushTinyValues();
        right.FlushTinyValues();
        if (filled < 4) return;
        double window = 0;
        for (int i = 1; i <= 4; ++i) window += energy[(index + energy.Length - i) % energy.Length];
        double value = Loudness(window * .25);
        Volatile.Write(ref momentary, value);
        if (value > -70) Volatile.Write(ref integrated, gate.Include(window * .25, value));
        if (filled < energy.Length) return;
        double total = 0;
        foreach (var slice in energy) total += slice;
        Volatile.Write(ref shortTerm, Loudness(total / energy.Length));
    }

    static double Loudness(double power) => power < 1e-20 ? double.NegativeInfinity : 10 * Math.Log10(power) - .691;

    void PublishPeak() => Volatile.Write(ref truePeak, peak > 0 ? 20 * Math.Log10(peak) : double.NegativeInfinity);

    internal void Finish() {
        if (finished) return;
        finished = true;
        if (pending) Frame(pendingLeft, 0);
        if (double.IsNaN(truePeak) && !pending) return;
        // Flush the interpolation tail only. Padding the energy windows would
        // manufacture a final gate block on short selections.
        for (int i = 0; i < Interpolator.Delay; ++i)
            peak = MathF.Max(peak, MathF.Max(peakL.Push(0), peakR.Push(0)));
        PublishPeak();
    }

    // A reverse cumulative histogram allows a changing relative gate without
    // scanning or allocating one entry per window during a long session.
    // The threshold has 0.01 LU resolution. Accepted power stays unquantized.
    sealed class Gate {
        const int Bins = 9401;
        readonly long[] counts = new long[Bins + 1];
        readonly double[] sums = new double[Bins + 1];
        long accepted;
        double total;

        static int Bin(double value) => Math.Clamp(1 + (int)Math.Round((24 - value) * 100), 1, Bins);
        internal double Include(double power, double value) {
            total += power;
            ++accepted;
            for (int i = Bin(value); i <= Bins; i += i & -i) {
                ++counts[i];
                sums[i] += power;
            }
            double cutoff = Loudness(total / accepted) - 10;
            if (cutoff <= -70) return Loudness(total / accepted);
            long above = 0;
            double gated = 0;
            for (int i = Bin(cutoff); i > 0; i -= i & -i) {
                above += counts[i];
                gated += sums[i];
            }
            return Loudness(gated / above);
        }
    }

    // Bilinear K-weighting for the source sample rate. The high pass stage
    // uses the unit numerator defined by BS.1770, without DC normalization.
    sealed class Weighting {
        Biquad shelf, highPass;
        internal Weighting(int rate) {
            double k = Math.Tan(Math.PI * 1681.97445 / rate);
            double shelfGain = Math.Pow(10, 3.999844 / 20);
            double middle = Math.Pow(shelfGain, .49966677);
            double slope = k / .70717524;
            double norm = 1 / (1 + slope + k * k);
            shelf = new((shelfGain + slope * middle + k * k) * norm,
                    (k * k - shelfGain) * 2 * norm, (shelfGain - slope * middle + k * k) * norm,
                    (k * k - 1) * 2 * norm, (1 - slope + k * k) * norm);
            k = Math.Tan(Math.PI * 38.13547 / rate);
            slope = k / .50032704;
            norm = 1 / (1 + slope + k * k);
            highPass = new(1, -2, 1, (k * k - 1) * 2 * norm, (1 - slope + k * k) * norm);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal double Power(float sample) {
            double weighted = highPass.Filter(shelf.Filter(sample));
            return weighted * weighted;
        }
        internal void FlushTinyValues() { shelf.FlushTinyValues(); highPass.FlushTinyValues(); }
    }

    struct Biquad(double b0, double b1, double b2, double a1, double a2) {
        double first, second;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal double Filter(double sample) {
            double y = sample * b0 + first;
            first = sample * b1 - y * a1 + second;
            second = sample * b2 - y * a2;
            return y;
        }
        internal void FlushTinyValues() {
            if (Math.Abs(first) + Math.Abs(second) < 1e-24) first = second = 0;
        }
    }

    // Four phases: the original sample and three fractional delays. The
    // normalized Blackman-windowed sinc kernels are computed once, off the
    // audio thread. A mirrored buffer keeps the inner loop contiguous.
    sealed class Interpolator {
        internal const int Delay = 12;
        const int Taps = 2 * Delay;
        static readonly Vector4[] weights = Build();
        readonly Vector4[] kernel = weights;
        readonly float[] samples = new float[Taps * 2];
        int cursor;

        static Vector4[] Build() {
            var result = new Vector4[Taps];
            for (int phase = 1; phase < 4; ++phase) {
                double sum = 0;
                for (int i = 0; i < Taps; ++i) {
                    double u = Math.PI * (i - Delay + 1 - phase * .25);
                    double window = .42 + .5 * Math.Cos(u / Delay) + .08 * Math.Cos(2 * u / Delay);
                    double weight = window * Math.Sin(u) / u;
                    sum += weight;
                    result[i][phase] = (float)weight;
                }
                for (int i = 0; i < Taps; ++i) result[i][phase] /= (float)sum;
            }
            return result;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal float Push(float sample) {
            samples[cursor] = samples[cursor + Taps] = sample;
            if (++cursor == Taps) cursor = 0;
            var phases = new Vector4(sample, 0, 0, 0);
            for (int i = 0; i < Taps; ++i) phases += kernel[i] * samples[cursor + i];
            phases = Vector4.Abs(phases);
            return MathF.Max(MathF.Max(phases.X, phases.Y), MathF.Max(phases.Z, phases.W));
        }
    }
}
