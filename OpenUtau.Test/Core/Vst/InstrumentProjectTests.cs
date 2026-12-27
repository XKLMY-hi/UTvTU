using System.IO;
using System.Linq;
using NAudio.Wave;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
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
    public void BulkToneChangeIsOnePersistentUndoStepAndLeavesOtherTimbresIntact() {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var manager = DocManager.Inst;
        var previous = manager.Project;
        bool recovered = manager.Recovered;
        var folder = Directory.CreateTempSubdirectory("utv-instrument-track-");
        try {
            var project = OpenUtau.Core.Format.Ustx.Create();
            manager.ExecuteCmd(new LoadProjectNotification(project));
            manager.Recovered = false;
            var track = Assert.Single(project.tracks);
            string Wave(int seed) {
                string file = Path.Combine(folder.FullName, seed + ".wav");
                using var writer = new WaveFileWriter(file, new WaveFormat(44100, 16, 1));
                writer.Write(Enumerable.Repeat((byte)seed, 88200).ToArray(), 0, 88200);
                return file;
            }
            var clips = Enumerable.Range(0, 4).Select(index => new UInstrumentClip {
                PluginUid = index == 3 ? "Other" : "Poly", PluginName = index == 3 ? "Other" : "Poly",
                StateBase64 = index == 2 ? "Ag==" : "AQ==",
                Notes = { new UInstrumentNote { Key = 55 + index, Tick = 10 * index, Channel = 1 + index } },
            }).ToArray();
            for (int i = 0; i < clips.Length; i++)
                InstrumentDialog.Publish(project, null, clips[i], Wave(i + 1), i * 1440, destinationTrack: track);
            var parts = InstrumentTrack.Clips(project, track);
            foreach (var part in parts) part.Peaks?.GetAwaiter().GetResult();
            Assert.Equal(4, parts.Count);
            var linked = InstrumentTrack.Related(project, track, parts[0], clips[0], "Poly", InstrumentScope.MatchingSound);
            Assert.Same(parts[1], Assert.Single(linked));
            var main = clips[0].Copy(false);
            main.StateBase64 = "BA==";
            main.Notes[0].Key = 78;
            var other = clips[1].Copy(false);
            other.StateBase64 = main.StateBase64;
            InstrumentDialog.Publish(project, parts[0], main, Wave(5), destinationTrack: track,
                linked: new[] { new InstrumentBatch.Item(parts[1], other, Wave(6)) });
            void Check(bool changed) {
                var current = manager.Project;
                var waves = InstrumentTrack.Clips(current, Assert.Single(current.tracks));
                Assert.Equal(4, waves.Count);
                for (int i = 0; i < 4; i++) {
                    var wave = waves[i];
                    wave.Peaks?.GetAwaiter().GetResult();
                    var note = Assert.Single(wave.instrument.Notes);
                    Assert.Equal(clips[i].InstanceId, wave.instrument.InstanceId);
                    Assert.Equal(clips[i].PluginUid, wave.instrument.PluginUid);
                    Assert.Equal(changed && i < 2 ? "BA==" : clips[i].StateBase64, wave.instrument.StateBase64);
                    Assert.Equal(changed && i == 0 ? 78 : 55 + i, note.Key);
                    Assert.Equal(1 + i, note.Channel);
                    Assert.Equal(i * 10, note.Tick);
                    Assert.Equal(i * 1440, wave.position);
                    using var reader = new WaveFileReader(wave.FilePath);
                    var sample = new byte[reader.WaveFormat.BlockAlign];
                    reader.ReadExactly(sample);
                    Assert.Equal(changed && i < 2 ? i + 5 : i + 1, sample[0]);
                }
            }
            Check(true);
            Assert.Equal((5, 0, 0), manager.GetUtvCopyCounts());
            manager.Undo();
            Check(false);
            manager.Redo();
            Check(true);
            string copy = UtvProject.CreateCopy(Path.Combine(folder.FullName, "copy"), project);
            Formats.LoadProject(new[] { copy });
            Check(true);
            manager.Undo();
            Check(false);
            manager.Redo();
            Check(true);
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
