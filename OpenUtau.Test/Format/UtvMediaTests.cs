using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using NAudio.Wave;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Format;

[Collection("UtvDesktop")]
public class UtvMediaTests {
    // An AIFF fixture exercises lossless extension-free detection on all hosts.
    // Optional diagnostic files exercise the installed MP3, Ogg and FLAC readers.
    public static IEnumerable<object[]> Inputs() {
        yield return new object[] { "generated.AIFF" };
        if (Environment.GetEnvironmentVariable("UTVTU_TEST_AUDIO_DIR") is { Length: > 0 } dir) {
            foreach (var file in Directory.EnumerateFiles(dir, "diag.*").Order())
                yield return new object[] { Path.GetFileName(file) };
        }
    }

    [Theory]
    [MemberData(nameof(Inputs))]
    public void RelocatedCopyRestoresOriginalBytesAndUndoableAudio(string name) {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true, installScheduler:false);
        var folder = Directory.CreateTempSubdirectory("native-media-");
        var manager = DocManager.Inst;
        var previous = (manager.Project, manager.EnableUtvRecovery, manager.Recovered);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try {
            manager.EnableUtvRecovery = false;
            string source = Path.Combine(folder.FullName, name);
            if (name == "generated.AIFF") {
                using var writer = new AiffFileWriter(source, new WaveFormat(44100, 16, 2));
                var bytes = new byte[44100];
                for (int i = 0; i < bytes.Length; i += 4) {
                    bytes[i+1] = (byte)(i % 57);
                    bytes[i+3] = (byte)(i % 41);
                }
                writer.Write(bytes, 0, bytes.Length);
            } else {
                File.Copy(Path.Combine(Environment.GetEnvironmentVariable("UTVTU_TEST_AUDIO_DIR")!, name), source);
            }
            byte[] original = File.ReadAllBytes(source);
            string hash = Convert.ToHexString(SHA256.HashData(original)).ToLowerInvariant();
            var project = OpenUtau.Core.Format.Ustx.Create();
            manager.ExecuteCmd(new LoadProjectNotification(project));
            var wave = new UWavePart { FilePath = source, position = 480 };
            wave.Load(project);
            Assert.Null(wave.WaitForSamples(stop.Token));
            var samples = wave.Samples;
            Assert.True(samples.Any(x => Math.Abs(x) > 0.001f));
            manager.StartUndoGroup();
            manager.ExecuteCmd(new AddPartCommand(project, wave));
            manager.EndUndoGroup();
            var save = new SaveProjectNotification(Path.Combine(folder.FullName, "song.utv"));
            manager.ExecuteCmd(save);
            Assert.True(save.Succeeded);
            Assert.Equal(original, File.ReadAllBytes(source));
            Assert.Equal(hash, Path.GetFileName(wave.FilePath));
            File.Delete(source);
            manager.Undo();
            Assert.Empty(project.parts);
            var target = Path.Combine(folder.FullName, "travel");
            UtvProject.SaveCopy(Path.Combine(target, "take.utv"), project);
            Assert.Empty(project.parts);
            string moved = Path.Combine(folder.FullName, "moved");
            Directory.Move(target, moved);
            string manifest = Path.Combine(moved, "take.utv");
            Formats.LoadProject([manifest]);
            Assert.Empty(manager.Project.parts);
            manager.Redo();
            AssertClip();
            var update = new SaveProjectNotification("");
            manager.ExecuteCmd(update);
            Assert.True(update.Succeeded);
            Formats.LoadProject([manifest]);
            AssertClip();
            manager.Undo();
            Assert.Empty(manager.Project.parts);

            void AssertClip() {
                var restored = Assert.IsType<UWavePart>(Assert.Single(manager.Project.parts));
                Assert.Equal(name, restored.name);
                Assert.Equal(Path.Combine(moved, "media", hash), restored.FilePath);
                Assert.Equal(original, File.ReadAllBytes(restored.FilePath));
                Assert.Null(restored.WaitForSamples(stop.Token));
                Assert.False(restored.Missing);
                Assert.True(samples.AsSpan().SequenceEqual(restored.Samples));
            }
        } finally {
            manager.ExecuteCmd(new LoadProjectNotification(previous.Project));
            manager.EnableUtvRecovery = previous.EnableUtvRecovery;
            manager.Recovered = previous.Recovered;
            folder.Delete(true);
        }
    }
}
