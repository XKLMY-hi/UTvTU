using System;
using System.IO;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Test.App;

public partial class RecoveryPersistenceTests {
    static UVoicePart TakePart(UProject project) {
        var part = new UVoicePart { trackNo = 0, position = 480, Duration = 960, name = "Vocal" };
        foreach (var (x, word) in new[] { (0, "a"), (240, "b"), (360, "+~"), (600, "c") }) {
            var note = project.CreateNote(64, x, 120);
            note.lyric = word;
            part.notes.Add(note);
        }
        var lead = part.notes.ElementAt(1);
        lead.tuning = -7;
        lead.vibrato.length = 43;
        lead.phonemeOverrides.Add(new UPhonemeOverride { index = 0, offset = -12 });
        lead.Unknown = new UnknownYaml();
        lead.Unknown.Add("vocal_future", new YamlDotNet.RepresentationModel.YamlScalarNode("keep"));
        var curve = new UCurve(project.expressions["pitd"]);
        curve.xs.AddRange([0, 239, 240, 300, 479, 480, 720]);
        curve.ys.AddRange([0, 10, 12, 90, -6, 9, -8]);
        part.curves.Add(curve);
        var mask = new UMaskedCurve("pitch.alt");
        mask.Set(200, .5f, 520, -.75f);
        part.maskedCurves.Add(mask);
        project.parts.Add(part);
        project.ValidateFull();
        return part;
    }

    static void ApplyTakes(params UCommand[] commands) {
        var doc = DocManager.Inst;
        doc.StartUndoGroup("takes", deferValidate: true);
        foreach (var command in commands) doc.ExecuteCmd(command);
        doc.EndUndoGroup();
    }

    [Fact]
    public void VocalVersionsRecoverABothWaysWithTiesCurvesAndUnrelatedNotes() {
        var doc = DocManager.Inst;
        var prior = (doc.EnableUtvRecovery, doc.BackgroundUtvRecovery);
        var project = Project();
        var part = TakePart(project);
        doc.ExecuteCmd(new LoadProjectNotification(project));
        doc.EnableUtvRecovery = doc.BackgroundUtvRecovery = true;
        string path = Path.Combine(directory, "takes.utv");
        var outside = part.notes.Last();
        var original = part.notes.ElementAt(1);
        var tail = part.notes.ElementAt(2);
        try {
            UtvProject.SaveAs(path, project, false, false);
            Assert.Equal(new VocalRange(240, 480, 2), VocalVersions.Range(part, [tail]));
            var keep = VocalVersions.Store(project, part, [tail], "A");
            Assert.False(keep.AffectsSynthesis);
            ApplyTakes(keep);
            var take = Assert.Single(part.VocalTakes);
            Assert.Equal(["b", "+~"], take.Notes.Select(n => n.Lyric));
            Assert.Empty(VocalVersions.Restore(project, part, take.Id, "Backup").Commands);
            var originalMask = part.maskedCurves.Single().ToSteps();
            var changedMask = new UMaskedCurve("pitch.alt");
            changedMask.Set(220, .9f, 540, .9f);
            var curve = part.curves.Single();
            int[] changed = [-1, 14, 30, 20, 15, 16, 42];
            ApplyTakes(new ChangeNoteLyricCommand(part, original, "B"),
                new ChangeNoteLyricCommand(part, outside, "outside"),
                new MergedSetCurveCommand(project, part, "pitd", curve.xs.ToArray(), curve.ys.ToArray(),
                    curve.xs.ToArray(), changed),
                new ReplaceMaskedCurveCommand(part, "pitch.alt", changedMask));
            var recovered = UtvProject.OpenCopy(Preferences.Default.RecoveryPath);
            var saved = Assert.IsType<UVoicePart>(Assert.Single(recovered.parts));
            Assert.Equal("A", Assert.Single(saved.VocalTakes).Name);
            Assert.Equal("B", saved.notes.ElementAt(1).lyric);
            var plan = VocalVersions.Restore(project, part, take.Id, "B");
            Assert.Equal("B", plan.Backup!.Name);
            Assert.Equal(2, plan.Replaced);
            Assert.Equal("B", original.lyric);
            ApplyTakes(plan.Commands.ToArray());
            Assert.Equal(960, part.Duration);
            Assert.Same(outside, part.notes.Last());
            Assert.Equal("outside", outside.lyric);
            var restored = part.notes.ElementAt(1);
            Assert.Equal("b", restored.lyric);
            Assert.Equal(-7, restored.tuning);
            Assert.Equal(43, restored.vibrato.length);
            Assert.Equal(-12, Assert.Single(restored.phonemeOverrides).offset);
            Assert.Contains("vocal_future", UstxYaml.SerializeTree(UtvHistory.NoteTree(restored)));
            Assert.Equal([-1, 14, 12, 90, -6, 16, 42], part.curves.Single().ys);
            foreach (var (tick, value) in part.maskedCurves.Single().ToSteps())
                Assert.Equal(tick >= 240 && tick < 480 ? originalMask[tick] : .9f, value, 4);
            Assert.Equal(2, part.VocalTakes.Length);
            Assert.Equal((3, 0, 0), doc.GetUtvCopyCounts());
            Assert.Equal(24, doc.CaptureUtvHistory(project, doc.CopyHistory).Version);
            UtvProject.SaveExisting(path, project);
            Assert.Same(take, part.VocalTakes[0]);
            Formats.LoadProject([path]);
            part = (UVoicePart)doc.Project.parts.Single();
            Assert.Equal(2, part.VocalTakes.Length);
            Assert.Equal("b", part.notes.ElementAt(1).lyric);
            Assert.Equal(960, part.Duration);
            doc.Undo();
            Assert.Equal("B", part.notes.ElementAt(1).lyric);
            Assert.Equal(changed, part.curves.Single().ys);
            Assert.Single(part.VocalTakes);
            UtvProject.SaveExisting(path, doc.Project);
            Formats.LoadProject([path]);
            doc.Redo();
            part = (UVoicePart)doc.Project.parts.Single();
            Assert.Equal("b", part.notes.ElementAt(1).lyric);
            Assert.Equal("outside", part.notes.Last().lyric);
            var alternate = VocalVersions.Restore(doc.Project, part, part.VocalTakes[1].Id, "C");
            Assert.Null(alternate.Backup);
            ApplyTakes(alternate.Commands.ToArray());
            Assert.Equal("B", part.notes.ElementAt(1).lyric);
            Assert.Equal(2, part.VocalTakes.Length);
            UtvProject.SaveExisting(path, doc.Project);
            Assert.Equal((4, 0, 0), doc.GetUtvCopyCounts());
        } finally {
            UtvProject.CloseRecovery(doc.Project);
            (doc.EnableUtvRecovery, doc.BackgroundUtvRecovery) = prior;
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void VocalVersionsStayAtSongTicksOnTrimAndSurviveRemovalAndRedo(int cursor) {
        var doc = DocManager.Inst;
        bool recording = doc.EnableUtvRecovery;
        doc.EnableUtvRecovery = false;
        try {
            var project = Project();
            var part = TakePart(project);
            doc.ExecuteCmd(new LoadProjectNotification(project));
            string path = Path.Combine(directory, "clip.utv");
            UtvProject.SaveAs(path, project, false, false);
            ApplyTakes(VocalVersions.Store(project, part, [part.notes.ElementAt(1)], "source take"));
            var id = part.VocalTakes[0].Id;
            ApplyTakes(VocalVersions.Rename(part, id, "alternate take"));
            ApplyTakes(new ResizeVoicePartCommand(project, part, 120, true));
            Assert.Equal(720, part.position + part.VocalTakes[0].Start);
            Assert.Equal(360, part.VocalTakes[0].Start);
            var history = doc.CaptureUtvHistory(project, doc.CopyHistory);
            Assert.Single(history.Takes!.Images);
            var sheet = (UVoicePart)part.Clone();
            Assert.Equal(id, Assert.Single(sheet.VocalTakes).Id);
            string exchange = Path.Combine(directory, "exchange.ustx");
            UstxCompatibility.ExportCleanUstx(exchange, project);
            Assert.DoesNotContain("alternate take", File.ReadAllText(exchange));
            Assert.DoesNotContain("vocal_takes", File.ReadAllText(exchange));
            ApplyTakes(new RemovePartCommand(project, part));
            ApplyTakes(new AddPartCommand(project, part));
            for (int i = 5; i > cursor; --i) doc.Undo();
            UtvProject.SaveExisting(path, project);
            Formats.LoadProject([path]);
            Assert.Equal((cursor, 5 - cursor, 0), doc.GetUtvCopyCounts());
            for (int i = cursor; i < 5; i++) doc.Redo();
            part = Assert.IsType<UVoicePart>(Assert.Single(doc.Project.parts));
            Assert.Equal("alternate take", Assert.Single(part.VocalTakes).Name);
            Assert.Equal(720, part.position + part.VocalTakes[0].Start);
            doc.Undo();
            doc.Undo();
            doc.Undo();
            Assert.Equal(240, part.VocalTakes[0].Start);
            doc.Undo();
            Assert.Equal("source take", part.VocalTakes[0].Name);
            ApplyTakes(VocalVersions.Remove(part, id));
            Assert.Empty(part.VocalTakes);
            UtvProject.SaveExisting(path, doc.Project);
            Formats.LoadProject([path]);
            Assert.Equal((2, 0, 0), doc.GetUtvCopyCounts());
            doc.Undo();
            part = (UVoicePart)doc.Project.parts.Single();
            Assert.Equal("source take", Assert.Single(part.VocalTakes).Name);
        } finally {
            doc.EnableUtvRecovery = recording;
        }
    }

    [Fact]
    public void VocalVersionsRejectSplitNotesDisjointSelectionsAndOutOfBoundsWithoutEdits() {
        var p = Project();
        var part = TakePart(p);
        Assert.Throws<InvalidOperationException>(() =>
            VocalVersions.Store(p, part, [part.notes.First(), part.notes.Last()], "bad"));
        Assert.Throws<ArgumentException>(() => VocalVersions.Store(p, part, [], "  "));
        var lead = part.notes.ElementAt(1);
        VocalVersions.Store(p, part, [lead], "A").Execute();
        var take = part.VocalTakes.Single();
        part.Duration = 400;
        Assert.Throws<InvalidOperationException>(() => VocalVersions.Restore(p, part, take.Id, "B"));
        part.Duration = 960;
        lead.position -= 10;
        Assert.Throws<InvalidOperationException>(() => VocalVersions.Restore(p, part, take.Id, "B"));
        Assert.Single(part.VocalTakes);
        Assert.Equal(4, part.notes.Count);
        Assert.Equal(230, lead.position);
    }

    [Fact]
    public void VocalVersionsFillOnlyTheSavedSpanAndCanRestoreADeletedPhrase() {
        var project = Project();
        var part = TakePart(project);
        var curve = part.curves.Single();
        curve.xs = [0, 720];
        curve.ys = [0, 720];
        VocalVersions.Store(project, part, [part.notes.ElementAt(1)], "arc").Execute();
        var saved = Assert.Single(part.VocalTakes);
        part.notes.RemoveWhere(n => n.position is >= 240 and < 480);
        curve.ys = [0, -720];
        var plan = VocalVersions.Restore(project, part, saved.Id, "B");
        foreach (var command in plan.Commands) command.Execute();
        Assert.Null(plan.Backup);
        Assert.Equal(4, part.notes.Count);
        for (int tick = 0; tick <= 720; ++tick)
            Assert.Equal(tick is >= 240 and < 480 ? tick : -tick, curve.Sample(tick));
        Assert.Empty(VocalVersions.Restore(project, part, saved.Id, "B").Commands);
        foreach (var command in plan.Commands.Reverse()) command.Unexecute();
        Assert.Equal(2, part.notes.Count);
        Assert.Equal([0, -720], curve.ys);
    }
}
