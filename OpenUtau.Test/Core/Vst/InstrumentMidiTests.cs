using System.IO;
using System.Linq;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using MidiWriter = OpenUtau.Core.Format.MidiWriter;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Vst;

public sealed class InstrumentMidiTests {
    [Fact]
    public void WholeSongUsesTheCurrentSoundPreservesPerformanceAndKeepsDormantLyricsPrivate() {
        string path = Path.GetTempFileName();
        try {
            var project = Format.Ustx.Create();
            var track = project.tracks[0];
            track.Sound = UTrackSound.Instrument(BuiltinInstruments.Piano, "Keys");
            var score = InstrumentScore.CreatePart(project, 0, 173, "Shared", [
                new UInstrumentNote { Key = 60, Tick = 19, Length = 240, Channel = 2, Velocity = 87 },
                new UInstrumentNote { Key = 67, Tick = 19, Length = 600, Channel = 16, Velocity = 119 }
            ]);
            var note = score.notes.First();
            note.lyric = "remember";
            project.parts.Add(score);
            MidiWriter.Save(path, project);
            var events = MidiFile.Read(path);
            Assert.DoesNotContain(events.GetTimedEvents(), t => t.Event is LyricEvent);
            var notes = events.GetNotes().OrderBy(n => n.NoteNumber).ToArray();
            Assert.Equal(new[] { (60, 192L, 240L, 2, 87), (67, 192L, 600L, 16, 119) },
                notes.Select(n => ((int)n.NoteNumber, n.Time, n.Length, (int)n.Channel + 1, (int)n.Velocity)));
            var imported = Assert.Single(MidiWriter.Load(path, project));
            Assert.Equal(new[] { (60, 2, 87), (67, 16, 119) },
                imported.notes.OrderBy(n => n.tone).Select(n => (n.tone, n.Playing.Channel, n.Playing.Velocity)));
            track.Sound = UTrackSound.Sample;
            MidiWriter.Save(path, project);
            Assert.Empty(MidiFile.Read(path).GetNotes());
            track.Sound = UTrackSound.Singer;
            MidiWriter.Save(path, project);
            events = MidiFile.Read(path);
            Assert.Contains(events.GetTimedEvents(), t => t.Event is LyricEvent { Text: "remember" });
            var sung = events.GetNotes().Single(n => n.NoteNumber == 60);
            Assert.Equal((2, 87), ((int)sung.Channel + 1, (int)sung.Velocity));
            Assert.Equal("remember", note.lyric);
        } finally { File.Delete(path); }
    }

    [Fact]
    public void ProjectExportKeepsVoiceAndInstrumentTracksIncludingMovedAndLeftTrimmedClips() {
        string path = Path.GetTempFileName();
        try {
            var project = new UProject();
            project.tracks.Add(new UTrack(project) { TrackNo = 1, TrackName = "Poly" });
            var vocal = new UVoicePart { trackNo = 0, position = 40 };
            vocal.notes.Add(new UNote { tone = 75, duration = 200, position = 100, lyric = "a" });
            project.parts.Add(vocal);
            project.parts.Add(new UWavePart {
                trackNo = 1, position = 120, skip = 60,
                instrument = new UInstrumentClip { Notes = {
                    new UInstrumentNote { Key = 60, Tick = 0, Length = 240, Velocity = 78, Channel = 2 },
                    new UInstrumentNote { Key = 67, Tick = 120, Length = 120, Velocity = 95, Channel = 3 },
                    new UInstrumentNote { Key = 42, Tick = 0, Length = 40 },
                } },
            });
            project.parts.Add(new UWavePart {
                trackNo = 1, position = 960,
                instrument = new UInstrumentClip { Notes = {
                    new UInstrumentNote { Key = 48, Tick = 240, Length = 300, Velocity = 127, Channel = 16 },
                } },
            });
            MidiWriter.Save(path, project);
            var chunks = MidiFile.Read(path).GetTrackChunks().ToArray();
            Assert.Equal(3, chunks.Length);
            var lyric = Assert.Single(chunks[1].GetNotes());
            Assert.Equal((75, 140L, 200L), ((int)lyric.NoteNumber, lyric.Time, lyric.Length));
            var notes = chunks[2].GetNotes().OrderBy(n => n.Time).Select(n =>
                ((int)n.NoteNumber, n.Time, n.Length, (int)n.Velocity, (int)n.Channel + 1));
            Assert.Equal(new[] { (60, 120L, 180L, 78, 2), (67, 180L, 120L, 95, 3), (48, 1200L, 300L, 127, 16) }, notes);
        } finally { File.Delete(path); }
    }

    [Fact]
    public void ClipMidiRoundTripIsIndependentOfSourceAndPreservesTempoChanges() {
        string path = Path.GetTempFileName();
        try {
            var project = new UProject();
            project.tempos.Add(new UTempo(720, 90));
            project.timeAxis.BuildSegments(project);
            var clip = new UInstrumentClip {
                PluginName = "Keys", Notes = {
                    new UInstrumentNote { Key = 64, Tick = 0, Length = 480, Velocity = 105, Channel = 16 },
                    new UInstrumentNote { Key = 67, Tick = 60, Length = 360, Velocity = 68, Channel = 1 },
                    new UInstrumentNote { Key = 64, Tick = 480, Length = 480, Velocity = 100, Channel = 16 },
                },
            };
            clip.ExportMidi(path, project, 480);
            var notes = UInstrumentClip.ImportMidi(path, project.resolution);
            Assert.Equal(clip.Notes.Select(n => (n.Key, n.Tick, n.Length, n.Velocity, n.Channel)),
                notes.Select(n => (n.Key, n.Tick, n.Length, n.Velocity, n.Channel)));
            var tempo = MidiFile.Read(path).GetTimedEvents().Last(e => e.Event is SetTempoEvent);
            Assert.Equal(240, tempo.Time);
            Assert.InRange(((SetTempoEvent)tempo.Event).MicrosecondsPerQuarterNote, 666666, 666667);
        } finally { File.Delete(path); }
    }
}
