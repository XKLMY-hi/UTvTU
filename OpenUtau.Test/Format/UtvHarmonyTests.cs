using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Format;

[Collection("UtvDesktop")]
public class UtvHarmonyTests {
    static readonly UChord original = UChord.Create(110, 1450, 10, UChordQuality.Minor7, 5);
    static readonly UChordChart chart = new(UScaleMode.NaturalMinor, [original]);

    [Fact]
    public void ChordsAreImmutableHalfOpenAndReplaceOnlyTheSelectedInterval() {
        var next = UChord.Create(1450, 1800, 0, UChordQuality.Power);
        var input = new[] { next, original };
        var data = new UChordChart(UScaleMode.Major, input);
        input[0] = original;
        Assert.Null(data.At(109));
        Assert.Equal(original, data.At(110));
        Assert.Equal(next, data.At(1450));
        Assert.Null(data.At(1800));
        Assert.Equal(2, data.FirstAfter(1800));
        var split = data.Replace(600, 800);
        Assert.Equal(original with { End = 600 }, split.At(599));
        Assert.Null(split.At(600));
        Assert.NotEqual(original.Id, split.At(800)!.Id);
        Assert.Empty(split.InRange(600, 800));
        Assert.Equal(2, split.InRange(799, 1451).Count());
        Assert.Equal(original, data.At(730));
        Assert.Throws<ArgumentOutOfRangeException>(() => data.Replace(600, 800, next));
        foreach (var invalid in new[] {
            original with { Id = Guid.Empty }, original with { Root = -1 }, original with { Bass = 12 },
            original with { Quality = 0 }, original with { End = 110 }, original with { Start = -1 }
        }) Assert.Throws<InvalidDataException>(() => new UChordChart(UScaleMode.Major, [invalid]));
        Assert.Throws<InvalidDataException>(() => new UChordChart(0, []));
        Assert.Throws<InvalidDataException>(() => new UChordChart(UScaleMode.Major, [original, next with { Start = 1200 }]));
        Assert.Throws<InvalidDataException>(() => new UChordChart(UScaleMode.Major, [original, next with { Id = original.Id }]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(4)]
    public void KeyChordAndSectionGesturesSurviveSaveReopenAndBranch(int cursor) {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var before = (doc.Project, doc.Recovered, doc.EnableUtvRecovery, doc.playPosTick);
        var folder = Directory.CreateTempSubdirectory("utv-chart-");
        void Apply(params UCommand[] commands) {
            doc.StartUndoGroup();
            foreach (var edit in commands) doc.ExecuteCmd(edit);
            doc.EndUndoGroup();
        }
        try {
            doc.EnableUtvRecovery = false;
            var project = OpenUtau.Core.Format.Ustx.Create();
            var range = USection.Create("A", 240, 720);
            project.sections = [range];
            doc.ExecuteCmd(new LoadProjectNotification(project));
            string file = UtvProject.CreateCopy(Path.Combine(folder.FullName, "part"), project);
            Formats.LoadProject([file]);
            var p = doc.Project;
            var key = new KeyCommand(p, 2);
            Assert.False(key.AffectsSynthesis);
            Apply(key);
            var change = new SetHarmonyCommand(p, 9, chart);
            Assert.False(change.AffectsSynthesis);
            Apply(change);
            Assert.DoesNotContain("harmony:", UstxCompatibility.SerializeForSave(p));
            Assert.DoesNotContain(original.Id.ToString(), UstxCompatibility.SerializeForSave(p));
            Assert.Throws<InvalidOperationException>(() => SectionTransfer.Plan(p, range, 960, false));
            var plan = SectionTransfer.Plan(p, range, 1920, true);
            Apply(plan.Commands.ToArray());
            var moved = p.Harmony;
            Assert.Equal(3, moved.Events.Count);
            Assert.Equal(3, moved.Events.Select(chord => chord.Id).Distinct().Count());
            Assert.Equal(240, moved.At(150)!.End);
            Assert.Null(moved.At(240));
            Assert.Equal(720, moved.At(720)!.Start);
            Assert.Equal(2400, moved.At(1920)!.End);
            Assert.Equal(5, moved.At(1920)!.Bass);
            Assert.Equal(3840, SectionTransfer.AppendPosition(p, plan.Result));
            Apply(new KeyCommand(p, 5));
            for (int i = cursor; i < 4; i++) doc.Undo();
            UtvProject.SaveExisting(file, p);
            Formats.LoadProject([file]);
            Assert.Equal((cursor, 4 - cursor, 0), doc.GetUtvCopyCounts());
            for (int i = cursor; i > 0; --i) doc.Undo();
            Assert.True(doc.Project.Harmony.IsEmpty);
            Assert.Equal(0, doc.Project.key);
            UtvProject.SaveExisting(file, doc.Project);
            Formats.LoadProject([file]);
            doc.Redo();
            Assert.Equal(2, doc.Project.key);
            doc.Redo();
            Assert.Equal(9, doc.Project.key);
            Assert.True(chart.Same(doc.Project.Harmony));
            doc.Redo();
            Assert.True(moved.Same(doc.Project.Harmony));
            Assert.Equal(plan.Result, Assert.Single(doc.Project.sections));
            doc.Redo();
            Assert.Equal(5, doc.Project.key);
            doc.Undo();
            doc.Undo();
            var copy = SectionTransfer.Plan(doc.Project, range, 3840, false);
            Apply(copy.Commands.ToArray());
            Assert.False(doc.GetRedoState(out _));
            UtvProject.SaveExisting(file, doc.Project);
            Formats.LoadProject([file]);
            Assert.Equal(2, doc.Project.Harmony.Events.Count);
            Assert.Equal(original, doc.Project.Harmony.At(240));
            Assert.NotEqual(original.Id, doc.Project.Harmony.At(3840)!.Id);
            var template = Path.Combine(folder.FullName, "template.utv");
            UtvProject.SaveTemplate(template, doc.Project);
            var empty = UtvProject.OpenCopy(template);
            Assert.Empty(empty.Harmony.Events);
            Assert.Equal((9, UScaleMode.NaturalMinor), (empty.key, empty.Harmony.Scale));
            using (var db = new UtvProject.Database(file, 2)) {
                var body = JsonNode.Parse(db.Read("SELECT body FROM revision"))!;
                var ext = body["utvtu_desktop_v2"]!;
                Assert.Equal(22, (int)ext["history"]!["Version"]!);
                ext["chord_chart"]!["Events"]![0]!["Root"] = 11;
                db.Run("UPDATE revision SET body=?1", body.ToJsonString());
            }
            Assert.Throws<InvalidDataException>(() => UtvProject.OpenCopy(file));
        } finally {
            doc.ExecuteCmd(new LoadProjectNotification(before.Project));
            doc.ExecuteCmd(new SetPlayPosTickNotification(before.playPosTick));
            doc.EnableUtvRecovery = before.EnableUtvRecovery;
            doc.Recovered = before.Recovered;
            folder.Delete(true);
        }
    }
}
