using System;
using System.IO;
using System.Text.Json;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Test.App;

public partial class RecoveryPersistenceTests {
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FirstGestureCommitsSavedBodyAndOneRowTogetherAndKeepsTheRedoNote(bool background) {
        if (!OperatingSystem.IsWindows()) return;
        var doc = DocManager.Inst;
        var prior = (doc.EnableUtvRecovery, doc.BackgroundUtvRecovery);
        var project = Project();
        var part = new UVoicePart { trackNo = 0, Duration = 1920 };
        project.parts.Add(part);
        doc.ExecuteCmd(new LoadProjectNotification(project));
        doc.EnableUtvRecovery = true;
        doc.BackgroundUtvRecovery = background;
        var file = Path.Combine(directory, "start.utv");
        void Save() {
            var save = new SaveProjectNotification(file);
            doc.ExecuteCmd(save);
            Assert.True(save.Succeeded);
            Assert.True(doc.ChangesSaved);
        }
        string ReadFirstRow() {
            using var source = new UtvProject.Database(file, 1);
            using var log = new UtvProject.Database(Preferences.Default.RecoveryPath, 1);
            Assert.Equal("2", log.Read("SELECT count(*) FROM recovery"));
            Assert.Equal(source.Read("SELECT body FROM revision"), log.Read("SELECT payload FROM recovery WHERE seq=0"));
            return log.Read("SELECT payload FROM recovery WHERE seq=1");
        }
        try {
            Save();
            var note = project.CreateNote(60, 0, 240);
            doc.StartUndoGroup("pencil");
            doc.ExecuteCmd(new AddNoteCommand(part, note));
            doc.ExecuteCmd(new ChangeNoteLyricCommand(part, note, "ma"));
            doc.EndUndoGroup();
            var added = JsonSerializer.Deserialize<UtvHistory.RecoveryEdit>(ReadFirstRow())!;
            Assert.Equal(doc.CopyHistory.NoteId(note), Assert.Single(added.Added!).Id);
            Save();
            doc.Undo();
            Assert.Equal("undo", ReadFirstRow());
            var undone = UtvProject.OpenCopy(Preferences.Default.RecoveryPath);
            Assert.Empty(Assert.IsType<UVoicePart>(Assert.Single(undone.parts)).notes);
            Assert.Equal(0, UtvHistory.For(undone)!.Cursor);
            Save();
            doc.Redo();
            Assert.Equal("redo", ReadFirstRow());
            File.Move(file, file + ".moved");
            var recovered = UtvProject.OpenCopy(Preferences.Default.RecoveryPath);
            var restored = Assert.Single(Assert.IsType<UVoicePart>(Assert.Single(recovered.parts)).notes);
            Assert.Equal("ma", restored.lyric);
            Assert.Equal(doc.CopyHistory.NoteId(note), UtvHistory.For(recovered)!.NoteId(restored));
            Assert.Equal(1, UtvHistory.For(recovered)!.Cursor);
            Assert.Empty(recovered.FilePath);
        } finally {
            UtvProject.CloseRecovery(project);
            (doc.EnableUtvRecovery, doc.BackgroundUtvRecovery) = prior;
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void DirectAndUnloggedChangesForceAFreshSnapshot(bool direct, bool existingLog) {
        if (!OperatingSystem.IsWindows()) return;
        var doc = DocManager.Inst;
        var prior = (doc.EnableUtvRecovery, doc.BackgroundUtvRecovery);
        var path = UtvProject.CreateCopy(Path.Combine(directory, "unlogged"), Project());
        Formats.LoadProject([path]);
        var project = doc.Project;
        doc.EnableUtvRecovery = doc.BackgroundUtvRecovery = true;
        void Edit(double volume) {
            doc.StartUndoGroup();
            doc.ExecuteCmd(TrackMixCommands.Volume(project.tracks[0], volume));
            doc.EndUndoGroup();
        }
        try {
            if (existingLog) Edit(-2);
            if (direct) {
                project.name = "metadata";
                doc.MarkProjectModified();
            } else {
                doc.EnableUtvRecovery = false;
                Edit(-4);
                doc.EnableUtvRecovery = true;
            }
            Edit(-6);
            Assert.True(UtvProject.HasCurrentRecovery(project));
            using (var db = new UtvProject.Database(Preferences.Default.RecoveryPath, 1))
                Assert.Equal("1", db.Read("SELECT count(*) FROM recovery"));
            var copy = UtvProject.OpenCopy(Preferences.Default.RecoveryPath);
            Assert.Equal(direct ? "metadata" : "Recovery", copy.name);
            Assert.Equal(-6, copy.tracks[0].Volume);
            Assert.Equal(direct ? 1 : existingLog ? 3 : 2, UtvHistory.For(copy)!.Cursor);
            Assert.Equal(0, UtvProject.OpenCopy(path).tracks[0].Volume);
        } finally {
            UtvProject.CloseRecovery(project);
            (doc.EnableUtvRecovery, doc.BackgroundUtvRecovery) = prior;
        }
    }
}
