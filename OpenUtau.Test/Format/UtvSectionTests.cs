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
public class UtvSectionTests {
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void SectionBoundariesNamesAndBothUndoDirectionsSurviveReopen(int cursor) {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var before = (doc.Project, doc.Recovered, doc.EnableUtvRecovery, doc.playPosTick);
        var folder = Directory.CreateTempSubdirectory("utv-sections-");
        try {
            doc.EnableUtvRecovery = false;
            doc.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Format.Ustx.Create()));
            var a = USection.Create(" 副歌 ", 120, 1920);
            var b = USection.Create("副歌", 960, 3000);
            var c = a with { Name = "Chorus ♩", Start = 0 };
            void Set(params USection[] sections) {
                doc.StartUndoGroup("section.undo");
                doc.ExecuteCmd(new SetSectionsCommand(doc.Project, sections));
                doc.EndUndoGroup();
            }
            Set(a);
            Set(b, c);
            Set(b);
            for (int i = 3; i > cursor; --i) doc.Undo();
            Assert.Equal((cursor, 3 - cursor, 0), doc.GetUtvCopyCounts());
            var path = UtvProject.CreateCopy(Path.Combine(folder.FullName, "sections"), doc.Project);
            Formats.LoadProject([path]);
            Assert.Equal((cursor, 3 - cursor, 0), doc.GetUtvCopyCounts());
            for (int i = cursor; i > 0; --i) doc.Undo();
            Assert.Empty(doc.Project.sections);
            UtvProject.SaveExisting(path, doc.Project);
            Formats.LoadProject([path]);
            Assert.Empty(doc.Project.sections);
            doc.Redo();
            Assert.Equal(a, Assert.Single(doc.Project.sections));
            doc.Redo();
            Assert.Equal(new[] { c, b }, doc.Project.sections);
            doc.Redo();
            Assert.Equal(b, Assert.Single(doc.Project.sections));
            doc.Undo();
            Set(a, b);
            Assert.False(doc.GetRedoState(out _));
            UtvProject.SaveExisting(path, doc.Project);
            Formats.LoadProject([path]);
            Assert.Equal(new[] { a, b }, doc.Project.sections);
            doc.Undo();
            Assert.Equal(new[] { c, b }, doc.Project.sections);
            string legacy = Path.Combine(folder.FullName, "sections.ustxp");
            Assert.True(Ustxp.Save(legacy, doc.Project));
            Assert.Equal(doc.Project.sections, Ustxp.Load(legacy).sections);
        } finally {
            doc.ExecuteCmd(new LoadProjectNotification(before.Project));
            doc.ExecuteCmd(new SetPlayPosTickNotification(before.playPosTick));
            doc.EnableUtvRecovery = before.EnableUtvRecovery;
            doc.Recovered = before.Recovered;
            folder.Delete(true);
        }
    }

    [Fact]
    public void RejectsEmptyRangesAndDuplicateIdentityWithoutChangingTheProject() {
        var project = OpenUtau.Core.Format.Ustx.Create();
        var a = USection.Create("A", 1, 4);
        Assert.Throws<InvalidDataException>(() => USection.Create("empty", 12, 12));
        Assert.Throws<InvalidDataException>(() => USection.Create(" ", 12, 60));
        Assert.Throws<InvalidDataException>(() => new SetSectionsCommand(project, [a, a with { Start = 0 }]));
        Assert.Empty(project.sections);
        Assert.DoesNotContain("sections:", Ustxp.SerializeForSave(project));
    }
}
