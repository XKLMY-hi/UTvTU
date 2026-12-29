using System;
using System.IO;
using System.Linq;
using NAudio.Wave;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Format;

[Collection("UtvDesktop")]
public class SectionTransferTests {
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VoicesLiveMidiAndAudioRemainAlignedThroughUndoSaveReopenAndRedo(bool move) {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var before = (doc.Project, doc.Recovered, doc.EnableUtvRecovery, doc.playPosTick);
        var folder = Directory.CreateTempSubdirectory("utv-transfer-");
        try {
            doc.EnableUtvRecovery = false;
            var project = OpenUtau.Core.Format.Ustx.Create();
            project.tracks.Add(new UTrack("Drums") { TrackNo = 1 });
            project.tracks.Add(new UTrack("Audio") { TrackNo = 2 });
            var voice = new UVoicePart { name = "Lead", duration = 1920 };
            voice.notes.Add(project.CreateNote(60, 0, 1680));
            voice.curves.Add(new UCurve(project.expressions["dyn"]) { xs = [0, 1920], ys = [0, 80] });
            voice.maskedCurves.Add(new UMaskedCurve("test") { runs = [
                new UMaskedRun { x = 475, ys = [11, 22, 33] },
                new UMaskedRun { x = 1200, ys = [8, 9] },
            ] });
            project.parts.Add(voice);
            var instrument = new UWavePart {
                name = "Kit", trackNo = 1,
                instrument = new UInstrumentClip {
                    Live = true, PluginUid = BuiltinInstruments.Drums, PluginName = "Kit",
                    Notes = [new UInstrumentNote { Key = 38, Channel = 10, Tick = 240, Length = 1680 }],
                },
            };
            instrument.Load(project);
            project.parts.Add(instrument);
            var file = Path.Combine(folder.FullName, "take.wav");
            using (var writer = new WaveFileWriter(file, new WaveFormat(44100, 16, 1)))
                writer.WriteSamples(new float[88200], 0, 88200);
            var audio = new UWavePart { FilePath = file, name = "Audio", trackNo = 2 };
            audio.Load(project);
            Assert.Null(audio.WaitForSamples(default));
            project.parts.Add(audio);
            var range = USection.Create("Verse", 480, 1440);
            project.sections = [range];
            doc.ExecuteCmd(new LoadProjectNotification(project));
            var transfer = SectionTransfer.Plan(project, range, 7680, move);
            Assert.Equal(3, project.parts.Count);
            Assert.Equal(3, transfer.Copies.Count);
            var copy = Assert.IsType<UVoicePart>(transfer.Copies[0]);
            var note = Assert.Single(copy.notes);
            Assert.Equal((0, 960), (note.position, note.duration));
            Assert.Equal(new[] { 20, 60 }, copy.curves[0].ys);
            Assert.Equal(new[] { 22f, 33f }, copy.maskedCurves[0].runs[0].ys);
            Assert.Equal(720, copy.maskedCurves[0].runs[1].x);
            Assert.Equal(1680, voice.notes.First().duration);
            var kit = Assert.IsType<UWavePart>(transfer.Copies[1]);
            Assert.NotEqual(instrument.instrument.InstanceId, kit.instrument.InstanceId);
            Assert.Equal(480, kit.skip);
            var recorded = Assert.IsType<UWavePart>(transfer.Copies[2]);
            Assert.Same(audio.Samples, recorded.Samples);
            Assert.Equal(480, recorded.skip);
            doc.StartUndoGroup("section.undo");
            foreach (var command in transfer.Commands) doc.ExecuteCmd(command);
            doc.EndUndoGroup();
            void WaitForAudio() {
                foreach (var wave in doc.Project.parts.OfType<UWavePart>().Where(w => !w.IsLiveInstrument))
                    Assert.Null(wave.WaitForSamples(default));
            }
            void Check() {
                WaitForAudio();
                var p = doc.Project;
                Assert.Equal(move ? 9 : 6, p.parts.Count);
                Assert.Equal(move ? 1 : 2, p.sections.Length);
                var copied = p.parts.Where(part => part.position == 7680).ToArray();
                Assert.Equal(3, copied.Length);
                Assert.All(copied, part => Assert.Equal(8640, part.End));
                Assert.Equal(move ? range.Id : transfer.Result.Id, p.sections[^1].Id);
            }
            Check();
            Assert.Equal((1, 0, 0), doc.GetUtvCopyCounts());
            string path = UtvProject.CreateCopy(Path.Combine(folder.FullName, "arrange"), project);
            Formats.LoadProject([path]);
            Check();
            doc.Undo();
            WaitForAudio();
            Assert.Equal(3, doc.Project.parts.Count);
            Assert.Equal(range, Assert.Single(doc.Project.sections));
            UtvProject.SaveExisting(path, doc.Project);
            Formats.LoadProject([path]);
            WaitForAudio();
            doc.Redo();
            Check();
        } finally {
            doc.ExecuteCmd(new LoadProjectNotification(before.Project));
            doc.ExecuteCmd(new SetPlayPosTickNotification(before.playPosTick));
            doc.EnableUtvRecovery = before.EnableUtvRecovery;
            doc.Recovered = before.Recovered;
            folder.Delete(true);
        }
    }

    [Fact]
    public void ADeliberateCutKeepsItsEndWhenSavedAsUstxpWithoutSections() {
        var folder = Directory.CreateTempSubdirectory("studio-cut-");
        try {
            var project = OpenUtau.Core.Format.Ustx.Create();
            var original = new UVoicePart { duration = 1920 };
            original.notes.Add(project.CreateNote(60, 0, 1440));
            project.parts.Add(PartRegion.Copy(project, original, 0, 960, 480));
            project.ustxpVersion = Ustxp.kUstxpVersion;
            var path = Path.Combine(folder.FullName, "cut.ustxp");
            project.BeforeSave();
            try { File.WriteAllText(path, Ustxp.SerializeForSave(project)); }
            finally { project.AfterSave(); }
            var cut = Assert.IsType<UVoicePart>(Assert.Single(Ustxp.Load(path).parts));
            Assert.Equal(960, cut.Duration);
            Assert.Equal(960, Assert.Single(cut.notes).End);
        } finally {
            folder.Delete(true);
        }
    }

    [Fact]
    public void TargetConflictsAndTooShortRemaindersNeverChangeTheSource() {
        var project = OpenUtau.Core.Format.Ustx.Create();
        var original = new UVoicePart { duration = 1920 };
        original.notes.Add(project.CreateNote(60, 0, 960));
        project.parts.Add(original);
        var section = USection.Create("A", 120, 480);
        project.sections = [section];
        Assert.Throws<InvalidOperationException>(() => SectionTransfer.Plan(project, section, 0, true));
        Assert.Throws<InvalidOperationException>(() => SectionTransfer.Plan(project, section, 600, false));
        project.sections = [section = section with { Start = 5 }];
        Assert.Throws<InvalidOperationException>(() => SectionTransfer.Plan(project, section, 1920, true));
        Assert.Same(original, Assert.Single(project.parts));
        Assert.Equal(960, Assert.Single(original.notes).duration);
        Assert.Equal(1920, SectionTransfer.AppendPosition(project, section));
    }
}
