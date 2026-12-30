using System;
using System.Collections.Generic;
using System.Threading;
using OpenUtau.Core.SignalChain;

namespace OpenUtau.Core.Vst;

internal sealed record InstrumentStreamRequest(int Generation, int First, int End,
    InstrumentNote[] Notes, InstrumentClock Clock, int Ahead = 4096, PlaybackLoop? Loop = null,
    bool Interactive = false, bool ReuseScore = false, bool Revisable = false) {
    // Only local built-in processors consume this. Keep the private VST pipe
    // and its packed MIDI records unchanged.
    internal InstrumentEnvelope[]? VoiceFades { get; init; }
}

// A worker owns the plug-in for the whole project session. Only its transport is
// replaced on stop/seek. A dedicated producer is independent of ThreadPool starvation.
internal sealed class InstrumentStreamWriter : IDisposable {
    const int Block = InstrumentRender.Block;
    // A fixed arrangement can be prepared well ahead of the device. Gain, pan
    // and inserts are downstream and remain interactive. An editor draft has a
    // different latency budget and stays close to the read cursor.
    internal const int Reserve = 48 * 1024;
    // Keep one more 4096-frame window in reserve once a score has
    // played for a second without edits. Live keys have a separate stream.
    const int SteadyScoreFrames = 8192;
    readonly InstrumentStream target;
    readonly InstrumentStreamRequest request;
    readonly IVstInstrumentProcessor processor;
    readonly InstrumentPcm? monitor;
    InstrumentPlayer player;
    InstrumentPlayer? pending;
    InstrumentNote[] currentNotes;
    // Used only by the serialized control thread, never by the audio producer.
    readonly Dictionary<(long, int, int, int), int> heads = new();
    int[] next = Array.Empty<int>();
    int nextNoteId;
    int releaseCapacity;
    // The control thread can move the final release while the producer fills.
    // Zero means that this generation can no longer accept a new schedule.
    int streamEnd;
    readonly int latency;
    readonly float[] stereo = new float[Block * 2];
    readonly InstrumentAudioBus[] output = { new(new[] { new float[Block], new float[Block] }) };
    readonly Thread thread;
    readonly ManualResetEventSlim primed = new();
    volatile bool stopping;
    Exception? failure;

    internal InstrumentStreamWriter(InstrumentStream target, IVstInstrumentProcessor processor,
            InstrumentStreamRequest request, int latency = 0, InstrumentPcm? monitor = null,
            InstrumentPlayer? prepared = null) {
        if (request.Generation < 1 || request.First < 0 || request.End <= request.First ||
            request.End > int.MaxValue / 2 || request.Ahead < Block || request.Ahead > InstrumentStream.Capacity / 2 ||
            request.Loop is { } loop && (loop.First < 0 || loop.First > request.First || loop.End != request.End) ||
            request.Clock.Rate != InstrumentRender.Rate || latency is < 0 or > InstrumentRender.Rate * 10)
            throw new ArgumentException("Invalid instrument stream range.");
        streamEnd = request.Loop.HasValue ? int.MaxValue - InstrumentStream.Capacity : request.End;
        this.target = target;
        this.request = request;
        this.latency = latency;
        this.processor = processor;
        this.monitor = request.Interactive ? monitor : null;
        bool revise = request.Interactive || request.Revisable;
        player = prepared ?? new InstrumentPlayer(processor, request.Notes, request.Loop, revise, releaseCapacity: 0);
        // A reused packet deliberately omits the MIDI. Its held voices still
        // have to be paired by identity when a new edit arrives.
        currentNotes = player.Schedule;
        releaseCapacity = player.PeakVoices;
        if (revise) {
            foreach (var note in currentNotes) nextNoteId = Math.Max(nextNoteId, checked(note.Id + 1));
        }
        player.Rewind();
        thread = new Thread(Produce) {
            IsBackground = true, Name = "VST3 timeline", Priority = ThreadPriority.AboveNormal,
        };
    }

    internal bool UpdateScore(int generation, InstrumentNote[] notes, int end = 0) {
        if (!(request.Interactive || request.Revisable) || generation != request.Generation || stopping) return false;
        int before = Volatile.Read(ref streamEnd);
        if (before == 0 || request.Revisable && !thread.IsAlive) return false;
        if (end == 0 || request.Loop.HasValue) end = before;
        else if (!request.Revisable || end <= request.First || end > int.MaxValue / 2) return false;
        // Deleting one event renumbers the editor's array. Retain IDs for
        // unchanged voices even after reordering, including overlapping keys.
        static (long, int, int, int) Identity(InstrumentNote n) => (n.Start, n.Key, n.Channel, n.Bus);
        // Build chains backwards to preserve FIFO pairing for coincident notes
        // without allocating one queue (and backing array) for every onset.
        heads.Clear();
        heads.EnsureCapacity(currentNotes.Length);
        if (next.Length < currentNotes.Length) next = new int[currentNotes.Length];
        for (int i = currentNotes.Length - 1; i >= 0; --i) {
            var key = Identity(currentNotes[i]);
            next[i] = heads.GetValueOrDefault(key, -1);
            heads[key] = i;
        }
        var score = new InstrumentNote[notes.Length];
        for (int i = 0; i < notes.Length; i++) {
            var note = notes[i];
            var key = Identity(note);
            int id;
            if (heads.TryGetValue(key, out int old) && old >= 0) {
                id = currentNotes[old].Id;
                heads[key] = next[old];
            } else id = checked(nextNoteId++);
            score[i] = note with { Id = id };
        }
        var replacement = new InstrumentPlayer(processor, score, request.Loop,
            editable: true, releaseCapacity: releaseCapacity);
        // More than one update can arrive before the same audio block. Reserve
        // enough release events for whichever schedule the producer is on.
        releaseCapacity = Math.Max(releaseCapacity, replacement.PeakVoices);
        currentNotes = score;
        Interlocked.Exchange(ref pending, replacement);
        // If Fill won the race to the final block, the host must prepare a new stream.
        return Interlocked.CompareExchange(ref streamEnd, end, before) == before;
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
            Fill(generation);
            // Release a retired fixed score while the transport is idle, without
            // waiting for another Play. Published PCM remains valid in the ring.
            // A draft may still have live keys or uncommitted controller changes.
            if (!stopping && !request.Interactive) processor.ResetVoices();
        } catch (Exception ex) {
            failure = ex;
            target.Fail(generation);
        } finally {
            Volatile.Write(ref streamEnd, 0);
            primed.Set();
        }
    }

    void Fill(int generation) {
        int position = request.First;
        int ahead = request.Ahead;
        var observedSchedule = player;
        long steadyAt = (long)position + InstrumentRender.Rate;
        bool firstFill = true;
        target.Begin(generation, position);
        PrimeLatency(position);
        int observed = position;
        long lastMove = Environment.TickCount64;
        while (!stopping) {
            int read = target.Requested(generation);
            if (read == int.MaxValue) return;
            int end = Volatile.Read(ref streamEnd);
            if (read >= end || position >= end) {
                if (Interlocked.CompareExchange(ref streamEnd, 0, end) == end) return;
                continue;
            }
            if (request.Revisable && !request.Interactive) {
                // A replacement can arrive in the middle of a fill. Detect
                // both queued and already adopted changes. Let buffered audio
                // drain naturally without interrupting voices or rewinding DSP.
                if (player != observedSchedule || Volatile.Read(ref pending) != null) {
                    observedSchedule = player;
                    steadyAt = (long)read + InstrumentRender.Rate;
                    ahead = request.Ahead;
                } else if (read >= steadyAt) {
                    ahead = Math.Max(ahead, SteadyScoreFrames);
                }
            }
            if (read > position) {
                // Recover on the actual clock. A short underrun keeps envelopes
                // intact. For a large jump chase held notes instead of rendering the gap.
                ahead = Math.Max(ahead, Math.Min(request.Interactive ? 8192 : Reserve, ahead * 2));
                if (read - position > InstrumentRender.Rate / 4) {
                    position = read;
                    PrimeLatency(position);
                }
            }
            if (read != observed) {
                observed = read;
                lastMove = Environment.TickCount64;
            }
            int limit = Math.Min(end, read + ahead);
            while (!stopping && position < limit) {
                // Stop filling immediately on stop, even if a long reserve
                // would otherwise keep this instrument busy for many blocks.
                if (target.Requested(generation) == int.MaxValue) return;
                // Keep full plug-in blocks even with a 64/128/441-frame device.
                int frames = Process((long)position + latency, Math.Min(Block, end - position));
                var channels = output[0].Channels;
                for (int i = 0; i < frames; i++) {
                    float left = channels[0][i], right = channels[1][i];
                    if (!float.IsFinite(left) || !float.IsFinite(right))
                        throw new InvalidOperationException("Non-finite instrument output.");
                    stereo[2 * i] = left;
                    stereo[2 * i + 1] = right;
                }
                target.Write(generation, position, stereo.AsSpan(0, frames * 2));
                monitor?.Write(position, stereo, 0, frames);
                position += frames;
            }
            if (firstFill) {
                firstFill = false;
                primed.Set();
                if (!request.Interactive && position < end) {
                    // Do not make Play/Seek wait for this extra reserve, and
                    // do not compete with the device callback at high priority.
                    thread.Priority = ThreadPriority.Normal;
                    if (!request.Revisable) ahead = Reserve;
                    continue;
                }
            }
            if (stopping || position >= end) continue;
            // A full arrangement buffer can sleep through multiple device
            // periods. Interactive instruments still respond within a block.
            target.WaitForRead(generation, read, ahead < 2048 || Environment.TickCount64 - lastMove > 250,
                request.Interactive ? 6 : request.Revisable ? 12 : 24);
        }
    }

    void PrimeLatency(int position) {
        for (int i = 0; !stopping && i < latency;)
            i += Process((long)position + i, Math.Min(Block, latency - i));
    }

    int Process(long cursor, int frames) {
        if (Volatile.Read(ref pending) != null && Interlocked.Exchange(ref pending, null) is { } next) {
            next.ContinueFrom(player);
            player = next;
        }
        if (request.Loop is { } loop) {
            cursor = loop.MapFrame(cursor);
            frames = Math.Min(frames, loop.End - (int)cursor);
        }
        player.Process(cursor, frames, default, output);
        return frames;
    }

    public void Dispose() {
        stopping = true;
        target.Signal();
        if (thread.IsAlive) thread.Join();
        primed.Dispose();
    }
}
