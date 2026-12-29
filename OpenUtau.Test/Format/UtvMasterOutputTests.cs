using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Format;

[Collection("UtvDesktop")]
public class UtvMasterOutputTests {
    const string Key = "utvtu_desktop_v2";

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void MasterGainMuteAndRedoPersistAndRecoveryCoalescesDrag(int rewind) {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var before = (doc.Project, doc.Recovered, doc.EnableUtvRecovery, doc.playPosTick);
        var folder = Directory.CreateTempSubdirectory("master-output-");
        try {
            doc.EnableUtvRecovery = false;
            doc.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Format.Ustx.Create()));
            var path = UtvProject.CreateCopy(Path.Combine(folder.FullName, "Gain"), doc.Project);
            Formats.LoadProject([path]);
            var project = doc.Project;
            Assert.Equal(1, project.Master.Gain);
            Assert.True(doc.CaptureUtvHistory(project, doc.CopyHistory).Version < 29);
            var initial = project.Master;
            var level = new MasterOutput(-20, false);
            var muted = level with { Muted = true };
            doc.StartUndoGroup("master");
            for (int i = 1; i <= 100; ++i)
                doc.ExecuteCmd(new SetMasterOutputCommand(project, new MasterOutput(-i / 5.0, false)));
            doc.EndUndoGroup();
            Assert.Equal(level, project.Master);
            Assert.Equal(Math.Pow(10, -24.0 / 20), project.Master.Gain, 6);
            doc.StartUndoGroup("master");
            doc.ExecuteCmd(new SetMasterOutputCommand(project, muted));
            doc.EndUndoGroup();
            Assert.Equal(0, project.Master.Gain);
            var state = doc.CaptureUtvHistory(project, doc.CopyHistory);
            Assert.Equal(29, state.Version);
            Assert.Equal(initial, Assert.Single(state.Groups[0].Steps).Master!.Before);
            Assert.Equal(level, state.Groups[0].Steps[0].Master!.After);
            var fresh = UtvProject.OpenCopy(path);
            var log = UtvHistory.For(fresh)!;
            foreach (var g in state.Groups)
                log.Recover(fresh, JsonSerializer.Serialize(new UtvHistory.RecoveryEdit(g.Name, g.Steps)));
            Assert.Equal(muted, fresh.Master);
            log.Recover(fresh, "undo");
            Assert.Equal(level, fresh.Master);
            log.Recover(fresh, "redo");
            Assert.Equal(muted, fresh.Master);
            var template = Path.Combine(folder.FullName, "setup.utv");
            UtvProject.SaveTemplate(template, project);
            Assert.Equal(level, UtvProject.OpenTemplate(template).Master);
            for (int i = 0; i < rewind; ++i) doc.Undo();
            var snapshot = project.Master;
            UtvProject.SaveExisting(path, project);
            using (var db = new UtvProject.Database(path, 1)) {
                var body = JsonNode.Parse(db.Read("SELECT body FROM revision"))!;
                var mixer = body["mixer"]!;
                var row = mixer["channels"]![(string)mixer["master"]!]!;
                Assert.Equal(rewind == 2 ? 0 : -24, (double)row["volume_db"]!);
                Assert.Equal(rewind == 0, (bool)row["mute"]!);
                Assert.DoesNotContain("master:", (string)body[Key]!["yaml"]!);
            }
            Formats.LoadProject([path]);
            Assert.Equal((2 - rewind, rewind, 0), doc.GetUtvCopyCounts());
            Assert.Equal(snapshot, doc.Project.Master);
            for (int i = 0; i < rewind; ++i) doc.Redo();
            Assert.Equal(muted, doc.Project.Master);
            doc.Undo();
            Assert.Equal(level, doc.Project.Master);
            doc.Undo();
            Assert.Equal(initial, doc.Project.Master);
            doc.StartUndoGroup();
            doc.ExecuteCmd(new SetMasterOutputCommand(doc.Project, new MasterOutput(-24, false)));
            doc.EndUndoGroup();
            Assert.Equal((1, 0, 0), doc.GetUtvCopyCounts());
            UtvProject.SaveExisting(path, doc.Project);
            var copy = UtvProject.OpenCopy(path);
            Assert.Equal(new MasterOutput(-24, false), copy.Master);
            Assert.Equal(0, copy.Master.Gain);
            Assert.Equal(snapshot, project.Master);

            using (var db = new UtvProject.Database(path, 2)) {
                var body = JsonNode.Parse(db.Read("SELECT body FROM revision"))!;
                body[Key]!["history"]!["Groups"]![0]!["Steps"]![0]!["Master"]!["After"]!["Position"] = 11;
                db.Run("UPDATE revision SET body=?1", body.ToJsonString());
            }
            Assert.Throws<InvalidDataException>(() => UtvProject.OpenCopy(path));
        } finally {
            if (doc.HasOpenUndoGroup) doc.EndUndoGroup();
            doc.ExecuteCmd(new LoadProjectNotification(before.Project));
            doc.ExecuteCmd(new SetPlayPosTickNotification(before.playPosTick));
            doc.EnableUtvRecovery = before.EnableUtvRecovery;
            doc.Recovered = before.Recovered;
            folder.Delete(true);
        }
    }

    [Fact]
    public void PortableChannelCarriesActualGainAndDesktopRetainsPositionAndExplicitMute() {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var before = (doc.Project, doc.Recovered, doc.EnableUtvRecovery, doc.playPosTick);
        var folder = Directory.CreateTempSubdirectory("utv-channel-");
        try {
            doc.EnableUtvRecovery = false;
            var initial = OpenUtau.Core.Format.Ustx.Create();
            initial.tracks[0].Volume = -20;
            initial.tracks[0].Pan = -25;
            var path = UtvProject.CreateCopy(Path.Combine(folder.FullName, "Channel"), initial);
            void Verify(double db, bool muted) {
                using var dbFile = new UtvProject.Database(path, 1);
                var body = JsonNode.Parse(dbFile.Read("SELECT body FROM revision"))!;
                string trackId = (string)body["order"]![0]!;
                string channelId = (string)body["tracks"]![trackId]!["channel"]!;
                var channel = body["mixer"]!["channels"]![channelId]!;
                Assert.Equal(db, (double)channel["volume_db"]!);
                Assert.Equal(-25, (double)channel["pan"]!);
                Assert.Equal(muted, (bool)channel["mute"]!);
            }
            Verify(-24, false);
            Formats.LoadProject([path]);
            var track = doc.Project.tracks[0];
            Assert.Equal(-20, track.Volume);
            doc.StartUndoGroup();
            doc.ExecuteCmd(TrackMixCommands.Volume(track, -24));
            doc.EndUndoGroup();
            UtvProject.SaveExisting(path, doc.Project);
            Verify(-32, true);
            Formats.LoadProject([path]);
            track = doc.Project.tracks[0];
            Assert.Equal(-24, track.Volume);
            Assert.False(track.Mute);
            doc.Undo();
            Assert.Equal(-20, track.Volume);
            doc.StartUndoGroup();
            doc.ExecuteCmd(TrackMixCommands.MuteTracks([track], _ => true));
            doc.EndUndoGroup();
            UtvProject.SaveExisting(path, doc.Project);
            Verify(-24, true);
            Assert.True(UtvProject.OpenCopy(path).tracks[0].Mute);
        } finally {
            if (doc.HasOpenUndoGroup) doc.EndUndoGroup();
            doc.ExecuteCmd(new LoadProjectNotification(before.Project));
            doc.ExecuteCmd(new SetPlayPosTickNotification(before.playPosTick));
            doc.EnableUtvRecovery = before.EnableUtvRecovery;
            doc.Recovered = before.Recovered;
            folder.Delete(true);
        }
    }

    [Fact]
    public void SnapshotSurvivesWithoutHistoryAndRejectsInvalidLevels() {
        var project = OpenUtau.Core.Format.Ustx.Create();
        foreach (double db in new[] { -24.01, 12.01, double.NaN, double.PositiveInfinity })
            Assert.Throws<InvalidDataException>(() => new SetMasterOutputCommand(project, new MasterOutput(db, false)));
        var folder = Directory.CreateTempSubdirectory("master-snapshot-");
        try {
            new SetMasterOutputCommand(project, new MasterOutput(6, true)).Execute();
            var file = UtvProject.CreateCopy(Path.Combine(folder.FullName, "Master"), project);
            var copy = UtvProject.OpenCopy(file);
            Assert.Equal(project.Master, copy.Master);
            Assert.Empty(UtvHistory.For(copy)!.Groups);
        } finally { folder.Delete(true); }
    }
}
