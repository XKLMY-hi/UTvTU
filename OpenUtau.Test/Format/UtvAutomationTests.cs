using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using OpenUtau.Core;
using OpenUtau.Core.Export;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Format;

[Collection("UtvDesktop")]
public class UtvAutomationTests {
    static readonly UTrackAutomation Both = new([new(120, -12), new(960, 6)], [new(0, 40), new(480, -100)]);
    static JsonObject Body(string path) {
        using var db = new UtvProject.Database(path, 1);
        return JsonNode.Parse(db.Read("SELECT body FROM revision"))!.AsObject();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ChannelAutomationSurvivesSaveCursorsMoveDeletionAndBranch(int cursor) {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var before = (doc.Project, doc.Recovered, doc.EnableUtvRecovery, doc.playPosTick);
        var directory = Directory.CreateTempSubdirectory("utv-automation-");
        void Apply(UCommand command) {
            doc.StartUndoGroup("automation.undo");
            doc.ExecuteCmd(command);
            doc.EndUndoGroup();
        }
        try {
            doc.EnableUtvRecovery = false;
            var project = OpenUtau.Core.Format.Ustx.Create();
            project.tracks.Add(new UTrack { TrackNo = 1, TrackName = "Second" });
            doc.ExecuteCmd(new LoadProjectNotification(project));
            var path = UtvProject.CreateCopy(Path.Combine(directory.FullName, "automation"), project);
            Formats.LoadProject([path]);
            UTrack Target() => doc.Project.tracks.Single(t => t.TrackName != "Second");
            var volume = Both.With(AutomationParameter.Pan, []);
            Apply(new SetTrackAutomationCommand(Target(), volume));
            Apply(new SetTrackAutomationCommand(Target(), Both));
            Assert.DoesNotContain("automation:", UstxCompatibility.SerializeForSave(doc.Project));
            for (int i = cursor; i < 2; i++) doc.Undo();
            UtvProject.SaveExisting(path, doc.Project);
            var body = Body(path);
            Assert.Equal(18, (int)body["utvtu_desktop_v2"]!["history"]!["Version"]!);
            Assert.Equal(cursor, body["automation"]!.AsObject().Count);
            Formats.LoadProject([path]);
            Assert.Equal((cursor, 2 - cursor, 0), doc.GetUtvCopyCounts());
            Assert.True(Target().Automation.Same(cursor == 0 ? UTrackAutomation.Empty : cursor == 1 ? volume : Both));
            for (int i = cursor; i < 2; i++) doc.Redo();
            Assert.True(Target().Automation.Same(Both));
            UtvProject.SaveExisting(path, doc.Project);
            var table = Body(path)["automation"]!.AsObject();
            var ids = table.Select(r => r.Key).Order().ToArray();
            Apply(new MoveTrackCommand(doc.Project, Target(), false));
            UtvProject.SaveExisting(path, doc.Project);
            var moved = Body(path);
            var channel = (string)moved["tracks"]![(string)moved["order"]![1]!]!["channel"]!;
            Assert.Equal(ids, moved["automation"]!.AsObject().Select(r => r.Key).Order());
            Assert.All(table, r => Assert.Equal(channel, (string)r.Value!["target"]!));
            Formats.LoadProject([path]);
            Assert.True(doc.Project.tracks[1].Automation.Same(Both));
            Apply(new RemoveTrackCommand(doc.Project, Target()));
            UtvProject.SaveExisting(path, doc.Project);
            Assert.Empty(Body(path)["automation"]!.AsObject());
            Formats.LoadProject([path]);
            Assert.True(Assert.Single(doc.Project.tracks).Automation.IsEmpty);
            doc.Undo();
            Assert.True(doc.Project.tracks[1].Automation.Same(Both));
            doc.Undo();
            doc.Undo();
            Assert.True(Target().Automation.Same(volume));
            Apply(new SetTrackAutomationCommand(Target(), UTrackAutomation.Empty));
            Assert.False(doc.GetRedoState(out _));
            UtvProject.SaveExisting(path, doc.Project);
            Formats.LoadProject([path]);
            Assert.True(Target().Automation.IsEmpty);
            doc.Undo();
            Assert.True(Target().Automation.Same(volume));
            doc.Undo();
            Assert.True(Target().Automation.IsEmpty);
        } finally {
            doc.ExecuteCmd(new LoadProjectNotification(before.Project));
            doc.ExecuteCmd(new SetPlayPosTickNotification(before.playPosTick));
            doc.EnableUtvRecovery = before.EnableUtvRecovery;
            doc.Recovered = before.Recovered;
            directory.Delete(true);
        }
    }

    [Fact]
    public void RejectsInvalidAutomationAndFreezesTheExportSnapshot() {
        Assert.Throws<InvalidDataException>(() => new UTrackAutomation([new(-1, 2)], []));
        Assert.Throws<InvalidDataException>(() => new UTrackAutomation([new(10, -12), new(10, 0)], []));
        Assert.Throws<InvalidDataException>(() => new UTrackAutomation([new(1, 13)], []));
        Assert.Throws<InvalidDataException>(() => new UTrackAutomation([], [new(0, -101)]));
        Assert.Throws<InvalidDataException>(() => new UTrackAutomation([], [new(0, double.NaN)]));
        var points = Both.Volume.ToArray();
        var automation = new UTrackAutomation(points, Both.Pan);
        points[0] = new(120, 0);
        Assert.True(Both.Same(automation));
        var project = OpenUtau.Core.Format.Ustx.Create();
        var track = project.tracks[0];
        project.parts.Add(new UVoicePart { Duration = 1920 });
        var edit = new SetTrackAutomationCommand(track, automation);
        edit.Execute();
        var plan = new ExportDeliveryPlan(project, "mix.wav", false, new ExportAudioOptions(), [track]);
        edit.Unexecute();
        Assert.True(track.Automation.IsEmpty);
        Assert.Same(automation, plan.Audio.TrackParameters![0].Automation);
    }
}
