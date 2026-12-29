using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Format;

[Collection("UtvDesktop")]
public class UtvMixBusTests {
    static JsonObject Mixer(string path) {
        using var db = new UtvProject.Database(path, 1);
        var body = JsonNode.Parse(db.Read("SELECT body FROM revision"))!;
        Assert.Equal(19, (int)body["utvtu_desktop_v2"]!["history"]!["Version"]!);
        return body["mixer"]!.AsObject();
    }

    [Fact]
    public void TemplatesKeepTheMixerAndLeaveMusicAndAutomationInTheSource() {
        var directory = Directory.CreateTempSubdirectory("utv-template-mix-");
        try {
            var project = OpenUtau.Core.Format.Ustx.Create();
            var voice = UMixBus.Create("Voices", MixBusKind.Group) with { GainDb = -3, Solo = true };
            var room = UMixBus.Create("Room", MixBusKind.Reverb) with { RoomSize = .67 };
            var bank = new MixBusBank([voice, room]);
            project.MixBuses = bank;
            project.parts.Add(new UVoicePart { trackNo = 0 });
            var track = project.tracks[0];
            track.Solo = true;
            track.Routing = TrackRouting.Direct.Output(voice.Id).Send(room.Id, -15.75);
            track.Automation = new([new(0, -60), new(960, 0)], []);
            string path = Path.Combine(directory.FullName, "template.utv");
            UtvProject.SaveTemplate(path, project);
            var copy = UtvProject.OpenCopy(path);
            Assert.Empty(copy.parts);
            Assert.True(copy.MixBuses.Same(bank.Upsert(voice with { Solo = false })));
            Assert.True(Assert.Single(copy.tracks).Routing.Same(track.Routing));
            Assert.False(copy.tracks[0].Solo);
            Assert.True(track.Solo);
            Assert.True(copy.tracks[0].Automation.IsEmpty);
            Assert.Same(bank, project.MixBuses);
            Assert.True(project.MixBuses.Find(voice.Id)!.Solo);
            Assert.False(track.Automation.IsEmpty);
            Assert.Single(project.parts);
        } finally {
            directory.Delete(true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SaveReorderDeleteReopenAndRebindEveryRouteByIdentity(bool firstSaveWithBuses) {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var before = (doc.Project, doc.Recovered, doc.EnableUtvRecovery, doc.playPosTick);
        var directory = Directory.CreateTempSubdirectory("utv-bus-");
        try {
            doc.EnableUtvRecovery = false;
            var project = OpenUtau.Core.Format.Ustx.Create();
            project.tracks.Add(new UTrack { TrackNo = 1, TrackName = "Backing" });
            doc.ExecuteCmd(new LoadProjectNotification(project));
            var folder = Path.Combine(directory.FullName, "bus");
            string path = firstSaveWithBuses ? "" : UtvProject.CreateCopy(folder, project);
            if (!firstSaveWithBuses) Formats.LoadProject([path]);
            var group = UMixBus.Create("人声", MixBusKind.Group) with { GainDb = -2.5, Pan = 11 };
            var room = UMixBus.Create("空间", MixBusKind.Reverb) with { RoomSize = .75 };
            var echo = UMixBus.Create("Echo", MixBusKind.Delay) with { DelayMs = 480, Feedback = .41 };
            var bank = new MixBusBank([group, room, echo]);
            var lead = TrackRouting.Direct.Output(group.Id).Send(room.Id, -12).Send(echo.Id, -18);
            var backing = TrackRouting.Direct.Output(group.Id).Send(room.Id, -6);
            void Apply(UCommand command) {
                doc.StartUndoGroup("mixer.routing.undo");
                doc.ExecuteCmd(command);
                doc.EndUndoGroup();
            }
            void SaveAndOpen() {
                UtvProject.SaveExisting(path, doc.Project);
                Formats.LoadProject([path]);
            }
            Apply(new SetMixRoutingCommand(doc.Project, bank, new Dictionary<UTrack, TrackRouting> {
                [doc.Project.tracks[0]] = lead, [doc.Project.tracks[1]] = backing,
            }));
            if (firstSaveWithBuses) {
                path = UtvProject.CreateCopy(folder, project);
                Formats.LoadProject([path]);
            } else SaveAndOpen();
            var mixer = Mixer(path);
            Assert.Equal(6, mixer["channels"]!.AsObject().Count);
            Assert.Equal(8, mixer["routes"]!.AsObject().Count);
            Assert.Equal(3, mixer["routes"]!.AsObject().Count(x => (string?)x.Value!["role"] == "send"));
            Assert.True(doc.Project.MixBuses.Same(bank));
            Assert.True(doc.Project.tracks[0].Routing.Same(lead));
            Assert.True(doc.Project.tracks[1].Routing.Same(backing));
            Assert.DoesNotContain("routing:", UstxCompatibility.SerializeForSave(doc.Project));
            Apply(new MoveTrackCommand(doc.Project, doc.Project.tracks[0], false));
            Apply(new SetMixRoutingCommand(doc.Project, bank.Upsert(group with { Solo = true })));
            SaveAndOpen();
            Assert.True(doc.Project.MixBuses.Find(group.Id)!.Solo);
            Assert.Equal(mixer["routes"]!.AsObject().Select(x => x.Key).Order(),
                Mixer(path)["routes"]!.AsObject().Select(x => x.Key).Order());
            Assert.True(doc.Project.tracks[1].Routing.Same(lead));
            Apply(new RemoveTrackCommand(doc.Project, doc.Project.tracks[1]));
            Apply(new SetMixRoutingCommand(doc.Project, MixBusBank.Empty));
            Assert.True(doc.Project.tracks[0].Routing.IsDirect);
            SaveAndOpen();
            Assert.Equal(2, Mixer(path)["channels"]!.AsObject().Count);
            Assert.Empty(doc.Project.MixBuses.Buses);
            doc.Undo();
            Assert.True(doc.Project.tracks[0].Routing.Same(backing));
            doc.Undo();
            Assert.True(doc.Project.tracks[1].Routing.Same(lead));
            doc.Undo();
            Assert.True(doc.Project.MixBuses.Same(bank));
            SaveAndOpen();
            doc.Undo();
            Assert.True(doc.Project.tracks[0].Routing.Same(lead));
            doc.Undo();
            Assert.Empty(doc.Project.MixBuses.Buses);
            Assert.All(doc.Project.tracks, track => Assert.True(track.Routing.IsDirect));
            SaveAndOpen();
            doc.Redo();
            Assert.True(doc.Project.MixBuses.Same(bank));
            Assert.True(doc.Project.tracks[0].Routing.Same(lead));
            Apply(new SetMixRoutingCommand(doc.Project, bank.Without(room.Id)));
            Assert.False(doc.GetRedoState(out _));
            SaveAndOpen();
            Assert.Null(doc.Project.tracks[1].Routing.Level(room.Id));
            Assert.Equal(-18, doc.Project.tracks[0].Routing.Level(echo.Id));
            doc.Undo();
            Assert.True(doc.Project.tracks[0].Routing.Same(lead));
        } finally {
            doc.ExecuteCmd(new LoadProjectNotification(before.Project));
            doc.ExecuteCmd(new SetPlayPosTickNotification(before.playPosTick));
            doc.EnableUtvRecovery = before.EnableUtvRecovery;
            doc.Recovered = before.Recovered;
            directory.Delete(true);
        }
    }

    [Fact]
    public void RefusesFeedbackDuplicateAndDanglingRoutesBeforeMutatingTheProject() {
        var project = OpenUtau.Core.Format.Ustx.Create();
        var bus = UMixBus.Create("Room", MixBusKind.Reverb);
        var group = UMixBus.Create("Group", MixBusKind.Group);
        var bank = new MixBusBank([group, bus]);
        Assert.Throws<InvalidDataException>(() => bank.Upsert(bus with { Feedback = 1 }));
        Assert.Throws<InvalidDataException>(() => bank.Upsert(group with { Pan = double.NaN }));
        Assert.Throws<InvalidDataException>(() => new MixBusBank([group, group]));
        Assert.Throws<InvalidDataException>(() => new TrackRouting(null, [new(bus.Id, -2), new(bus.Id, 0)]));
        Assert.Throws<InvalidDataException>(() => new TrackRouting(bus.Id, [new(bus.Id, 0)]));
        foreach (var route in new[] { TrackRouting.Direct.Output(bus.Id), TrackRouting.Direct.Send(group.Id, -9),
                     TrackRouting.Direct.Send(Guid.NewGuid(), -2) }) {
            Assert.Throws<InvalidDataException>(() => new SetMixRoutingCommand(project, bank,
                new Dictionary<UTrack, TrackRouting> { [project.tracks[0]] = route }));
        }
        Assert.Empty(project.MixBuses.Buses);
        Assert.True(project.tracks[0].Routing.IsDirect);
    }
}
