using System;
using System.Linq;

namespace OpenUtau.Core.Vst;

// A worker only needs the clip's transport, never a mutable project or executable project data.
// Offsets use the same sample rounding as UInstrumentClip.Schedule, including on a tempo change.
internal sealed record InstrumentClock(int Rate, long Origin, InstrumentClock.Segment[] Changes) {
    internal readonly record struct Segment(long Offset, double Quarter, double Tempo, int Numerator, int Denominator);

    internal static InstrumentClock Capture(TimeAxis axis, int origin, int rate, int resolution) {
        if (rate <= 0 || resolution <= 0) throw new ArgumentOutOfRangeException();
        double start = axis.TickPosToMsPos(origin);
        long Sample(double ms) => checked((long)Math.Round(ms * rate / 1000));
        // TimeAxis inserts a tempo segment at each signature change, even at constant BPM.
        var changes = axis.TemposBetweenTicks(origin, int.MaxValue)
            .Select(t => t.position).Where(tick => tick > origin).Prepend(origin)
            .Select(tick => {
                var signature = axis.TimeSignatureAtTick(tick);
                return new Segment(Sample(axis.TickPosToMsPos(tick) - start), (double)tick / resolution,
                    axis.GetBpmAtTick(tick), signature.beatPerBar, signature.beatUnit);
            }).ToArray();
        return new InstrumentClock(rate, Sample(start), changes);
    }

    // A process block may not straddle a meter or tempo boundary.
    internal VstExportContext At(long offset, ref int frames) {
        int lo = 0, hi = Changes.Length;
        while (lo + 1 < hi) {
            int mid = lo + (hi - lo) / 2;
            if (Changes[mid].Offset <= offset) lo = mid;
            else hi = mid;
        }
        var s = Changes[lo];
        if (hi < Changes.Length) frames = (int)Math.Min(frames, Changes[hi].Offset - offset);
        double quarter = s.Quarter + (offset - s.Offset) * s.Tempo / (Rate * 60d);
        return new VstExportContext(checked(Origin + offset), quarter, s.Tempo, s.Numerator, s.Denominator);
    }
}
