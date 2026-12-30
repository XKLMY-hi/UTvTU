using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Vst;

/// <summary>Adapt MIDI input and export to the same editable score as a singer.
/// No secondary MIDI list or rendered audio is kept in the arrangement.</summary>
public static class InstrumentScore {
    public static UNote CreateNote(UProject project, UInstrumentNote input) {
        if (!input.IsValid()) throw new InvalidDataException("Invalid MIDI note.");
        var note = project.CreateNote(input.Key, input.Tick, input.Length);
        note.lyric = "a";
        note.Performance = new NotePerformance { Velocity = input.Velocity, Channel = input.Channel };
        return note;
    }

    public static UVoicePart CreatePart(UProject project, int track, int tick, string name,
            IEnumerable<UInstrumentNote> notes) {
        var part = new UVoicePart { trackNo = track, position = tick, name = name };
        foreach (var note in notes) part.notes.Add(CreateNote(project, note));
        part.Duration = part.GetMinDurTick(project);
        return part;
    }

    public static UInstrumentNote ToMidi(UNote note) => new() {
        Tick = note.position, Key = note.tone, Length = note.duration,
        Velocity = note.Playing.Velocity, Channel = note.Playing.Channel
    };

    // For file I/O and the plug-in setup tool only. The transport reads the
    // project directly, including tempo changes and per-note performance.
    public static UInstrumentClip ToClip(UTrack track, UVoicePart part) {
        if (track.Sound is not { Role: TrackSoundRole.Instrument } sound)
            throw new InvalidOperationException("Choose an instrument first.");
        return new UInstrumentClip {
            Live = true, PluginUid = sound.PluginUid!, PluginName = sound.Name!,
            StateBase64 = sound.StateBase64, Notes = part.notes.Select(ToMidi).ToList()
        };
    }
}
