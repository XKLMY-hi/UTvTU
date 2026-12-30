using System;
using System.Threading;
using System.Runtime.CompilerServices;
using OpenUtau.Core.SignalChain;

namespace OpenUtau.Core.Vst;

// Sums stereo at absolute project positions. Never blocks the vocal or audio tracks
// on plug-in DSP. A drop is local to this voice, with a short ramp to/from silence.
internal sealed class LiveInstrumentSource : ISignalSource {
    const int RampFrames = 64;
    readonly LiveInstrumentPlan plan;
    readonly InstrumentStream? ring;
    readonly float[] data;
    readonly InstrumentSnapshot? snapshot;
    readonly int generation;
    int scoreEnd;
    int underruns;
    int loopCursor;
    float left, right;
    int missing, recovering;
    int envelopeIndex;
    int carryPosition = -1;
    float carry;

    internal LiveInstrumentSource(LiveInstrumentPlan plan, InstrumentStream ring, int generation, int start = 0) {
        this.plan = plan;
        scoreEnd = plan.End;
        loopCursor = start;
        this.ring = ring;
        this.generation = generation;
        data = new float[2 * AudioSettings.BlockSize];
    }

    // An independent offline render uses the exact same positions and gain envelope.
    internal LiveInstrumentSource(LiveInstrumentPlan plan, float[] samples) {
        this.plan = plan;
        scoreEnd = plan.End;
        data = samples;
        if (samples.Length != 2 * (plan.End - plan.First)) throw new ArgumentException(nameof(samples));
    }

    internal LiveInstrumentSource(LiveInstrumentPlan plan, InstrumentSnapshot snapshot) {
        if (snapshot.Count != 2 * (plan.End - plan.First)) throw new ArgumentException(nameof(snapshot));
        this.plan = plan;
        scoreEnd = plan.End;
        this.snapshot = snapshot;
        data = [];
    }

    int retired;
    internal int Generation => generation;
    internal bool CanRevise(LiveInstrumentPlan next) =>
        ring != null && Volatile.Read(ref retired) == 0 && !Failed &&
        plan.Revisable && next.Revisable && next.Sound == plan.Sound &&
        next.TrackNo == plan.TrackNo && next.First >= plan.First &&
        plan.Clock.Changes.AsSpan().SequenceEqual(next.Clock.Changes);
    internal void MoveEnd(int end) => Volatile.Write(ref scoreEnd, end);
    internal bool FromScore => plan.Sound.ScoreLane >= 0;
    internal int BufferedFrames => ring?.BufferedFrames(generation) ?? 0;
    internal int Underruns => Volatile.Read(ref underruns);
    internal bool Failed => ring?.Failed(generation) == true;
    internal void Retire() {
        Interlocked.Exchange(ref retired, 1);
        ring?.Retire(generation);
    }
    public bool IsReady(int position, int count) => true;

    // Search only at an envelope boundary. A loop or seek
    // may put the next buffer anywhere in the score.
    float NoteGain(InstrumentEnvelope[] shapes, int frame) {
        if (frame < shapes[envelopeIndex].Start ||
                envelopeIndex + 1 < shapes.Length && shapes[envelopeIndex + 1].Start <= frame) {
            int low = 0, high = shapes.Length;
            while (low + 1 < high) {
                int mid = low + (high - low) / 2;
                if (shapes[mid].Start <= frame) low = mid;
                else high = mid;
            }
            envelopeIndex = low;
        }
        return shapes[envelopeIndex].Gain(frame);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public int Mix(int position, float[] buffer, int index, int count) {
        int lastFrame = Volatile.Read(ref scoreEnd);
        bool looping = plan.Loop.HasValue;
        int first = looping ? position : Math.Max(position, plan.First * 2);
        int end = looping ? position + count : Math.Min(position + count, lastFrame * 2);
        if (first >= end) return end;
        if ((first & 1) != 0 && first == carryPosition) {
            buffer[index + first - position] += carry;
            first++;
        }
        int frame = first / 2;
        int last = (end + 1) / 2;
        bool shortBlock = false;
        while (frame < last) {
            int offset = 0;
            float[] block = data;
            if (ring == null) {
                int sample = 2 * (frame - plan.First);
                if (snapshot == null) offset = sample;
                else block = snapshot.Read(sample, out offset);
            }
            int length = Math.Min(last - frame, (block.Length - offset) / 2);
            int ready = length;
            if (ring != null) {
                // The shared cursor is monotonic even when the project position
                // wraps in the middle of the output buffer.
                ready = ring.Read(generation, looping ? loopCursor : frame, data.AsSpan(0, 2 * length));
                if (looping) loopCursor += length;
                shortBlock |= ready < length;
            }

            int stop = frame + length;
            int dest = index + 2 * frame - position;
            if (plan.OutputFades == null && ready == length && missing == 0 && recovering == 0 &&
                    2 * frame >= first && 2 * stop <= end &&
                    frame - plan.First >= plan.FadeIn && lastFrame - stop >= plan.FadeOut) {
                int n = 2 * length;
                MixBuffer.Sum(block, offset, buffer, dest, n);
                left = block[offset + n - 2];
                right = block[offset + n - 1];
                frame = stop;
                continue;
            }
            int availableEnd = frame + ready;
            for (; frame < stop; frame++, offset += 2, dest += 2) {
                float l, r;
                if (frame < availableEnd) {
                    if (missing > 0) {
                        missing = 0;
                        recovering = RampFrames;
                    }
                    if (frame < plan.First || frame >= lastFrame) {
                        left = right = 0;
                        continue;
                    }
                    float gain = plan.OutputFades is { } shapes ? NoteGain(shapes, frame) : 1;
                    if (frame - plan.First < plan.FadeIn) gain *= (float)(frame - plan.First) / plan.FadeIn;
                    if (lastFrame - frame <= plan.FadeOut) gain *= (float)(lastFrame - frame - 1) / plan.FadeOut;
                    if (recovering > 0) gain *= 1 - (float)--recovering / RampFrames;
                    left = l = block[offset] * gain;
                    right = r = block[offset + 1] * gain;
                } else {
                    missing = Math.Min(RampFrames, missing + 1);
                    float gain = 1 - (float)missing / RampFrames;
                    l = left * gain;
                    r = right * gain;
                }
                if (2 * frame >= first) buffer[dest] += l;
                if (2 * frame + 1 < end) buffer[dest + 1] += r;
                else {
                    carryPosition = 2 * frame + 1;
                    carry = r;
                }
            }
        }
        if (shortBlock) Interlocked.Increment(ref underruns);
        return end;
    }
}
