using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.SignalChain;

namespace OpenUtau.Core.Vst {
    // One prepared timeline per instrument instance. IDs identify individual note lifetimes,
    // including overlapping notes on the same bus, channel and key.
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
        readonly record struct Edge(long Sample, InstrumentNote Note, bool On);
        readonly IVstInstrumentProcessor processor;
        readonly InstrumentNote[] notes;
        readonly Edge[] edges;
        readonly long[] lastEnd;
        readonly InstrumentEvent[] scratch;
        readonly PlaybackLoop? loop;
        readonly Dictionary<int, InstrumentNote>? index;
        InstrumentPlayer? previous;
        readonly InstrumentEvent[] wrap;
        readonly int loopCursor;
        long? next;
        int cursor;

        internal InstrumentPlayer(IVstInstrumentProcessor processor, IEnumerable<InstrumentNote> source,
                PlaybackLoop? loop = null, bool editable = false) {
            this.processor = processor;
            this.loop = loop;
            notes = source.OrderBy(n => n.Start).ThenBy(n => n.Id).ToArray();
            var ids = new HashSet<int>();
            var sorted = new List<Edge>(checked(notes.Length * 2));
            lastEnd = new long[notes.Length];
            long longest = long.MinValue;
            int pos = 0;
            foreach (var n in notes) {
                if (n.Id < 0 || !ids.Add(n.Id) || n.Start >= n.End || n.Key is < 0 or > 127 ||
                        n.Channel is < 0 or > 15 || n.Bus < 0 || !float.IsFinite(n.Velocity) ||
                        n.Velocity is <= 0 or > 1)
                    throw new ArgumentException("Invalid instrument note or duplicate note ID.", nameof(source));
                lastEnd[pos++] = longest = Math.Max(longest, n.End);
                sorted.Add(new Edge(n.Start,n,true));
                sorted.Add(new Edge(n.End,n,false));
            }
            // Release before retrigger at the same sample.
            edges = sorted.OrderBy(e => e.Sample).ThenBy(e => e.On).ThenBy(e => e.Note.Id).ToArray();
            // The interactive worker can replace the score at the next unrendered
            // block. Allocate its lookup and release capacity on the control thread.
            if (editable) index = notes.ToDictionary(n => n.Id);
            scratch = new InstrumentEvent[edges.Length + (editable ? 4096 : 0)];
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

        bool Continues(InstrumentNote old, long start) =>
            index != null && index.TryGetValue(old.Id, out var note) && note.Start == old.Start &&
            note.End > start && note.Key == old.Key && note.Velocity == old.Velocity &&
            note.Channel == old.Channel && note.Bus == old.Bus;

        int Transition(InstrumentPlayer prior, long start) {
            long oldEnd = prior.next!.Value;
            int count = 0;
            foreach (var note in prior.notes) {
                if (note.Start >= oldEnd) break;
                if (note.End >= oldEnd && !(oldEnd == start && Continues(note, start)))
                    scratch[count++] = Event(note, 0, false);
            }
            foreach (var note in notes) {
                if (note.Start >= start) break;
                if (note.End > start && !(oldEnd == start && prior.index != null &&
                        prior.index.TryGetValue(note.Id, out var old) && old.End >= start && Continues(old, start)))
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
                scratch[count++] = Event(edge.Note,(int)(edge.Sample-start),edge.On);
            }
            // Empty blocks still advance envelopes and release tails.
            processor.Process(start,frames,scratch.AsSpan(0,count),inputs,outputs);
            next = end;
        }
    }
}
