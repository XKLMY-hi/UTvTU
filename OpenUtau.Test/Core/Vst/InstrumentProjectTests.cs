using System.IO;
using System.Linq;
using NAudio.Wave;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

[Collection("UtvDesktop")]
public class InstrumentProjectTests {
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InitialTrackReplacementIsExplicitAndUndoableAcrossReopen(bool initial) {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var manager = DocManager.Inst;
        var previous = manager.Project;
        bool recovered = manager.Recovered;
        var folder = Directory.CreateTempSubdirectory("utv-first-instrument-");
        try {
            var project = OpenUtau.Core.Format.Ustx.Create();
            manager.ExecuteCmd(new LoadProjectNotification(project));
            manager.Recovered = false;
            string file = Path.Combine(folder.FullName, "source.wav");
            using (var writer = new WaveFileWriter(file, new WaveFormat(44100, 16, 1)))
                writer.Write(Enumerable.Repeat((byte)1, 88200).ToArray(), 0, 88200);
            var clip = new UInstrumentClip {
                PluginUid = "missing", PluginName = "Poly", StateBase64 = "AQID",
                Notes = { new UInstrumentNote(), new UInstrumentNote { Key = 68, Channel = 5 } },
            };
            var original = Assert.Single(project.tracks);
            Assert.Same(original, InstrumentDialog.InitialTrack(project));
            InstrumentDialog.Publish(project, null, clip, file, 1920, initial ? original : null);
            void Check() {
                Assert.Equal(initial ? 1 : 2, manager.Project.tracks.Count);
                Assert.Equal(clip.PluginName, manager.Project.tracks[^1].TrackName);
                var wave = Assert.IsType<UWavePart>(Assert.Single(manager.Project.parts));
                wave.Peaks?.GetAwaiter().GetResult();
                Assert.Equal(1920, wave.position);
                Assert.Equal(initial ? 0 : 1, wave.trackNo);
                Assert.Equal(clip.InstanceId, wave.instrument.InstanceId);
            }
            Check();
            Assert.Equal((1, 0, 0), manager.GetUtvCopyCounts());
            manager.Undo();
            Assert.Same(original, Assert.Single(project.tracks));
            Assert.Null(InstrumentDialog.InitialTrack(project)); // An existing redo branch is not blank.
            manager.Redo();
            Check();
            var path = UtvProject.CreateCopy(Path.Combine(folder.FullName, "copy"), project);
            Formats.LoadProject(new[] { path });
            Check();
            manager.Undo();
            Assert.Equal("Track1", Assert.Single(manager.Project.tracks).TrackName);
            Assert.Empty(manager.Project.parts);
            Assert.Null(InstrumentDialog.InitialTrack(manager.Project));
            manager.Redo();
            Check();
        } finally {
            manager.ExecuteCmd(new LoadProjectNotification(previous));
            manager.Recovered = recovered;
            folder.Delete(true);
        }
    }

    [Fact]
    public void ExistingOrModifiedEmptyProjectsAreNeverReused() {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var manager = DocManager.Inst;
        var previous = manager.Project;
        try {
            var project = OpenUtau.Core.Format.Ustx.Create();
            manager.ExecuteCmd(new LoadProjectNotification(project));
            project.FilePath = "saved.utv";
            Assert.Null(InstrumentDialog.InitialTrack(project));
            project.FilePath = "";
            project.tracks[0].Pan = 0.5;
            Assert.Null(InstrumentDialog.InitialTrack(project));
            project.tracks[0].Pan = 0;
            project.tracks[0].TrackName = "Used";
            Assert.Null(InstrumentDialog.InitialTrack(project));
            project.tracks[0].TrackName = "Track1";
            project.parts.Add(new UVoicePart());
            Assert.Null(InstrumentDialog.InitialTrack(project));
        } finally { manager.ExecuteCmd(new LoadProjectNotification(previous)); }
    }
}
