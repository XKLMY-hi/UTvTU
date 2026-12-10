using System;
using System.IO;
using System.Linq;
using OpenUtau.Core.Format;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.Format {
    public class UtvProjectTests {
        [Fact]
        public void ReopenRestoresTheGestureCursorAndSameTickNoteIdentity() {
            if (!OperatingSystem.IsWindows()) return;
            var folder = Directory.CreateTempSubdirectory("utv-gesture-");
            var manager = DocManager.Inst;
            var previous = manager.Project;
            try {
                var fixture = Path.Combine(AppContext.BaseDirectory, "Files", "Format", "upstream-v0.10.ustxp");
                var source = Formats.ReadProject(new[] { fixture })!;
                source.parts.RemoveAll(part => part is UWavePart);
                var initial = source.parts.OfType<UVoicePart>().First();
                var twin = initial.notes.First().Clone();
                twin.lyric = "twin";
                initial.notes.Add(twin);
                string first = UtvProject.CreateCopy(Path.Combine(folder.FullName,"first"),source);
                Formats.LoadProject(new[] {first});
                var p = manager.Project;
                var part = p.parts.OfType<UVoicePart>().First();
                var note = part.notes.First(n => n.position == twin.position && n.lyric != "twin");
                var firstLyric = note.lyric;
                int firstLength = part.Duration;
                int pitch = note.tone;
                manager.StartUndoGroup();
                manager.ExecuteCmd(new ChangeNoteLyricCommand(part,note,"alpha"));
                manager.EndUndoGroup();
                manager.StartUndoGroup();
                manager.ExecuteCmd(new MoveNoteCommand(part,note,firstLength + 480,3));
                manager.ExecuteCmd(new ChangeNoteLyricCommand(part,note,"beta"));
                manager.EndUndoGroup();
                int extended = part.Duration;
                Assert.True(extended > firstLength);
                manager.StartUndoGroup();
                manager.ExecuteCmd(new ChangeNoteLyricCommand(part,note,"gamma"));
                manager.EndUndoGroup();
                manager.Undo();
                manager.Undo();
                string middle = UtvProject.CreateCopy(Path.Combine(folder.FullName,"middle"),p);
                Formats.LoadProject(new[] {first});
                Formats.LoadProject(new[] {middle});
                part = manager.Project.parts.OfType<UVoicePart>().First();
                note = part.notes.Single(n => n.lyric == "alpha");
                Assert.Equal(twin.position,note.position);
                manager.Redo();
                Assert.Equal("beta",note.lyric);
                Assert.Equal(extended,part.Duration);
                manager.Redo();
                Assert.Equal("gamma",note.lyric);
                manager.Undo();
                manager.Undo();
                Assert.Equal(("alpha",twin.position,pitch,firstLength),(note.lyric,note.position,note.tone,part.Duration));
                Assert.Single(part.notes.Where(n => n.position == note.position && n.lyric == "twin"));
                manager.Undo();
                Assert.Equal(firstLyric,note.lyric);
                manager.StartUndoGroup();
                manager.ExecuteCmd(new ChangeNoteLyricCommand(part,note,"branch"));
                manager.EndUndoGroup();
                manager.Redo();
                Assert.Equal("branch",note.lyric);
                Assert.False(manager.GetRedoState(out _));
                string branch = UtvProject.CreateCopy(Path.Combine(folder.FullName,"branch"),manager.Project);
                Formats.LoadProject(new[] {branch});
                Assert.False(manager.GetRedoState(out _));
                manager.Undo();
                part = manager.Project.parts.OfType<UVoicePart>().First();
                note = part.notes.Single(n => n.lyric == firstLyric && n.position == twin.position);
                manager.StartUndoGroup();
                manager.ExecuteCmd(new ResizeNoteCommand(part,note,10));
                manager.EndUndoGroup();
                var unsupported = Path.Combine(folder.FullName,"unsupported");
                Assert.Throws<NotSupportedException>(() => UtvProject.CreateCopy(unsupported,manager.Project));
                Assert.False(Directory.Exists(unsupported));
            } finally {
                if (previous != null) manager.ExecuteCmd(new LoadProjectNotification(previous));
                folder.Delete(true);
            }
        }

        [Fact]
        public void DesktopCopyReopensThroughTheProjectDispatcher() {
            if (!OperatingSystem.IsWindows()) return;
            var folder = Directory.CreateTempSubdirectory("utv-desktop-test-");
            try {
                var fixture = Path.Combine(AppContext.BaseDirectory, "Files", "Format", "upstream-v0.10.ustxp");
                var source = File.ReadAllBytes(fixture);
                var p = Formats.ReadProject(new[] { fixture })!;
                var path = Path.Combine(folder.FullName, "Song.utv");
                Assert.Throws<NotSupportedException>(() => UtvProject.CreateCopy(path, p));
                p.parts.RemoveAll(part => part is UWavePart);
                var file = UtvProject.CreateCopy(path, p);
                var result = Formats.ReadProject(new[] { file })!;
                Assert.Equal(p.name, result.name);
                Assert.Equal(p.tracks.Select(t => t.TrackName), result.tracks.Select(t => t.TrackName));
                Assert.Equal(p.parts.OfType<UVoicePart>().SelectMany(part => part.notes).Select(n => (n.tone, n.position, n.duration, n.lyric)),
                    result.parts.OfType<UVoicePart>().SelectMany(part => part.notes).Select(n => (n.tone, n.position, n.duration, n.lyric)));
                Assert.Equal(p.tracks[0].Volume, result.tracks[0].Volume);
                Assert.Equal(string.Empty, result.FilePath);
                Assert.False(result.Saved);
                Assert.Equal(fixture, p.FilePath);
                Assert.Equal(source, File.ReadAllBytes(fixture));
                var original = File.ReadAllBytes(file);
                Assert.Throws<IOException>(() => UtvProject.CreateCopy(path, p));
                Assert.Equal(original, File.ReadAllBytes(file));
                p.parts.Add(new UWavePart());
                var other = Path.Combine(folder.FullName, "Audio");
                Assert.Throws<NotSupportedException>(() => UtvProject.CreateCopy(other, p));
                Assert.False(Directory.Exists(other));
            } finally {
                folder.Delete(true);
            }
        }
    }
}
