using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Melanchall.DryWetMidi.Common;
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
        public bool IsValid() => Tick >= 0 && Length > 0 && Tick <= int.MaxValue - Length &&
            Key is >= 0 and <= 127 && Velocity is >= 1 and <= 127 && Channel is >= 1 and <= 16;
    }

    // Older clips have an audio freeze. Live clips carry their score and sound without
    // a media file. Neither representation can supply an executable path.
    public sealed class UInstrumentClip {
        public Guid InstanceId { get; set; } = Guid.NewGuid();
        [YamlDotNet.Serialization.YamlMember(DefaultValuesHandling = YamlDotNet.Serialization.DefaultValuesHandling.OmitDefaults)]
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool Live { get; set; }
        public string PluginUid { get; set; } = "";
        public string PluginName { get; set; } = "";
        public string? StateBase64 { get; set; }
        // Optional. Old projects did not record a clock and must remain playable as-is.
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? FrozenTiming { get; set; }
        public List<UInstrumentNote> Notes { get; set; } = new();

        public UInstrumentClip Copy(bool duplicate) => new() {
            InstanceId = duplicate ? Guid.NewGuid() : InstanceId,
            Live = Live, PluginUid = PluginUid, PluginName = PluginName, StateBase64 = StateBase64,
            FrozenTiming = FrozenTiming, Notes = Notes.Select(n => n.Copy()).ToList()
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

        // A single clip starts at MIDI tick zero. Preserve changes in tempo and meter relative to
        // that origin so the MIDI plays the same even in another project.
        public void ExportMidi(string file, UProject project, int origin) {
            if (Notes.Count == 0 || Notes.Any(note => !note.IsValid()))
                throw new InvalidDataException("Invalid MIDI notes.");
            var track = new TrackChunk(new SequenceTrackNameEvent(PluginName));
            var midi = new MidiFile(track) {
                TimeDivision = new TicksPerQuarterNoteTimeDivision((short)project.resolution),
            };
            int end = checked(origin + Notes.Max(note => note.Tick + note.Length));
            var axis = project.timeAxis;
            using (var map = midi.ManageTempoMap()) {
                foreach (int tick in axis.TemposBetweenTicks(origin, end).Select(t => t.position)
                        .Where(tick => tick > origin).Prepend(origin)) {
                    var sig = axis.TimeSignatureAtTick(tick);
                    map.SetTempo(tick - origin, Tempo.FromBeatsPerMinute(axis.GetBpmAtTick(tick)));
                    map.SetTimeSignature(tick - origin, new TimeSignature(sig.beatPerBar, sig.beatUnit));
                }
            }
            WriteNotes(track, 0, 0, long.MaxValue);
            midi.Write(file, true, settings: new WritingSettings { TextEncoding = System.Text.Encoding.UTF8 });
        }

        internal void WriteNotes(TrackChunk track, long origin, long left, long right) {
            var events = new List<TimedEvent>();
            foreach (var note in Notes) {
                if (!note.IsValid()) continue;
                long tick = origin + note.Tick;
                long start = Math.Max(left, tick);
                long end = Math.Min(right, tick + note.Length);
                if (end <= start) continue;
                var channel = (FourBitNumber)(note.Channel - 1);
                var key = (SevenBitNumber)note.Key;
                events.Add(new TimedEvent(new NoteOnEvent(key, (SevenBitNumber)note.Velocity) { Channel = channel }, start));
                events.Add(new TimedEvent(new NoteOffEvent(key, (SevenBitNumber)0) { Channel = channel }, end));
            }
            using var manager = new TimedObjectsManager<TimedEvent>(track.Events);
            foreach (var e in events.OrderBy(e => e.Time).ThenBy(e => e.Event is NoteOnEvent))
                manager.Objects.Add(e);
        }

        internal Vst.InstrumentNote[] Schedule(TimeAxis axis,int origin,int rate) {
            if (Notes.Count == 0) throw new InvalidDataException("Empty instrument clip.");
            double start = axis.TickPosToMsPos(origin);
            long Sample(int tick) => checked((long)Math.Round((axis.TickPosToMsPos(checked(origin+tick))-start)*rate/1000));
            return Notes.Select((n,id) => {
                if (!n.IsValid())
                    throw new InvalidDataException($"Invalid MIDI note {id+1}.");
                long first = Sample(n.Tick);
                return new Vst.InstrumentNote(id,first,Math.Max(first+1,Sample(checked(n.Tick+n.Length))),
                    n.Key,n.Velocity/127f,n.Channel-1);
            }).ToArray();
        }
    }
}
