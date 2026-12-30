using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Vst;

/// <summary>Exchange score notes between vocal and instrument tracks without a
/// MIDI file, tempo conversion or plug-in instance. Times stay relative to the visible clip.</summary>
public static class InstrumentMelody {
    public static IReadOnlyList<UInstrumentNote> FromVoice(UVoicePart part) {
        var result = new List<UInstrumentNote>();
        foreach (var note in part.notes) {
            int start = Math.Max(0, note.position);
            int end = (int)Math.Min(part.Duration, (long)note.position + note.duration);
            if (end <= start) continue;
            if (note.tone is < 0 or > 127) throw new InvalidDataException("Note is outside the MIDI pitch range.");
            // UTAU VEL controls consonant stretching. It is not MIDI note-on velocity.
            result.Add(new UInstrumentNote { Tick = start, Length = end - start, Key = note.tone,
                Velocity = note.Playing.Velocity, Channel = note.Playing.Channel });
        }
        return result;
    }

    /// <summary>Follow the highest sounding key, including the exposed tail of a held
    /// lower note. A new attack on the same key remains a new syllable. Cut notes
    /// against the visible window, leaving gaps and the original polyphony intact.</summary>
    public static IReadOnlyList<UInstrumentNote> TopLine(UWavePart part) {
        if (part.instrument == null) return [];
        var notes = part.instrument.Notes;
        return Segments(notes, part.skip, part.Duration).Select(segment => {
            var note = notes[segment.Index].Copy();
            note.Tick = segment.Tick;
            note.Length = segment.Length;
            return note;
        }).ToArray();
    }

    /// <summary>Explicit melody extraction on a shared score retains the words,
    /// pitches and performance of the audible notes. Ordinary drags keep all voices.</summary>
    public static UVoicePart TopLine(UVoicePart part) {
        var result = (UVoicePart)part.Clone();
        var source = part.notes.ToArray();
        result.notes.Clear();
        foreach (var segment in Segments(source.Select(InstrumentScore.ToMidi).ToArray(), 0, part.Duration)) {
            var note = source[segment.Index].Clone();
            note.position = segment.Tick;
            note.duration = segment.Length;
            result.notes.Add(note);
        }
        return result;
    }

    static IEnumerable<(int Index, int Tick, int Length)> Segments(IReadOnlyList<UInstrumentNote> notes, int skip, int duration) {
        var events = new List<(int Tick, int Index, bool On)>();
        for (int i = 0; i < notes.Count; i++) {
            var note = notes[i];
            if (!note.IsValid()) throw new InvalidDataException("Invalid instrument note.");
            long start = (long)note.Tick - skip;
            long end = Math.Min(duration, start + note.Length);
            start = Math.Max(0, start);
            if (end <= start) continue;
            events.Add(((int)start, i, true));
            events.Add(((int)end, i, false));
        }
        var active = new SortedSet<(int Key, int Start, int Index)>();
        int current = -1, since = 0;
        foreach (var at in events.OrderBy(e => e.Tick).GroupBy(e => e.Tick)) {
            foreach (var e in at) {
                var note = notes[e.Index];
                var item = (note.Key, note.Tick, e.Index);
                if (e.On) active.Add(item);
                else active.Remove(item);
            }
            int next = active.Count == 0 ? -1 : active.Max.Index;
            if (next == current) continue;
            // Very short transitions can occur between overlapping chord attacks.
            // Do not round them up into the next syllable (UNote.Validate enforces 10).
            if (current >= 0 && at.Key - since >= 10) {
                yield return (current, since, at.Key - since);
            }
            current = next;
            since = at.Key;
        }
    }
}
