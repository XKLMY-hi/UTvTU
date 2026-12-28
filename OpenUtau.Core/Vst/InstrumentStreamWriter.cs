using System;
using System.Threading;

namespace OpenUtau.Core.Vst;

internal sealed record InstrumentStreamRequest(int Generation, int First, int End,
    InstrumentNote[] Notes, InstrumentClock Clock, int Ahead = 4096);

// A worker owns the plug-in for the whole project session. Only its transport is
// replaced on stop/seek. A dedicated producer is independent of ThreadPool starvation.
internal sealed class InstrumentStreamWriter : IDisposable {
    const int Block = InstrumentRender.Block;
    readonly InstrumentStream target;
    readonly InstrumentStreamRequest request;
    readonly InstrumentPlayer player;
    readonly int latency;
    readonly float[] stereo = new float[Block * 2];
    readonly InstrumentAudioBus[] output = { new(new[] { new float[Block], new float[Block] }) };
    readonly Thread thread;
    readonly ManualResetEventSlim primed = new();
    volatile bool stopping;
    Exception? failure;

    internal InstrumentStreamWriter(InstrumentStream target, IVstInstrumentProcessor processor,
            InstrumentStreamRequest request, int latency = 0) {
        if (request.Generation < 1 || request.First < 0 || request.End <= request.First ||
            request.End > int.MaxValue / 2 || request.Ahead < Block || request.Ahead > InstrumentStream.Capacity / 2 ||
            request.Clock.Rate != InstrumentRender.Rate || latency is < 0 or > InstrumentRender.Rate * 10)
            throw new ArgumentException("Invalid instrument stream range.");
        this.target = target;
        this.request = request;
        this.latency = latency;
        player = new InstrumentPlayer(processor, request.Notes);
        thread = new Thread(Produce) {
            IsBackground = true, Name = "VST3 timeline", Priority = ThreadPriority.AboveNormal,
        };
    }

    internal void Start() {
        thread.Start();
        // Control thread only. Playback starts with a filled queue, including any
        // discarded plug-in latency, even if the first note is on the first sample.
        primed.Wait();
        if (failure != null) throw new InvalidOperationException("Instrument prefill failed.", failure);
    }

    void Produce() {
        int generation = request.Generation;
        try {
            int position = request.First;
            int ahead = request.Ahead;
            target.Begin(generation, position);
            PrimeLatency(position);
            int observed = position;
            long lastMove = Environment.TickCount64;
            while (!stopping) {
                int read = target.Requested(generation);
                if (read == int.MaxValue || read >= request.End) break;
                if (read > position) {
                    // Recover on the actual clock. A short underrun keeps envelopes
                    // intact. For a large jump chase held notes instead of rendering the gap.
                    ahead = Math.Min(InstrumentStream.Capacity / 2, ahead * 2);
                    if (read - position > InstrumentStream.Capacity) {
                        position = read;
                        PrimeLatency(position);
                    }
                }
                if (read != observed) {
                    observed = read;
                    lastMove = Environment.TickCount64;
                }
                int limit = Math.Min(request.End, read + ahead);
                while (!stopping && position < limit) {
                    // Keep full plug-in blocks even with a 64/128/441-frame device.
                    int frames = Math.Min(Block, request.End - position);
                    player.Process((long)position + latency, frames, default, output);
                    var channels = output[0].Channels;
                    for (int i = 0; i < frames; i++) {
                        float left = channels[0][i], right = channels[1][i];
                        if (!float.IsFinite(left) || !float.IsFinite(right))
                            throw new InvalidOperationException("Non-finite instrument output.");
                        stereo[2 * i] = left;
                        stereo[2 * i + 1] = right;
                    }
                    target.Write(generation, position, stereo.AsSpan(0, frames * 2));
                    position += frames;
                }
                primed.Set();
                if (stopping || position >= request.End) return;
                target.WaitForRead(generation, read, ahead < 2048 || Environment.TickCount64 - lastMove > 250);
            }
        } catch (Exception ex) {
            failure = ex;
            target.Fail(generation);
        } finally { primed.Set(); }
    }

    void PrimeLatency(int position) {
        for (int i = 0; !stopping && i < latency; i += Block)
            player.Process((long)position + i, Math.Min(Block, latency - i), default, output);
    }

    public void Dispose() {
        stopping = true;
        target.Signal();
        if (thread.IsAlive) thread.Join();
        primed.Dispose();
    }
}
