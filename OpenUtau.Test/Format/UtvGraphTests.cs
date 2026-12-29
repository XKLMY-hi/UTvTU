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
public class UtvGraphTests {
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public void GraphBindingsFollowTrackObjectsAndPreserveUnknownNodesAfterReopen(int rewind) {
        if (!OperatingSystem.IsWindows()) return;
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var previous = doc.Project;
        var folder = Directory.CreateTempSubdirectory("utv-graphs-");
        try {
            var initial = OpenUtau.Core.Format.Ustx.Create();
            initial.tracks[0].TrackName = "A";
            initial.tracks.Add(new UTrack(initial) { TrackNo = 1, TrackName = "B" });
            var path = UtvProject.CreateCopy(Path.Combine(folder.FullName, "session"), initial);
            Formats.LoadProject([path]);
            var project = doc.Project;
            UTrack A() => doc.Project.tracks.Single(t => t.TrackName == "A");
            UTrack B() => doc.Project.tracks.Single(t => t.TrackName == "B");
            UGraphNode Node(UProject p) => p.expressionGraphs!.Single(g => g.id == "tone").nodes.Single(n => n.id == 901);
            void Edit(UCommand cmd) {
                doc.StartUndoGroup();
                doc.ExecuteCmd(cmd);
                doc.EndUndoGroup();
            }
            ExpressionGraphEdits.Apply(project, draft => {
                var graph = ExpressionGraphEdits.CreateDefault("tone", "Voice", Renderers.CLASSIC);
                graph.nodes.Add(new UGraphNode { id = 901, type = "test.future", x = 81.5f, y = -123,
                    parameters = new() { ["mode"] = "x: 2 = true", ["scale"] = "0.20" } });
                draft.Graphs.Add(graph);
                draft.TrackOverrides[0] = "tone";
                draft.Defaults.Add(Renderers.CLASSIC, "tone");
            });
            ExpressionGraphEdits.Apply(project, draft => draft.Find("tone")!.nodes.Last().x = -124.75f);
            var state = doc.CaptureUtvHistory(project, doc.CopyHistory);
            Assert.Equal(27, state.Version);
            var detached = UtvProject.OpenCopy(path);
            var replay = UtvHistory.For(detached)!;
            var first = state.Groups[0];
            string Change(UtvHistory.Gesture step) => JsonSerializer.Serialize(new UtvHistory.RecoveryEdit(step.Name, step.Steps));
            var start = first.Steps.Single();
            var content = start.Graph!;
            var invalid = first with { Steps = [start with { Graph = content with { Tracks = content.Tracks.Reverse().ToArray() } }] };
            Assert.Throws<InvalidDataException>(() => replay.Recover(detached, Change(invalid)));
            Assert.Null(detached.expressionGraphs);
            Assert.Null(detached.tracks[0].ExpressionGraph);
            foreach (var step in state.Groups) replay.Recover(detached, Change(step));
            Assert.Equal(-124.75f, Node(detached).x);
            Assert.Equal("tone", detached.tracks[0].ExpressionGraph);

            Edit(new MoveTrackCommand(project, B(), true));
            Assert.Equal(0, B().TrackNo);
            ExpressionGraphEdits.Apply(project, draft => {
                draft.TrackOverrides[0] = "tone";
                draft.TrackOverrides[1] = null;
                draft.Defaults.Clear();
            });
            Edit(new RemoveTrackCommand(project, B()));
            Assert.Equal((5, 0, 0), doc.GetUtvCopyCounts());
            for (int i = 0; i < rewind; ++i) doc.Undo();
            UtvProject.SaveExisting(path, project);
            Formats.LoadProject([path]);
            Assert.Equal((5 - rewind, rewind, 0), doc.GetUtvCopyCounts());
            for (int i = rewind; i < 5; ++i) doc.Undo();
            Assert.Null(doc.Project.expressionGraphs);
            Assert.Null(A().ExpressionGraph);
            Assert.Null(B().ExpressionGraph);
            doc.Redo();
            Assert.Equal(81.5f, Node(doc.Project).x);
            Assert.Equal("0.20", Node(doc.Project).GetString("scale"));
            Assert.Equal("x: 2 = true", Node(doc.Project).GetString("mode"));
            Assert.Equal("tone", doc.Project.defaultExpressionGraphs![Renderers.CLASSIC]);
            Assert.Equal("tone", A().ExpressionGraph);
            Assert.Null(B().ExpressionGraph);
            doc.Redo();
            Assert.Equal(-124.75f, Node(doc.Project).x);
            Assert.False(UtvHistory.For(doc.Project)!.Groups[1].Commands.Single().AffectsSynthesis);
            doc.Redo();
            Assert.Equal(1, A().TrackNo);
            Assert.Equal("tone", A().ExpressionGraph);
            doc.Redo();
            Assert.Null(doc.Project.defaultExpressionGraphs);
            Assert.Equal("tone", B().ExpressionGraph);
            Assert.Null(A().ExpressionGraph);
            doc.Redo();
            Assert.Same(A(), Assert.Single(doc.Project.tracks));
            doc.Undo();
            ExpressionGraphEdits.Apply(doc.Project, draft => draft.Remove("tone"));
            Assert.Null(B().ExpressionGraph);
            Assert.Equal((5, 0, 0), doc.GetUtvCopyCounts());
            UtvProject.SaveExisting(path, doc.Project);
            Formats.LoadProject([path]);
            Assert.Null(doc.Project.expressionGraphs);
            doc.Undo();
            Assert.Equal("tone", B().ExpressionGraph);
            Assert.Equal(-124.75f, Node(doc.Project).x);
        } finally {
            doc.ExecuteCmd(new LoadProjectNotification(previous));
            folder.Delete(true);
        }
    }
}
