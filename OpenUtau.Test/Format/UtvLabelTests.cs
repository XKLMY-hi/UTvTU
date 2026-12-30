using System.IO;
using System.Linq;
using NAudio.Wave;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Format;

[Collection("UtvDesktop")]
public class UtvLabelTests {
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(4)]
    public void LabelsFollowDormantTracksAndDuplicateNamesInBothDirections(int cursor) {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var before = (doc.Project, doc.Recovered, doc.EnableUtvRecovery, doc.playPosTick);
        var folder = Directory.CreateTempSubdirectory("utv-label-");
        void Apply(params UCommand[] edits) {
            doc.StartUndoGroup();
            foreach (var edit in edits) {
                Assert.False(edit.AffectsSynthesis && edit is not RemoveTrackCommand);
                doc.ExecuteCmd(edit);
            }
            doc.EndUndoGroup();
        }
        try {
            doc.EnableUtvRecovery = false;
            var project = OpenUtau.Core.Format.Ustx.Create();
            project.tracks[0].TrackName = "A";
            project.tracks.Add(new UTrack { TrackNo = 1, TrackName = "A" });
            var audio = Path.Combine(folder.FullName, "take.wav");
            using (var writer = new WaveFileWriter(audio, new WaveFormat(44100, 16, 1)))
                writer.Write(new byte[8820], 0, 8820);
            project.parts.Add(new UWavePart { FilePath = audio, position = 2400, trackNo = 0, name = "New Part" });
            project.parts.Add(new UVoicePart { name = "New Part", Duration = 1920, trackNo = 0 });
            doc.ExecuteCmd(new LoadProjectNotification(project));
            string path = UtvProject.CreateCopy(Path.Combine(folder.FullName, "labels"), project);
            Formats.LoadProject([path]);
            var p = doc.Project;
            var t = p.tracks[0];
            var oldColor = t.TrackColor;
            UVoicePart Voice() => doc.Project.parts.OfType<UVoicePart>().Single();
            UWavePart Wave() {
                var wave = doc.Project.parts.OfType<UWavePart>().Single();
                // Each reopen starts a new decoder. It must release its media file
                // before the test replaces the project and deletes its directory.
                Assert.Null(wave.WaitForSamples(default));
                return wave;
            }
            Apply(new RenameTrackCommand(p, t, "主唱"), new RenamePartCommand(p, Voice(), "导唱"));
            Apply(new ChangeTrackColorCommand(p, t, "Red"), new RenamePartCommand(p, Wave(), "录音"));
            Apply(new RenameTrackCommand(p, t, "A"), new RenamePartCommand(p, Voice(), "B"));
            Apply(new RemoveTrackCommand(p, t));
            for (int i = cursor; i < 4; ++i) doc.Undo();
            UtvProject.SaveExisting(path, p);
            Formats.LoadProject([path]);
            Assert.Equal((cursor, 4 - cursor, 0), doc.GetUtvCopyCounts());
            for (int i = cursor; i < 4; ++i) doc.Redo();
            Assert.Single(doc.Project.tracks);
            doc.Undo();
            var restored = doc.Project.tracks[0];
            Assert.Equal(("A", "Red", "B", "录音"), (restored.TrackName, restored.TrackColor, Voice().name, Wave().name));
            doc.Undo();
            Assert.Equal(("主唱", "导唱"), (restored.TrackName, Voice().name));
            doc.Undo();
            Assert.Equal(oldColor, restored.TrackColor);
            Assert.Equal("New Part", Wave().name);
            doc.Undo();
            Assert.Equal(("A", "New Part"), (restored.TrackName, Voice().name));
            doc.Redo();
            Assert.Equal("主唱", restored.TrackName);
            Assert.Equal("A", doc.Project.tracks[1].TrackName);
            UtvProject.SaveExisting(path, doc.Project);
            Formats.LoadProject([path]);
            Assert.Equal((1, 3, 0), doc.GetUtvCopyCounts());
            Assert.Equal("New Part", Wave().name);
        } finally {
            doc.ExecuteCmd(new LoadProjectNotification(before.Project));
            doc.ExecuteCmd(new SetPlayPosTickNotification(before.playPosTick));
            doc.EnableUtvRecovery = before.EnableUtvRecovery;
            doc.Recovered = before.Recovered;
            folder.Delete(true);
        }
    }
}
