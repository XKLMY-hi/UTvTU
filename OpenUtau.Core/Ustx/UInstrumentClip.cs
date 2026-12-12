using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;

namespace OpenUtau.Core.Ustx {
    public sealed class UInstrumentNote {
        public int Tick { get; set; }
        public int Length { get; set; } = 480;
        public int Key { get; set; } = 60;
        public int Velocity { get; set; } = 100;
        public int Channel { get; set; } = 1;
        public UInstrumentNote Copy() => (UInstrumentNote)MemberwiseClone();
    }

    // The containing wave is the playable freeze. No executable path comes from the project.
    public sealed class UInstrumentClip {
        public Guid InstanceId { get; set; } = Guid.NewGuid();
        public string PluginUid { get; set; } = "";
        public string PluginName { get; set; } = "";
        public string? StateBase64 { get; set; }
        public List<UInstrumentNote> Notes { get; set; } = new();

        public UInstrumentClip Copy(bool duplicate) => new() {
            InstanceId = duplicate ? Guid.NewGuid() : InstanceId,
            PluginUid = PluginUid, PluginName = PluginName, StateBase64 = StateBase64,
            Notes = Notes.Select(n => n.Copy()).ToList()
        };

        public static List<UInstrumentNote> ImportMidi(string file,int resolution) {
            var midi = MidiFile.Read(file,Format.MidiWriter.BaseReadingSettings());
            if (midi.TimeDivision is not TicksPerQuarterNoteTimeDivision division)
                throw new NotSupportedException("SMPTE MIDI");
            int Tick(long tick) => checked((int)Math.Round(tick * (double)resolution / division.TicksPerQuarterNote));
            return midi.GetTrackChunks().SelectMany(t => t.GetNotes()).OrderBy(n => n.Time)
                .Select(n => new UInstrumentNote {
                    Tick = Tick(n.Time), Length = Math.Max(1,Tick(n.EndTime)-Tick(n.Time)),
                    Key = (byte)n.NoteNumber, Velocity = (byte)n.Velocity, Channel = (byte)n.Channel+1
                }).ToList();
        }

        internal Vst.InstrumentNote[] Schedule(TimeAxis axis,int origin,int rate) {
            if (Notes.Count == 0) throw new InvalidDataException("Empty instrument clip.");
            double start = axis.TickPosToMsPos(origin);
            long Sample(int tick) => checked((long)Math.Round((axis.TickPosToMsPos(checked(origin+tick))-start)*rate/1000));
            return Notes.Select((n,id) => {
                if (n.Tick < 0 || n.Length <= 0 || n.Key is < 0 or > 127 ||
                    n.Velocity is < 1 or > 127 || n.Channel is < 1 or > 16)
                    throw new InvalidDataException($"Invalid MIDI note {id+1}.");
                long first = Sample(n.Tick);
                return new Vst.InstrumentNote(id,first,Math.Max(first+1,Sample(checked(n.Tick+n.Length))),
                    n.Key,n.Velocity/127f,n.Channel-1);
            }).ToArray();
        }
    }
}
