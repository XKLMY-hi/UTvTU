using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using OpenUtau.Core;
using OpenUtau.Core.ExpressionGraph;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Format;

[Collection("UtvDesktop")]
public sealed class UtvDefinitionTests {
    [Fact]
    public void RedoResurrectsATrackOnlyCurveAfterSavingWithTheStrokeUndone() {
        if (!OperatingSystem.IsWindows()) return;
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var previous = doc.Project;
        var folder = Directory.CreateTempSubdirectory("utv-local-lane-");
        try {
            var project = OpenUtau.Core.Format.Ustx.Create();
            var part = new UVoicePart { trackNo = 0, Duration = 120 };
            part.notes.Add(project.CreateNote(62, 0, 120));
            project.parts.Add(part);
            string path = UtvProject.CreateCopy(Path.Combine(folder.FullName, "source"), project);
            Formats.LoadProject([path]);
            project = doc.Project;
            UVoicePart Part() => Assert.IsType<UVoicePart>(Assert.Single(doc.Project.parts));
            var local = new UExpressionDescriptor("Local shape", "trkx", -40, 80, 13) { type = UExpressionType.Curve };
            doc.StartUndoGroup("local lane", true);
            doc.ExecuteCmd(new ConfigureExpressionsCommand(project, project.expressions.Values.ToArray(), project.tracks[0], [local]));
            doc.EndUndoGroup();
            doc.StartUndoGroup("draw shape", true);
            doc.ExecuteCmd(new SetCurveCommand(project, Part(), "trkx", 0, -55, 0, 0));
            doc.ExecuteCmd(new SetCurveCommand(project, Part(), "trkx", 90, 93, 0, -55));
            doc.EndUndoGroup();
            int[] ys = Assert.Single(Part().curves).ys.ToArray();
            Assert.Contains(-40, ys);
            Assert.Contains(80, ys);
            doc.Undo();
            doc.Undo();
            UtvProject.SaveExisting(path, project);
            Formats.LoadProject([path]);
            Assert.Equal((0, 2, 0), doc.GetUtvCopyCounts());
            Assert.Empty(doc.Project.tracks[0].TrackExpressions);
            Assert.False(doc.Project.expressions.ContainsKey("trkx"));
            doc.Redo();
            doc.Redo();
            Assert.Same(Assert.Single(doc.Project.tracks[0].TrackExpressions), Assert.Single(Part().curves).descriptor);
            Assert.Equal(ys, Part().curves[0].ys);
            UtvProject.SaveExisting(path, doc.Project);
            Formats.LoadProject([path]);
            Assert.Equal(ys, Assert.Single(Part().curves).ys);
            doc.Undo();
            Assert.Empty(Part().curves[0].xs);
        } finally {
            doc.ExecuteCmd(new LoadProjectNotification(previous));
            folder.Delete(true);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(6)]
    public void ImportedGraphDefinitionsAndDormantCurvesAreReversibleAfterRestart(int rewind) {
        if (!OperatingSystem.IsWindows()) return;
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var previous = doc.Project;
        var folder = Directory.CreateTempSubdirectory("utv-definitions-");
        try {
            var project = OpenUtau.Core.Format.Ustx.Create();
            var part = new UVoicePart { trackNo = 0, Duration = 120 };
            part.notes.Add(project.CreateNote(62, 0, 120));
            project.parts.Add(part);
            string path = UtvProject.CreateCopy(Path.Combine(folder.FullName, "source"), project);
            Formats.LoadProject([path]);
            project = doc.Project;
            var track = project.tracks[0];
            UVoicePart Part() => Assert.IsType<UVoicePart>(Assert.Single(doc.Project.parts));
            UNote Note() => Assert.Single(Part().notes);
            UCurve Curve() => Part().curves.Single(c => c.abbr == "dct");
            void Edit(UCommand command) {
                doc.StartUndoGroup("configuration", true);
                doc.ExecuteCmd(command);
                doc.EndUndoGroup();
            }
            var file = new ExpressionGraphFile {
                graph = ExpressionGraphEdits.CreateDefault("tone", "Tone", Renderers.CLASSIC),
                expressions = [
                    new("Air", "brx", 0, 100, 0, customDefaultValue: 12, skipOutputIfDefault: true),
                    new("Shape", "dct", -100, 100, 0) { type = UExpressionType.Curve },
                    new("Options", "pks", false, ["Off", "Soft", "On"]),
                ],
            };
            Assert.Equal("tone", file.ImportInto(project).GraphId);
            Assert.Equal((1, 0, 0), doc.GetUtvCopyCounts());
            Edit(new ConfigureExpressionsCommand(project, project.expressions.Values.ToArray(), track,
                [new UExpressionDescriptor("Local air", "brx", 0, 175, 3)]));
            Edit(new SetNoteExpressionCommand(project, track, Part(), Note(), "brx", [142]));
            Edit(new SetCurveCommand(project, Part(), "dct", 90, 45, 0, 15));
            int[] xs = Curve().xs.ToArray();
            int[] ys = Curve().ys.ToArray();
            Assert.Contains(45, ys);
            Edit(new ConfigureExpressionsCommand(project, project.expressions.Values.Where(d =>
                d.abbr is not ("brx" or "dct" or "pks")).ToArray(), track, []));
            ExpressionGraphEdits.Apply(project, draft => draft.Remove("tone"));
            Assert.Equal(120, Part().Duration);
            Assert.Equal((6, 0, 0), doc.GetUtvCopyCounts());
            var state = doc.CaptureUtvHistory(project, doc.CopyHistory);
            Assert.Equal(28, state.Version);
            Assert.Equal(2, state.Groups[0].Steps.Length);
            var detached = UtvProject.OpenCopy(path);
            var replay = UtvHistory.For(detached)!;
            foreach (var group in state.Groups)
                replay.Recover(detached, JsonSerializer.Serialize(new UtvHistory.RecoveryEdit(group.Name, group.Steps)));
            var recovered = Assert.IsType<UVoicePart>(detached.parts[0]);
            Assert.Equal(ys, recovered.curves.Single().ys);
            Assert.Equal(142, Assert.Single(recovered.notes.Single().phonemeExpressions).value);
            Assert.False(detached.expressions.ContainsKey("brx"));

            for (int i = 0; i < rewind; ++i) doc.Undo();
            UtvProject.SaveExisting(path, project);
            Formats.LoadProject([path]);
            Assert.Equal((6 - rewind, rewind, 0), doc.GetUtvCopyCounts());
            if (rewind < 2) {
                Assert.False(doc.Project.tracks[0].TryGetExpDescriptor(doc.Project, "brx", out _));
                Assert.Equal(142, Assert.Single(Note().phonemeExpressions).value);
                Assert.Equal(ys, Curve().ys);
            }
            for (int i = rewind; i < 6; ++i) doc.Undo();
            Assert.Null(doc.Project.expressionGraphs);
            Assert.False(doc.Project.expressions.ContainsKey("brx"));
            Assert.Empty(Note().phonemeExpressions);
            Assert.True(Part().curves.All(c => c.xs.Count == 0));
            doc.Redo();
            var p = doc.Project;
            Assert.Equal("tone", Assert.Single(p.expressionGraphs!).id);
            Assert.True(p.expressions["brx"].skipOutputIfDefault);
            Assert.Equal(12, p.expressions["brx"].CustomDefaultValue);
            Assert.Equal(new[] { "Off", "Soft", "On" }, p.expressions["pks"].options);
            doc.Redo();
            var local = Assert.Single(p.tracks[0].TrackExpressions);
            Assert.Equal(175, local.max);
            doc.Redo();
            Assert.Same(local, Assert.Single(Note().phonemeExpressions).descriptor);
            doc.Redo();
            Assert.Same(p.expressions["dct"], Curve().descriptor);
            Assert.Equal(xs, Curve().xs);
            Assert.Equal(ys, Curve().ys);
            doc.Redo();
            doc.Redo();
            Assert.Equal(120, Part().Duration);
            Assert.False(p.expressions.ContainsKey("dct"));
            UtvProject.SaveExisting(path, p);
            Formats.LoadProject([path]);
            doc.Undo();
            doc.Undo();
            Assert.Equal(142, Assert.Single(Note().phonemeExpressions).value);
            Assert.Same(Assert.Single(doc.Project.tracks[0].TrackExpressions), Note().phonemeExpressions[0].descriptor);
            Assert.Equal(ys, Curve().ys);
            Assert.Same(doc.Project.expressions["dct"], Curve().descriptor);
        } finally {
            doc.ExecuteCmd(new LoadProjectNotification(previous));
            folder.Delete(true);
        }
    }
}
