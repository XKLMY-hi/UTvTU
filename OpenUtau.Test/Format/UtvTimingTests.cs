using System;
using System.IO;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Format;

[Collection("UtvDesktop")]
public class UtvTimingTests {
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(5)]
    public void InteractiveTempoAndMeterUseTheExistingPortableMapInBothDirections(int cursor) {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var previous = doc.Project;
        var folder = Directory.CreateTempSubdirectory("utv-clock-");
        bool recovered = doc.Recovered;
        try {
            var p = OpenUtau.Core.Format.Ustx.Create();
            doc.ExecuteCmd(new LoadProjectNotification(p));
            doc.Recovered = false;
            void Edit(params UCommand[] commands) {
                doc.StartUndoGroup("command.project.tempo");
                foreach (var command in commands) doc.ExecuteCmd(command);
                doc.EndUndoGroup();
            }
            Edit(new BpmCommand(p, 147.5));
            Edit(new TimeSignatureCommand(p, 3, 4));
            Edit(new AddTempoChangeCommand(p, 2500, 73), new AddTimeSigCommand(p, 9, 7, 8));
            Edit(new AddTempoChangeCommand(p, 960, 100), new AddTimeSigCommand(p, 3, 6, 8));
            Edit(new DelTempoChangeCommand(p, 2500), new DelTimeSigCommand(p, 9));
            for (int i = 5; i > cursor; i--) doc.Undo();
            Assert.Equal((cursor, 5 - cursor, 0), doc.GetUtvCopyCounts());
            string path = UtvProject.CreateCopy(Path.Combine(folder.FullName, "map"), p);
            Formats.LoadProject(new[] { path });
            Assert.Equal((cursor, 5 - cursor, 0), doc.GetUtvCopyCounts());
            void Check(int step) {
                var project = doc.Project;
                Assert.Equal(step > 0 ? 147.5 : 120, project.tempos[0].bpm);
                Assert.Equal(step > 1 ? 3 : 4, project.timeSignatures[0].beatPerBar);
                Assert.Equal(step switch {
                    3 => new[] { 0, 2500 }, 4 => new[] { 0, 960, 2500 }, 5 => new[] { 0, 960 }, _ => new[] { 0 },
                }, project.tempos.Select(t => t.position));
                Assert.Equal(step switch {
                    3 => new[] { 0, 9 }, 4 => new[] { 0, 3, 9 }, 5 => new[] { 0, 3 }, _ => new[] { 0 },
                }, project.timeSignatures.Select(t => t.barPosition));
                Assert.Equal(step is 3 or 4 ? 73 : step == 5 ? 100 : step > 0 ? 147.5 : 120,
                    project.timeAxis.GetBpmAtTick(2800));
                Assert.Equal(step is 3 or 4 ? 7 : step == 5 ? 6 : step > 1 ? 3 : 4,
                    project.timeAxis.TimeSignatureAtBar(10).beatPerBar);
            }
            Check(cursor);
            for (int i = cursor; i > 0; i--) { doc.Undo(); Check(i - 1); }
            for (int i = 1; i <= 5; i++) { doc.Redo(); Check(i); }
            UtvProject.SaveExisting(path, doc.Project);
            Formats.LoadProject(new[] { path });
            Check(5);
            doc.Undo();
            Check(4);
            Edit(new BpmCommand(doc.Project, 87));
            Assert.False(doc.GetRedoState(out _));
            UtvProject.SaveExisting(path, doc.Project);
            Formats.LoadProject(new[] { path });
            Assert.Equal(87, doc.Project.tempos[0].bpm);
            doc.Undo();
            Check(4);
        } finally {
            doc.ExecuteCmd(new LoadProjectNotification(previous));
            doc.Recovered = recovered;
            folder.Delete(true);
        }
    }
}
