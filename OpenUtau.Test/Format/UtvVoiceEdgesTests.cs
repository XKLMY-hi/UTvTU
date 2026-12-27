using System;
using System.IO;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Format;

[Collection("UtvDesktop")]
public class UtvVoiceEdgesTests {
    [Theory]
    [InlineData(15)]
    [InlineData(-15)]
    public void DraggingLeadingEdgesKeepsSingingAndBothCurvesAtTheirAbsoluteTime(int step) {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var previous = doc.Project;
        var folder = Directory.CreateTempSubdirectory("utv-voice-edges-");
        try {
            var project = OpenUtau.Core.Format.Ustx.Create();
            var voice = new UVoicePart { position = 960, Duration = 3840, name = "Lead" };
            var empty = new UVoicePart { position = 6720, Duration = 3840, name = "Harmony" };
            voice.notes.Add(project.CreateNote(60, 480, 240));
            voice.notes.Add(project.CreateNote(62, 720, 240));
            project.parts.AddRange([voice, empty]);
            doc.ExecuteCmd(new LoadProjectNotification(project));
            doc.StartUndoGroup("command.part.edit");
            doc.ExecuteCmd(new MergedSetCurveCommand(project, voice, OpenUtau.Core.Format.Ustx.PITD, [], [],
                [480, 485, 490], [0, 25, 0]));
            doc.ExecuteCmd(new SetMaskedCurveValuesCommand(voice, OpenUtau.Core.Format.Ustx.RPIT, [(485, 6150), (490, 6100)]));
            doc.EndUndoGroup();
            void Check(int delta) {
                var part = doc.Project.parts.OfType<UVoicePart>().Single(p => p.name == "Lead");
                var rest = doc.Project.parts.Single(p => p.name == "Harmony");
                Assert.Equal((960 - delta, 3840 + delta), (part.position, part.Duration));
                Assert.Equal((6720 - delta, 3840 + delta), (rest.position, rest.Duration));
                Assert.Equal(new[] { 1440, 1680 }, part.notes.Select(n => part.position + n.position));
                Assert.Equal(25, part.curves.Single(c => c.abbr == OpenUtau.Core.Format.Ustx.PITD).Sample(1445 - part.position));
                Assert.True(Assert.Single(part.maskedCurves).TrySample(1445 - part.position, out var masked));
                Assert.Equal(6150, masked);
            }
            doc.StartUndoGroup("command.part.edit");
            for (int i = 0; i < 16; ++i) {
                doc.ExecuteCmd(new ResizeVoicePartCommand(project, voice, step, true));
                doc.ExecuteCmd(new ResizeVoicePartCommand(project, empty, step, true));
            }
            doc.EndUndoGroup();
            Check(16 * step);
            doc.Undo();
            Check(0);
            doc.Redo();
            string file = UtvProject.CreateCopy(Path.Combine(folder.FullName, "studio"), project);
            Formats.LoadProject([file]);
            Check(16 * step);
            var history = UtvHistory.For(doc.Project)!;
            Assert.Equal(2, history.Groups.Length);
            Assert.Equal(6, history.Groups[1].Commands.Count);
            doc.Undo();
            Check(0);
            UtvProject.SaveExisting(file, doc.Project);
            Formats.LoadProject([file]);
            Check(0);
            doc.Redo();
            Check(16 * step);
            doc.Undo();
            doc.Undo();
            var original = doc.Project.parts.OfType<UVoicePart>().Single(p => p.name == "Lead");
            Assert.Empty(original.maskedCurves);
            Assert.All(original.curves, c => Assert.True(c.IsEmpty));
        } finally {
            if (doc.ActiveUndoGroup != null) doc.EndUndoGroup();
            doc.ExecuteCmd(new LoadProjectNotification(previous));
            folder.Delete(true);
        }
    }

    [Fact]
    public void ExtendingVoicePartInATransactionKeepsEarlierHistoryAndRedo() {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var previous = doc.Project;
        var folder = Directory.CreateTempSubdirectory("utv-voice-extend-");
        try {
            var project = OpenUtau.Core.Format.Ustx.Create();
            doc.ExecuteCmd(new LoadProjectNotification(project));
            var part = new UVoicePart { position = 0, Duration = 3840 };
            doc.StartUndoGroup("command.part.add");
            doc.ExecuteCmd(new AddPartCommand(project, part));
            doc.EndUndoGroup();
            doc.StartUndoGroup("command.part.edit");
            for (int i = 0; i < 16; ++i) doc.ExecuteCmd(new ResizeVoicePartCommand(project, part, 240, false));
            doc.ExecuteCmd(new AddNoteCommand(part, project.CreateNote(60, 4320, 480)));
            doc.EndUndoGroup();
            string file = UtvProject.CreateCopy(Path.Combine(folder.FullName, "studio"), project);
            Formats.LoadProject([file]);
            var voice = Assert.IsType<UVoicePart>(Assert.Single(doc.Project.parts));
            Assert.Equal(7680, voice.Duration);
            Assert.Equal(2, UtvHistory.For(doc.Project)!.Groups[1].Commands.Count);
            doc.Undo();
            Assert.Empty(voice.notes);
            Assert.Equal(3840, voice.Duration);
            doc.Undo();
            Assert.Empty(doc.Project.parts);
            doc.Redo();
            doc.Redo();
            Assert.Equal(7680, voice.Duration);
            Assert.Equal(4320, Assert.Single(voice.notes).position);
        } finally {
            if (doc.ActiveUndoGroup != null) doc.EndUndoGroup();
            doc.ExecuteCmd(new LoadProjectNotification(previous));
            folder.Delete(true);
        }
    }
}
