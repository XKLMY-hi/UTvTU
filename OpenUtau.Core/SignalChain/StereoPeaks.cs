using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace OpenUtau.Core.SignalChain;

/// <summary>
/// One peak pair per consumer. Audio publishes one pair per block and
/// the UI drains both sides at the same instant, even across an odd cut.
/// Samples are already absolute magnitudes from MixBuffer.StereoPeak.
/// </summary>
internal sealed class StereoPeaks {
    long peaks;

    static long Pack(float left, float right) =>
        ((long)BitConverter.SingleToInt32Bits(left) << 32) | BitConverter.SingleToUInt32Bits(right);
    static float Left(long pair) => BitConverter.Int32BitsToSingle((int)(pair >> 32));
    static float Right(long pair) => BitConverter.Int32BitsToSingle((int)pair);
    static float Max(long pair) => MathF.Max(Left(pair), Right(pair));

    internal float LinearPeak {
        get => Max(Volatile.Read(ref peaks));
        set => Interlocked.Exchange(ref peaks, Pack(value, value));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Push(int position, float first, float second) {
        if ((position & 1) != 0) (first, second) = (second, first);
        long previous = Volatile.Read(ref peaks);
        while (true) {
            float left = Left(previous);
            float right = Right(previous);
            if (first <= left && second <= right) return;
            long next = Pack(MathF.Max(left, first), MathF.Max(right, second));
            long observed = Interlocked.CompareExchange(ref peaks, next, previous);
            if (observed == previous) return;
            previous = observed;
        }
    }

    static float Db(float sample, float ceiling) =>
        sample <= .001f ? -60f : Math.Clamp(20f * MathF.Log10(sample), -60f, ceiling);

    internal float TakeMaximum(float ceiling = 0) => Db(Max(Interlocked.Exchange(ref peaks, 0)), ceiling);

    internal (float Left, float Right) Take() {
        long pair = Interlocked.Exchange(ref peaks, 0);
        return (Db(Left(pair), 12), Db(Right(pair), 12));
    }

    internal void Clear() => Interlocked.Exchange(ref peaks, 0);
}
