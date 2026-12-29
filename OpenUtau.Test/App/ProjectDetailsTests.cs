using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Test.App;

public partial class RecoveryPersistenceTests {
    [Fact]
    public void ProjectDetailsAndCoverFollowUndoSaveRollbackAndTheRecentProjection() {
        var doc = DocManager.Inst;
        var prior = (doc.EnableUtvRecovery, doc.BackgroundUtvRecovery);
        var project = Project();
        var path = Path.Combine(directory, "fixed.utv");
        doc.ExecuteCmd(new LoadProjectNotification(project));
        doc.EnableUtvRecovery = doc.BackgroundUtvRecovery = true;
        void Apply(string name, ProjectAlbum album) {
            var cmd = new SetProjectInfoCommand(doc.Project, name, album);
            Assert.True(cmd.HasChanges);
            Assert.False(cmd.AffectsSynthesis);
            doc.StartUndoGroup("details");
            doc.ExecuteCmd(cmd);
            doc.EndUndoGroup();
        }
        try {
            UtvProject.SaveAs(path, project, false, false);
            Assert.Null(UtvProject.ReadAlbum(path));
            var input = new ProjectAlbum {
                author = "A", composer = "B", lyricist = "C", arranger = "D", tuning = "E",
                vocals = "F", mixing = "G", template = 2, coverJpeg = "YWJj",
            };
            Apply("  远行  ", input);
            input.composer = "B2";
            Assert.Equal("B", doc.Project.album!.composer);
            Apply("远行", input);
            var recovery = UtvProject.OpenCopy(Preferences.Default.RecoveryPath);
            Assert.Equal("B2", recovery.album!.composer);
            Assert.Equal("YWJj", recovery.album.coverJpeg);
            Assert.Equal(2, UtvHistory.For(recovery)!.Cursor);
            var history = doc.CaptureUtvHistory(project, doc.CopyHistory);
            Assert.Equal(23, history.Version);
            Assert.DoesNotContain("YWJj", JsonSerializer.Serialize(history.Groups.Last()));
            UtvProject.SaveExisting(path, project);
            Assert.Equal(("远行", 2, "YWJj"), UtvProject.ReadAlbum(path)!.Value);
            Assert.False(new SetProjectInfoCommand(project, "远行", input).HasChanges);

            Apply("晨", new ProjectAlbum { template = 3, author = "Alice" });
            Assert.Throws<IOException>(() => UtvProject.SaveExisting(path, project, () => throw new IOException()));
            Assert.Equal(("远行", 2, "YWJj"), UtvProject.ReadAlbum(path)!.Value);
            Assert.Equal("远行", UtvProject.OpenCopy(path).name);
            Assert.Equal("晨", UtvProject.OpenCopy(Preferences.Default.RecoveryPath).name);
            UtvProject.SaveExisting(path, project);
            Assert.Equal(("晨", 3, ""), UtvProject.ReadAlbum(path)!.Value);
            Assert.Equal(path, project.FilePath);

            Formats.LoadProject([path]);
            Assert.Equal((3, 0, 0), doc.GetUtvCopyCounts());
            Assert.True(UstxYaml.IsKnownKey(typeof(UProject), "album"));
            doc.Undo();
            Assert.Equal("远行", doc.Project.name);
            Assert.Equal(ProjectCredits.From(input), ProjectCredits.From(doc.Project.album));
            Assert.Equal("YWJj", doc.Project.album!.coverJpeg);
            doc.Undo();
            Assert.Equal("B", doc.Project.album!.composer);
            doc.Undo();
            Assert.Equal("Recovery", doc.Project.name);
            Assert.Null(doc.Project.album);
            UtvProject.SaveExisting(path, doc.Project);
            Assert.Null(UtvProject.ReadAlbum(path));
            Formats.LoadProject([path]);
            Assert.Equal((0, 3, 0), doc.GetUtvCopyCounts());
            doc.Redo();
            Assert.Equal("YWJj", doc.Project.album!.coverJpeg);
            doc.Redo();
            Assert.Equal("B2", doc.Project.album!.composer);
            doc.Redo();
            Assert.Equal("晨", doc.Project.name);
            Assert.Equal("", doc.Project.album!.coverJpeg);
            Assert.Equal("Alice", doc.Project.album.author);
        } finally {
            UtvProject.CloseRecovery(doc.Project);
            (doc.EnableUtvRecovery, doc.BackgroundUtvRecovery) = prior;
        }
    }

    [Fact]
    public void ProjectDetailsRejectOutOfSequenceCreditsAndCoverChanges() {
        var p = Project();
        p.album = new ProjectAlbum { composer = "B", coverJpeg = "Yg==" };
        var info = ProjectInfo.From(p);
        string cover = p.album.coverJpeg;
        var next = info with { Name = "updated" };
        var wrongName = new UtvHistory.InfoEdit(next, info, null);
        var wrongArt = new UtvHistory.InfoEdit(info, next, new CoverChange("X", ""));
        Assert.Throws<InvalidDataException>(() => wrongName.Verify(ref info, ref cover, true));
        Assert.Throws<InvalidDataException>(() => wrongArt.Verify(ref info, ref cover, true));
        Assert.Throws<ArgumentException>(() => new SetProjectInfoCommand(p, "  ", p.album));
        Assert.Equal("Recovery", p.name);
        Assert.Equal("Yg==", p.album.coverJpeg);
    }
}
