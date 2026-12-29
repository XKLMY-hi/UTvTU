using System;
using System.IO;
using OpenUtau.Core;
using OpenUtau.Core.ExpressionGraph;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.Core;

[Collection("AudioFixture")]
public class GraphProjectPersistenceTests {
    [Fact]
    public void UtvRetainsGraphsAndMasksAndDoesNotResurrectRemovedGraphs() {
        if (!OperatingSystem.IsWindows()) return;
        using var dispatcher = TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var folder = Directory.CreateTempSubdirectory("utv-graphs-");
        var doc = DocManager.Inst;
        var previous = doc.Project;
        try {
            var project = Ustx.Create();
            project.expressionGraphs = new() { ExpressionGraphEdits.CreateDefault("g", "Graph", Renderers.CLASSIC) };
            project.defaultExpressionGraphs = new() { [Renderers.CLASSIC] = "g" };
            project.tracks[0].ExpressionGraph = "g";
            var part = new UVoicePart { trackNo = 0, duration = 480 };
            part.maskedCurves.Add(new UMaskedCurve(Ustx.PITO));
            part.maskedCurves[0].SetValues(new[] { (0, 6000.25f), (5, 6100.5f), (100, 6300f) });
            project.parts.Add(part);
            string path = UtvProject.CreateCopy(Path.Combine(folder.FullName, "graphs"), project);
            Formats.LoadProject([path]);
            var read = doc.Project;
            Assert.Equal("g", read.tracks[0].ExpressionGraph);
            Assert.Single(read.expressionGraphs!);
            Assert.Equal("g", read.defaultExpressionGraphs![Renderers.CLASSIC]);
            Assert.Equal(6000.25f, ((UVoicePart)read.parts[0]).maskedCurves[0].runs[0].ys[0]);
            Assert.Equal(2, ((UVoicePart)read.parts[0]).maskedCurves[0].runs.Count);
            var draft = new ExpressionGraphEdits.Draft(read);
            draft.Remove("g");
            new SetExpressionGraphsCommand(read, draft.ToState()).Execute();
            string edited = UtvProject.CreateCopy(Path.Combine(folder.FullName, "without-graphs"), read);
            var reopened = UtvProject.OpenCopy(edited);
            Assert.Null(reopened.tracks[0].ExpressionGraph);
            string saved = ProjectYaml.Encode(reopened);
            Assert.DoesNotContain("expression_graphs:", saved);
            Assert.DoesNotContain("default_expression_graphs:", saved);
            Assert.DoesNotContain("expression_graph:", saved);
        } finally {
            doc.ExecuteCmd(new LoadProjectNotification(previous));
            folder.Delete(true);
        }
    }
}
