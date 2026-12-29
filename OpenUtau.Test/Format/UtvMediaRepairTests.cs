using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using NAudio.Wave;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Format;

[Collection("UtvDesktop")]
public sealed class UtvMediaRepairTests {
    internal static string Source(string root, string name, byte value) {
        string path = Path.Combine(root, name);
        using var stream = new WaveFileWriter(path, new WaveFormat(44100, 16, 1));
        var data = Enumerable.Repeat(value, 44100).ToArray();
        stream.Write(data, 0, data.Length);
        return path;
    }

    internal static UWavePart Clip(UProject project, string path, int position) {
        var wave = new UWavePart { FilePath = path, position = position, trackNo = 0 };
        wave.Load(project);
        Assert.Null(wave.WaitForSamples(CancellationToken.None));
        return wave;
    }

    [AvaloniaFact]
    public async Task OneCopyRestoresAllCutsAndHistoricalTakesWithoutTouchingTheDocument() {
        if (!OperatingSystem.IsWindows()) return;
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var manager = DocManager.Inst;
        var previous = manager.Project;
        var folder = Directory.CreateTempSubdirectory("utv-repair-");
        try {
            var original = folder.CreateSubdirectory("original").FullName;
            string a = Source(original, "a.wav", 1), b = Source(original, "b.wav", 2);
            var project = OpenUtau.Core.Format.Ustx.Create();
            Assert.Null(UtvMediaRepair.Inspect(project));
            manager.ExecuteCmd(new LoadProjectNotification(project));
            var first = Clip(project, a, 0);
            var another = Clip(project, a, 480);
            var take = Clip(project, b, 960);
            manager.StartUndoGroup();
            foreach (var clip in new[] { first, another, take }) manager.ExecuteCmd(new AddPartCommand(project, clip));
            manager.EndUndoGroup();
            manager.StartUndoGroup();
            manager.ExecuteCmd(new RemovePartCommand(project, take));
            manager.EndUndoGroup();
            string file = Path.Combine(folder.FullName, "session.utv");
            manager.ExecuteCmd(new SaveProjectNotification(file));
            Assert.True(manager.ChangesSaved);
            Assert.Empty(UtvMediaRepair.Inspect(project)!.Missing);
            string media = Path.Combine(folder.FullName, "media");
            var hidden = folder.CreateSubdirectory("lost").FullName;
            foreach (string path in Directory.GetFiles(media)) File.Move(path, Path.Combine(hidden, Path.GetFileName(path)));
            Directory.Delete(media);
            var before = File.ReadAllBytes(file);
            Formats.LoadProject([file]);
            project = manager.Project;
            Assert.All(project.parts.Cast<UWavePart>(), w => Assert.True(w.Missing));
            var inspection = UtvMediaRepair.Inspect(project)!;
            Assert.Equal(2, inspection.Missing.Count);
            Assert.Contains(inspection.Missing, item => item.Active == 2 && item.Retained == 0);
            Assert.Contains(inspection.Missing, item => item.Active == 0 && item.Retained == 1);
            var candidates = folder.CreateSubdirectory("candidates");
            var wrong = Source(candidates.FullName, "a.wav", 3);
            File.Copy(b, Path.Combine(candidates.CreateSubdirectory("nested").FullName, "b.wav"));
            var none = await inspection.RepairAsync([wrong, Path.Combine(candidates.FullName, "absent")]);
            Assert.Equal((0, 1), (none.Matched, none.Unreadable));
            Assert.False(Directory.Exists(media));
            var renamed = Path.Combine(candidates.FullName, "renamed.WAV");
            File.Copy(a, renamed);
            var result = await inspection.RepairFolderAsync(candidates.FullName);
            Assert.Equal((1, 2, 0, 0), (result.Matched, result.Active.Count, result.Conflicts, result.DecodeErrors));
            Assert.Single(Directory.GetFiles(media));
            Assert.All(result.Active, w => {
                Assert.False(w.Missing);
                Assert.NotEmpty(w.Samples);
                Assert.Equal(File.ReadAllBytes(a), File.ReadAllBytes(w.FilePath));
            });
            var remaining = UtvMediaRepair.Inspect(project)!;
            Assert.Equal(0, Assert.Single(remaining.Missing).Active);
            var restored = await remaining.RepairAsync([b, b]);
            Assert.Equal((1, 0, 0), (restored.Matched, restored.Active.Count, restored.DecodeErrors));
            Assert.Empty(UtvMediaRepair.Inspect(project)!.Missing);
            Assert.Equal(before, File.ReadAllBytes(file));
            Assert.Equal((2, 0, 0), manager.GetUtvCopyCounts());
            Assert.True(manager.ChangesSaved);
            manager.Undo();
            var back = project.parts.OfType<UWavePart>().Single(w => w.position == 960);
            Assert.False(back.Missing);
            Assert.NotEmpty(back.Samples);
            Assert.Equal(File.ReadAllBytes(b), File.ReadAllBytes(back.FilePath));
            manager.ExecuteCmd(new SaveProjectNotification(""));
            Formats.LoadProject([file]);
            Assert.Empty(UtvMediaRepair.Inspect(manager.Project)!.Missing);
            foreach (var w in manager.Project.parts.OfType<UWavePart>()) Assert.Null(w.WaitForSamples(default));
            manager.Redo();
            Assert.Equal(2, manager.Project.parts.Count);
        } finally {
            manager.ExecuteCmd(new LoadProjectNotification(previous));
            folder.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task CancellationConflictsManualRestoreAndSaveAsHaveDistinctOutcomes() {
        if (!OperatingSystem.IsWindows()) return;
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var manager = DocManager.Inst;
        var previous = manager.Project;
        var folder = Directory.CreateTempSubdirectory("utv-conflict-");
        try {
            string a = Source(folder.FullName, "take.wav", 11);
            var project = OpenUtau.Core.Format.Ustx.Create();
            project.parts.Add(Clip(project, a, 0));
            string file = UtvProject.CreateCopy(Path.Combine(folder.FullName, "one"), project);
            string stored = Assert.Single(Directory.GetFiles(Path.Combine(folder.FullName, "one", "media")));
            File.Delete(stored);
            Formats.LoadProject([file]);
            project = manager.Project;
            var inspect = UtvMediaRepair.Inspect(project)!;
            var stop = new CancellationToken(true);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inspect.RepairAsync([a], stop));
            Assert.False(File.Exists(stored));
            File.WriteAllText(stored, "unexpected");
            var result = await inspect.RepairAsync([a]);
            Assert.Equal((0, 1), (result.Matched, result.Conflicts));
            Assert.Equal("unexpected", File.ReadAllText(stored));
            File.Copy(a, stored, true);
            result = await inspect.RepairAsync([]);
            Assert.Equal(1, result.Matched);
            Assert.False(Assert.Single(result.Active).Missing);
            var copy = Path.Combine(folder.CreateSubdirectory("two").FullName, "copy.utv");
            manager.ExecuteCmd(new SaveProjectNotification(copy));
            Assert.False(inspect.IsCurrent);
            await Assert.ThrowsAsync<InvalidOperationException>(() => inspect.RepairAsync([a]));
            var newPath = Assert.IsType<UWavePart>(Assert.Single(project.parts)).FilePath;
            Assert.NotEqual(stored, newPath);
            File.Delete(newPath);
            result = await UtvMediaRepair.Inspect(project)!.RepairAsync([a]);
            Assert.Equal(1, result.Matched);
            Assert.Equal(File.ReadAllBytes(a), File.ReadAllBytes(newPath));
            Assert.Equal(File.ReadAllBytes(a), File.ReadAllBytes(stored));
        } finally {
            manager.ExecuteCmd(new LoadProjectNotification(previous));
            folder.Delete(true);
        }
    }
}
