using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using OpenUtau.Core.SignalChain;

namespace OpenUtau.Core.Vst {
    // One prepared timeline per instrument instance. IDs identify individual note lifetimes,
    // including overlapping notes on the same bus, channel and key.
    // The local control pipe transmits this value between two copies of the same
    // executable. Pack explicitly so no uninitialized padding crosses the pipe.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal readonly record struct InstrumentNote(int Id, long Start, long End, int Key,
        float Velocity, int Channel = 0, int Bus = 0);

    internal readonly record struct InstrumentEvent(int Offset, int Id, bool On, int Key,
        float Velocity, int Channel, int Bus);

    // Each bus owns planar buffers allocated during setup. The event input is independent
    // of audio inputs, which may be empty even when the instrument has several outputs.
    internal readonly record struct InstrumentAudioBus(float[][] Channels);

    internal interface IVstInstrumentProcessor {
        void ResetVoices();
        void Process(long samplePosition, int frames, ReadOnlySpan<InstrumentEvent> events,
            ReadOnlySpan<InstrumentAudioBus> inputs, ReadOnlySpan<InstrumentAudioBus> outputs);
    }

    // Prepare off the audio thread. A player belongs to one playback or export session.
    internal sealed class InstrumentPlayer {
        readonly record struct Edge(long Sample, int Index, bool On);
        readonly IVstInstrumentProcessor processor;
        readonly InstrumentNote[] notes;
        internal InstrumentNote[] Schedule => notes;
        internal int PeakVoices { get; }
        readonly Edge[] edges;
        readonly long[] lastEnd;
        readonly InstrumentEvent[] scratch;
        readonly PlaybackLoop? loop;
        readonly Dictionary<int, int>? index;
        InstrumentPlayer? previous;
        readonly InstrumentEvent[] wrap;
        readonly int loopCursor;
        long? next;
        int cursor;

        internal InstrumentPlayer(IVstInstrumentProcessor processor, IEnumerable<InstrumentNote> source,
                PlaybackLoop? loop = null, bool editable = false, int releaseCapacity = 4096) {
            this.processor = processor;
            this.loop = loop;
            // A captured piano roll is frequently already ordered. For polyphony
            // sort small references to notes instead of two full copies per note.
            notes = source.ToArray();
            static int CompareNotes(InstrumentNote a, InstrumentNote b) =>
                a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.Id.CompareTo(b.Id);
            for (int i = 1; i < notes.Length; ++i) {
                if (CompareNotes(notes[i - 1], notes[i]) <= 0) continue;
                Array.Sort(notes, CompareNotes);
                break;
            }
            HashSet<int>? ids = null;
            int CompareEdges(Edge a, Edge b) {
                if (a.Sample != b.Sample) return a.Sample.CompareTo(b.Sample);
                // Release before retrigger at the same sample.
                return a.On != b.On ? a.On.CompareTo(b.On) : notes[a.Index].Id.CompareTo(notes[b.Index].Id);
            }
            edges = new Edge[checked(notes.Length * 2)];
            bool ordered = true;
            lastEnd = new long[notes.Length];
            long longest = long.MinValue;
            for (int i = 0; i < notes.Length; ++i) {
                var n = notes[i];
                // Consecutive IDs are unique by construction. As soon as the
                // order differs, validate against the entire preceding prefix.
                if (ids == null && n.Id != i) {
                    ids = new HashSet<int>(notes.Length);
                    for (int p = 0; p < i; ++p) ids.Add(p);
                }
                if (n.Id < 0 || ids?.Add(n.Id) == false || n.Start >= n.End || n.Key is < 0 or > 127 ||
                        n.Channel is < 0 or > 15 || n.Bus < 0 || !float.IsFinite(n.Velocity) ||
                        n.Velocity is <= 0 or > 1)
                    throw new ArgumentException("Invalid instrument note or duplicate note ID.", nameof(source));
                if (n.Start < longest) ordered = false;
                lastEnd[i] = longest = Math.Max(longest, n.End);
                edges[i * 2] = new Edge(n.Start, i, true);
                edges[i * 2 + 1] = new Edge(n.End, i, false);
            }
            if (!ordered) Array.Sort(edges, CompareEdges);
            // The interactive worker can replace the score at the next unrendered
            // block. Allocate its lookup and release capacity on the control thread.
            if (editable) {
                index = new Dictionary<int, int>(notes.Length);
                for (int i = 0; i < notes.Length; ++i) index.Add(notes[i].Id, i);
                int held = 0;
                foreach (var edge in edges) {
                    held += edge.On ? 1 : -1;
                    PeakVoices = Math.Max(PeakVoices, held);
                }
            }
            scratch = new InstrumentEvent[checked(edges.Length + (editable ? releaseCapacity : 0))];
            if (loop is { } range) {
                // The last block excludes End. Release each still-held ID before
                // chasing ties and retriggering notes at First. No reset of DSP/FX.
                wrap = notes.Where(n => n.Start < range.End && n.End >= range.End)
                    .Select(n => Event(n, 0, false))
                    .Concat(notes.Where(n => n.Start < range.First && n.End > range.First)
                        .Select(n => Event(n, 0, true))).ToArray();
                loopCursor = FindEdge(range.First);
            } else wrap = Array.Empty<InstrumentEvent>();
        }

        int FindEdge(long start) {
            int lo = 0, hi = edges.Length;
            while (lo < hi) {
                int mid = lo + (hi - lo) / 2;
                var e = edges[mid];
                if (e.Sample < start || (e.Sample == start && !e.On)) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        // Prefix maxima preserve arbitrarily long notes spanning the playhead.
        int FirstPossibleHeldNote(long start) {
            int lo = 0, hi = lastEnd.Length;
            while (lo < hi) {
                int mid = lo + (hi - lo) / 2;
                if (lastEnd[mid] <= start) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        // Only after joining the previous producer and releasing its voices.
        internal void Rewind() {
            cursor = 0;
            next = null;
            previous = null;
        }

        internal void ContinueFrom(InstrumentPlayer prior) {
            if (prior.next.HasValue) previous = prior;
        }

        bool Continues(InstrumentNote old, long start) {
            if (index == null || !index.TryGetValue(old.Id, out int i)) return false;
            ref readonly var note = ref notes[i];
            return note.Start == old.Start && note.End > start && note.Key == old.Key &&
                note.Velocity == old.Velocity && note.Channel == old.Channel && note.Bus == old.Bus;
        }

        int Transition(InstrumentPlayer prior, long start) {
            long oldEnd = prior.next!.Value;
            int count = 0;
            for (int i = prior.FirstPossibleHeldNote(oldEnd - 1); i < prior.notes.Length; ++i) {
                var note = prior.notes[i];
                if (note.Start >= oldEnd) break;
                if (note.End >= oldEnd && !(oldEnd == start && Continues(note, start)))
                    scratch[count++] = Event(note, 0, false);
            }
            for (int i = FirstPossibleHeldNote(start); i < notes.Length; ++i) {
                var note = notes[i];
                if (note.Start >= start) break;
                if (note.End > start && !(oldEnd == start && prior.index != null &&
                        prior.index.TryGetValue(note.Id, out int old) && prior.notes[old].End >= start &&
                        Continues(prior.notes[old], start)))
                    scratch[count++] = Event(note, 0, true);
            }
            cursor = FindEdge(start);
            return count;
        }

        internal void Stop() {
            processor.ResetVoices();
            Rewind();
        }

        static InstrumentEvent Event(InstrumentNote n, int offset, bool on) =>
            new(offset,n.Id,on,n.Key,on ? n.Velocity : 0,n.Channel,n.Bus);

        internal void Process(long start, int frames, ReadOnlySpan<InstrumentAudioBus> inputs,
                ReadOnlySpan<InstrumentAudioBus> outputs) {
            if (frames <= 0) throw new ArgumentOutOfRangeException(nameof(frames));
            long end = checked(start + frames);
            int count = 0;
            if (previous != null) {
                count = Transition(previous, start);
                previous = null;
            } else if (loop is { } range && next == range.End && start == range.First) {
                wrap.CopyTo(scratch, 0);
                count = wrap.Length;
                cursor = loopCursor;
            } else if (next != start) {
                if (next.HasValue) processor.ResetVoices();
                cursor = FindEdge(start);
                for (int i = FirstPossibleHeldNote(start); i < notes.Length && notes[i].Start < start; i++) {
                    if (notes[i].End > start) scratch[count++] = Event(notes[i], 0, true);
                }
            }
            while (cursor < edges.Length && edges[cursor].Sample < end) {
                var edge = edges[cursor++];
                scratch[count++] = Event(notes[edge.Index],(int)(edge.Sample-start),edge.On);
            }
            // Empty blocks still advance envelopes and release tails.
            processor.Process(start,frames,scratch.AsSpan(0,count),inputs,outputs);
            next = end;
        }
    }
}
