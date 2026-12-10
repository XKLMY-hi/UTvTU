using System;
using System.IO;
using System.Linq;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.Format {
    public class UtvProjectTests {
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
