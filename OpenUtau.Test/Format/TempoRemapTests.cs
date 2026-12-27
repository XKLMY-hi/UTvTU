using System;
using System.IO;
using System.Linq;
using NAudio.Wave;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Format;

[Collection("UtvDesktop")]
public class TempoRemapTests {
    [Fact]
    public void InvalidOrStaleRequestDoesNotStartAHistoryGroup() {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var previous = doc.Project;
        bool recovered = doc.Recovered;
        try {
            var project = OpenUtau.Core.Format.Ustx.Create();
            doc.ExecuteCmd(new LoadProjectNotification(project));
            Assert.False(TempoRemap.Apply(doc, previous, 100));
            foreach (var value in new[] { 120, 0, -1, 1001, double.NaN, double.PositiveInfinity })
                Assert.False(TempoRemap.Apply(doc, project, value));
            Assert.Throws<ArgumentOutOfRangeException>(() => new AddTempoChangeCommand(project, 0, 100));
            Assert.Throws<ArgumentOutOfRangeException>(() => new BpmCommand(project, double.NaN));
            Assert.Throws<ArgumentOutOfRangeException>(() => new DelTempoChangeCommand(project, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new DelTimeSigCommand(project, 0));
            var shortPart = new UVoicePart { Duration = 1920 };
            shortPart.notes.Add(project.CreateNote(60, 0, 10));
            project.parts.Add(shortPart);
            Assert.Throws<InvalidDataException>(() => TempoRemap.Apply(doc, project, 10));
            Assert.Equal(10, Assert.Single(shortPart.notes).duration);
            Assert.False(doc.HasOpenUndoGroup);
            Assert.Equal((0, 0, 0), doc.GetUtvCopyCounts());
            Assert.Equal(120, Assert.Single(project.tempos).bpm);
        } finally {
            doc.ExecuteCmd(new LoadProjectNotification(previous));
            doc.Recovered = recovered;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OneGestureRetimesNotesCurvesAndTheInstrumentWithoutChangingItsAudio(bool undoFirst) {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var previous = doc.Project;
        bool recovered = doc.Recovered;
        var folder = Directory.CreateTempSubdirectory("utv-remap-");
        try {
            var p = OpenUtau.Core.Format.Ustx.Create();
            p.tempos.Add(new UTempo(960, 60));
            p.tempos.Add(new UTempo(1920, 180));
            var voice = new UVoicePart { position = 480, Duration = 3360 };
            voice.notes.Add(p.CreateNote(64, 240, 720));
            voice.notes.Add(p.CreateNote(67, 1200, 960));
            voice.curves.Add(new UCurve(p.expressions["pitd"]) { xs = [0, 960], ys = [0, 100] });
            var masked = new UMaskedCurve("pitd");
            masked.Set(480, 0, 960, 1);
            voice.maskedCurves.Add(masked);
            p.parts.Add(voice);
            var file = Path.Combine(folder.FullName, "dry.wav");
            using (var writer = new WaveFileWriter(file, new WaveFormat(44100, 16, 1))) {
                var samples = new byte[44100 * 2 * 5];
                writer.Write(samples, 0, samples.Length);
            }
            var clip = new UInstrumentClip {
                PluginUid = "vst3:timing", PluginName = "Keys", StateBase64 = "AQID",
                Notes = [new UInstrumentNote { Tick = 240, Length = 720, Key = 64, Velocity = 80, Channel = 3 }]
            };
            var wave = new UWavePart { FilePath = file, position = 600, skip = 120, trim = 120,
                fadein = 120, fadeout = 120, instrument = clip };
            wave.Load(p);
            Assert.Null(wave.WaitForSamples(default));
            wave.Peaks.GetAwaiter().GetResult();
            p.parts.Add(wave);
            p.ValidateFull();
            clip.FrozenTiming = InstrumentTiming.Capture(p.timeAxis, p.resolution, 480, clip);
            doc.ExecuteCmd(new LoadProjectNotification(p));
            doc.Recovered = false;
            Assert.True(TempoRemap.Apply(doc, p, 90));
            Assert.Same(wave.Samples, Assert.Single(p.parts.OfType<UWavePart>()).Samples);
            Assert.Equal(720, clip.Notes[0].Length);
            Assert.Equal((1, 0, 0), doc.GetUtvCopyCounts());
            void Check(bool mapped) {
                var project = doc.Project;
                var part = Assert.Single(project.parts.OfType<UVoicePart>());
                var audio = Assert.Single(project.parts.OfType<UWavePart>());
                Assert.Null(audio.WaitForSamples(default));
                audio.Peaks.GetAwaiter().GetResult();
                Assert.Equal(mapped ? 1 : 3, project.tempos.Count);
                Assert.Equal(mapped ? 90 : 120, project.tempos[0].bpm);
                Assert.Equal(mapped ? 360 : 480, part.position);
                Assert.Equal(mapped ? 180 : 240, part.notes.First().position);
                Assert.Equal(mapped ? 900 : 720, part.notes.First().duration);
                // 960 ticks at 120 BPM and another 480 at 60 BPM.
                Assert.Equal(2000, project.timeAxis.TickPosToMsPos(part.position + part.notes.First().End), 3);
                Assert.Equal(2500, project.timeAxis.TickPosToMsPos(part.position + part.notes.Last().position), 3);
                Assert.Equal(3500, project.timeAxis.TickPosToMsPos(part.position + part.notes.Last().End), 3);
                Assert.Equal(mapped ? new[] { 0, 360, 1080 } : new[] { 0, 960 }, part.curves.Single().xs);
                Assert.Equal(50, part.curves.Single().Sample(mapped ? 360 : 480));
                Assert.True(part.maskedCurves.Single().TrySample(720, out var value));
                Assert.Equal(.5, value, 3);
                Assert.Equal(mapped ? 450 : 600, audio.position);
                Assert.Equal(mapped ? 90 : 120, audio.skip);
                Assert.Equal(audio.skip, audio.fadein);
                Assert.Equal(mapped ? 60 : 120, audio.fadeout);
                Assert.Equal(audio.trim, audio.fadeout);
                Assert.Equal(clip.InstanceId, audio.instrument.InstanceId);
                Assert.Equal(clip.StateBase64, audio.instrument.StateBase64);
                var midi = Assert.Single(audio.instrument.Notes);
                Assert.Equal((64, 80, 3), (midi.Key, midi.Velocity, midi.Channel));
                Assert.Equal(part.notes.First().position, midi.Tick);
                Assert.Equal(part.notes.First().duration, midi.Length);
                Assert.Equal(mapped, InstrumentTiming.NeedsUpdate(project, audio));
            }
            Check(true);
            if (undoFirst) doc.Undo();
            string path = UtvProject.CreateCopy(Path.Combine(folder.FullName, "clock"), p);
            Formats.LoadProject([path]);
            Check(!undoFirst);
            if (!undoFirst) doc.Undo();
            Check(false);
            doc.Redo();
            Check(true);
            doc.Undo();
            Check(false);
        } finally {
            doc.ExecuteCmd(new LoadProjectNotification(previous));
            doc.Recovered = recovered;
            folder.Delete(true);
        }
    }
}
