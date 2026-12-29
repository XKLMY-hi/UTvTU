using System;
using System.Diagnostics;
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
    public void DesktopNoteRecoveryBurstTimings() {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("UTVTU_TEST_NOTE_RECOVERY") != "1")
            return;
        var doc = DocManager.Inst;
        var prior = (doc.EnableUtvRecovery, doc.BackgroundUtvRecovery);
        var p = Project();
        var part = new UVoicePart { trackNo = 0, Duration = 19200 };
        for (int i = 0; i < 96; i++) part.notes.Add(p.CreateNote(60, i * 120, 90));
        p.parts.Add(part);
        doc.ExecuteCmd(new LoadProjectNotification(p));
        doc.EnableUtvRecovery = doc.BackgroundUtvRecovery = true;
        try {
            void Add(int i) {
                doc.StartUndoGroup();
                doc.ExecuteCmd(new AddNoteCommand(part, p.CreateNote(60, (i + 96) * 120, 90)));
                doc.EndUndoGroup();
            }
            Add(0);
            Add(1);
            Assert.True(UtvProject.HasCurrentRecovery(p));
            double[] costs = new double[16];
            long begin = Stopwatch.GetTimestamp();
            for (int i = 0; i < costs.Length; i++) {
                long stamp = Stopwatch.GetTimestamp();
                Add(i + 2);
                costs[i] = Stopwatch.GetElapsedTime(stamp).TotalMilliseconds;
            }
            double ui = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            Assert.True(UtvProject.HasCurrentRecovery(p));
            double elapsed = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            Array.Sort(costs);
            string path = Preferences.Default.RecoveryPath;
            using (var db = new UtvProject.Database(path, 1)) {
                string rows = db.Read("SELECT count(*) FROM recovery");
                TestContext.Current.TestOutputHelper!.WriteLine(
                    $"UTV recovery 16 inserts, 96 initial, UI total={ui:F3} ms, p50={costs[7]:F3} ms, max={costs[^1]:F3} ms, flushed={elapsed:F3} ms, rows={rows}");
            }
            var loaded = UtvProject.OpenCopy(path);
            Assert.Equal(114, Assert.IsType<UVoicePart>(Assert.Single(loaded.parts)).notes.Count);
            Assert.Equal(18, UtvHistory.For(loaded)!.Cursor);
        } finally {
            UtvProject.CloseRecovery(p);
            (doc.EnableUtvRecovery, doc.BackgroundUtvRecovery) = prior;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoteRowsRecoverPencilDragsDeletesAndBranchesAndKeepTheSameIdentityAfterSaveAs(bool background) {
        if (!OperatingSystem.IsWindows()) return;
        var doc = DocManager.Inst;
        var prior = (doc.EnableUtvRecovery, doc.BackgroundUtvRecovery);
        var project = Project();
        var part = new UVoicePart { trackNo = 0, Duration = 1920 };
        project.parts.Add(part);
        var old = project.CreateNote(63, 120, 120);
        part.notes.Add(old);
        doc.ExecuteCmd(new LoadProjectNotification(project));
        doc.EnableUtvRecovery = true;
        doc.BackgroundUtvRecovery = background;
        void Edit(params UCommand[] commands) {
            doc.StartUndoGroup("pencil", true);
            foreach (var cmd in commands) doc.ExecuteCmd(cmd);
            doc.EndUndoGroup();
        }
        try {
            Edit(new ChangeNoteLyricCommand(part, old, "base"));
            var path = Preferences.Default.RecoveryPath;
            var first = project.CreateNote(60, 360, 120);
            first.lyric = "la";
            first.tuning = -16;
            first.vibrato.length = 20;
            first.vibrato.depth = 38;
            Assert.True(OpenUtau.Core.UTVocal.UTVControls.TryStorageDescriptor("uvt", out var descriptor));
            first.SetVocalExpression(descriptor, 13);
            var last = project.CreateNote(60, 1200, 120);
            Edit(new AddNoteCommand(part, [first, last]), new MoveNoteCommand(part, first, 120, 3),
                new ResizeNoteCommand(part, first, 120), new VibratoLengthCommand(part, first, 50),
                new ChangeNoteLyricCommand(part, first, "ma"));
            Edit(new RemoveNoteCommand(part, [old, last]));
            var firstCopy = UtvProject.OpenCopy(path);
            var note = Assert.Single(Assert.IsType<UVoicePart>(Assert.Single(firstCopy.parts)).notes);
            Assert.Equal((480, 240, 63, "ma", -16), (note.position, note.duration, note.tone, note.lyric, note.tuning));
            Assert.Equal((50f, 38f), (note.vibrato.length, note.vibrato.depth));
            Assert.Equal(13, Assert.Single(note.phonemeExpressions).value);
            Assert.Equal(doc.CopyHistory.NoteId(first), UtvHistory.For(firstCopy)!.NoteId(note));
            doc.Undo();
            doc.Redo();
            doc.Undo();
            Edit(new ChangeNoteLyricCommand(part, first, "re"));
            Edit(new RemoveNoteCommand(part, first));
            doc.Undo();
            var recovered = UtvProject.OpenCopy(path);
            Assert.False(recovered.Saved);
            Assert.Empty(recovered.FilePath);
            var history = UtvHistory.For(recovered)!;
            Assert.Equal(3, history.Cursor);
            Assert.Equal(4, history.Groups.Length);
            using (var db = new UtvProject.Database(path, 1)) {
                Assert.Equal("2", db.Read("PRAGMA user_version"));
                Assert.Equal("9", db.Read("SELECT count(*) FROM recovery"));
                var added = JsonSerializer.Deserialize<UtvHistory.RecoveryEdit>(db.Read("SELECT payload FROM recovery WHERE seq=1"));
                Assert.Equal(2, added!.Added!.Length);
                Assert.Equal("undo", db.Read("SELECT payload FROM recovery WHERE seq=8"));
            }
            doc.EnableUtvRecovery = false;
            doc.ExecuteCmd(new LoadProjectNotification(recovered));
            var file = UtvProject.CreateCopy(Path.Combine(directory, "recovered"), recovered);
            Formats.LoadProject([file]);
            var restored = Assert.IsType<UVoicePart>(Assert.Single(doc.Project.parts));
            var target = restored.notes.ElementAt(1);
            Assert.Equal("re", target.lyric);
            doc.Redo();
            Assert.DoesNotContain(target, restored.notes);
            doc.Undo();
            Assert.Same(target, restored.notes.ElementAt(1));
            doc.Undo();
            Assert.Equal("ma", target.lyric);
            doc.Undo();
            Assert.Equal("base", Assert.Single(restored.notes).lyric);
            doc.Redo();
            Assert.Same(target, restored.notes.ElementAt(1));
            Assert.Equal((480, 240, "ma", 50f), (target.position, target.duration, target.lyric, target.vibrato.length));
        } finally {
            UtvProject.CloseRecovery(project);
            UtvProject.CloseRecovery(doc.Project);
            (doc.EnableUtvRecovery, doc.BackgroundUtvRecovery) = prior;
        }
    }

    [Fact]
    public void ReusingAnArchivedNoteForcesACheckpointAndLegacyLogsStillLoad() {
        if (!OperatingSystem.IsWindows()) return;
        var doc = DocManager.Inst;
        var prior = (doc.EnableUtvRecovery, doc.BackgroundUtvRecovery);
        var p = Project();
        var part = new UVoicePart { trackNo = 0, Duration = 1920 };
        p.parts.Add(part);
        var initial = p.CreateNote(64, 120, 120);
        part.notes.Add(initial);
        doc.ExecuteCmd(new LoadProjectNotification(p));
        doc.EnableUtvRecovery = doc.BackgroundUtvRecovery = true;
        void Edit(UCommand command) {
            doc.StartUndoGroup();
            doc.ExecuteCmd(command);
            doc.EndUndoGroup();
        }
        try {
            Edit(new ChangeNoteLyricCommand(part, initial, "la"));
            string path = Preferences.Default.RecoveryPath;
            Edit(new RemoveNoteCommand(part, initial));
            Edit(new AddNoteCommand(part, initial));
            Assert.True(UtvProject.HasCurrentRecovery(p));
            using (var db = new UtvProject.Database(path, 1))
                Assert.Equal("1", db.Read("SELECT count(*) FROM recovery"));
            Edit(new ChangeNoteLyricCommand(part, initial, "ma"));
            Assert.True(UtvProject.HasCurrentRecovery(p));
            using (var db = new UtvProject.Database(path, 2)) {
                Assert.Equal("2", db.Read("SELECT count(*) FROM recovery"));
                db.Run("PRAGMA user_version=1");
            }
            var copy = UtvProject.OpenCopy(path);
            var restored = Assert.IsType<UVoicePart>(Assert.Single(copy.parts));
            var same = Assert.Single(restored.notes);
            Assert.Equal("ma", same.lyric);
            doc.EnableUtvRecovery = false;
            doc.ExecuteCmd(new LoadProjectNotification(copy));
            doc.Undo();
            Assert.Equal("la", same.lyric);
            doc.Undo();
            Assert.Empty(restored.notes);
            doc.Undo();
            Assert.Same(same, Assert.Single(restored.notes));
        } finally {
            UtvProject.CloseRecovery(p);
            (doc.EnableUtvRecovery, doc.BackgroundUtvRecovery) = prior;
        }
    }

    [Fact]
    public void RecoveryRejectsMissingExtraOrReusedImagesBeforeChangingTheDocument() {
        var p = Project();
        var part = new UVoicePart { trackNo = 0, Duration = 1920 };
        var old = p.CreateNote(60, 120, 120);
        part.notes.Add(old);
        p.parts.Add(part);
        var history = new UtvHistory();
        var owner = history.PartId(part);
        var existing = history.NoteId(old);
        var image = new UtvHistory.DetachedNote(owner, Guid.NewGuid(), "invalid");
        var value = new UtvHistory.Value(360, 62, "hi");
        void Reject(Guid id, params UtvHistory.DetachedNote[] supplied) {
            var add = new UtvHistory.Change(id, value, value, 120, 120);
            var step = new UtvHistory.Step(owner, 1920, 1920, [add], Insert: true);
            var edit = new UtvHistory.RecoveryEdit("bad", [step], Added: supplied);
            Assert.Throws<InvalidDataException>(() => history.Recover(p, JsonSerializer.Serialize(edit)));
            Assert.Empty(history.Groups);
            Assert.Same(old, Assert.Single(part.notes));
        }
        Reject(image.Id);
        Reject(image.Id, image, image);
        Reject(image.Id, image with { Part = Guid.NewGuid() });
        Reject(existing, image with { Id = existing });
    }
}
