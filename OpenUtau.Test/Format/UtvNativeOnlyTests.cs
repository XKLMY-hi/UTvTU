using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using OpenUtau.App;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Format;

[Collection("UtvDesktop")]
public class UtvNativeOnlyTests {
    [Theory]
    [InlineData("mix", "mix.utv")]
    [InlineData("mix.v2", "mix.v2.utv")]
    [InlineData("mix.USTX", "mix.utv")]
    [InlineData("mix.Ust", "mix.utv")]
    [InlineData("mix.UsTxP", "mix.utv")]
    [InlineData("mix.UTV", "mix.UTV")]
    public void SavingTargetsOnlyUtv(string path, string expected) {
        Assert.Equal(expected, FilePicker.ProjectPath(path));
        Assert.Equal("*.utv", Assert.Single(FilePicker.UTV.Patterns!));
        Assert.DoesNotContain("*.ustxp", FilePicker.ProjectFiles.Patterns!);
        Assert.Contains("*.ustx", FilePicker.ProjectFiles.Patterns!);
        Assert.Contains("*.ust", FilePicker.ProjectFiles.Patterns!);
    }

    [Fact]
    public void OnlyExplicitMigrationReadsLegacyAndArchivesExactInputWithoutOverwriting() {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true, installScheduler:false);
        var folder = Directory.CreateTempSubdirectory("native-migrate-");
        var manager = DocManager.Inst;
        var previous = manager.Project;
        try {
            var source = Path.Combine(folder.FullName, "song.UsTxP");
            var destination = Path.ChangeExtension(source, ".utv");
            var yaml = ProjectYaml.Encode(OpenUtau.Core.Format.Ustx.Create());
            File.WriteAllText(source, yaml + "\nfuture_key: preserve-me\n", new System.Text.UTF8Encoding(true));
            var bytes = File.ReadAllBytes(source);
            Assert.Throws<MessageCustomizableException>(() => Formats.ReadProject([source]));
            Assert.Throws<MessageCustomizableException>(() => UstxCompatibility.Load(source));
#pragma warning disable CS0618 // Compatibility entry points must enforce the same restrictions.
            Assert.Throws<MessageCustomizableException>(() => OpenUtau.Core.Format.Ustx.Load(source));
            Assert.Throws<InvalidDataException>(() => OpenUtau.Core.Format.Ustx.Save(source, previous));
#pragma warning restore CS0618
            Assert.Equal(bytes, File.ReadAllBytes(source));
            Assert.Throws<MessageCustomizableException>(() => Formats.RecoveryProject([source]));
            Assert.Throws<InvalidDataException>(() => UtvProject.SaveAs(source, OpenUtau.Core.Format.Ustx.Create(), false, true));
            Assert.Same(previous, manager.Project);
            var result = UtvProject.ConvertUstxpFile(source, destination, out var report);
            Assert.Equal(destination, result);
            Assert.Contains("future_key", report);
            var before = File.ReadAllBytes(result);
            Assert.Throws<IOException>(() => UtvProject.ConvertUstxpFile(source, destination, out _));
            Assert.Equal(before, File.ReadAllBytes(result));
            Formats.LoadProject([destination]);
            var project = manager.Project;
            manager.StartUndoGroup();
            manager.ExecuteCmd(TrackMixCommands.Volume(project.tracks[0], -4));
            manager.EndUndoGroup();
            var save = new SaveProjectNotification("");
            manager.ExecuteCmd(save);
            Assert.True(save.Succeeded);
            Formats.LoadProject([destination]);
            Assert.Equal(-4, manager.Project.tracks[0].Volume);
            manager.Undo();
            Assert.Equal(0, manager.Project.tracks[0].Volume);
            using var db = new UtvProject.Database(result, 1);
            var body = JsonNode.Parse(db.Read("SELECT body FROM revision"))!;
            var migration = body["utvtu_desktop_v2"]!["migration"]!;
            Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), (string?)migration["source_sha256"]);
            Assert.Equal(bytes, Convert.FromBase64String((string)migration["original_base64"]!));
            Assert.Equal(bytes, File.ReadAllBytes(source));
            Assert.False(File.Exists(source + ".bak"));
        } finally {
            manager.ExecuteCmd(new LoadProjectNotification(previous));
            folder.Delete(true);
        }
    }

    [Fact]
    public void LegacyApiOnlyExportsAnExchangeCopyWithoutTakingOwnership() {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true, installScheduler:false);
        var folder = Directory.CreateTempSubdirectory("utv-export-");
        try {
            var active = OpenUtau.Core.Format.Ustx.Create();
            string path = active.FilePath = Path.Combine(folder.FullName, "active.utv");
            var recovery = OpenUtau.Core.Util.Preferences.Default.RecoveryPath;
            active.name = "Working";
            active.tracks[0].VstSlots.Add(new OpenUtau.Core.Vst.VstPluginSlot { PluginUid = "private.uid" });
            string export = Path.Combine(folder.FullName, "copy.ustx");
#pragma warning disable CS0618
            Assert.Throws<InvalidDataException>(() => OpenUtau.Core.Format.Ustx.Save(path, active));
            OpenUtau.Core.Format.Ustx.Save(export, active);
            var exchange = OpenUtau.Core.Format.Ustx.Load(export);
#pragma warning restore CS0618
            Assert.Equal(active.name, exchange.name);
            Assert.Empty(exchange.tracks[0].VstSlots);
            Assert.DoesNotContain("private.uid", File.ReadAllText(export));
            Assert.Single(active.tracks[0].VstSlots);
            Assert.Equal(path, active.FilePath);
            Assert.False(active.Saved);
            Assert.False(File.Exists(path));
            Assert.Equal(recovery, OpenUtau.Core.Util.Preferences.Default.RecoveryPath);
        } finally { folder.Delete(true); }
    }

    [Fact]
    public void NamedCopyDoesNotAdoptTheFileOrMoveTheCursor() {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true, installScheduler:false);
        var folder = Directory.CreateTempSubdirectory("native-copy-");
        var manager = DocManager.Inst;
        var previous = manager.Project;
        try {
            manager.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Format.Ustx.Create()));
            var source = Path.Combine(folder.FullName, "source.utv");
            var target = Path.Combine(folder.FullName, "edition", "alternate.utv");
            var project = manager.Project;
            manager.ExecuteCmd(new SaveProjectNotification(source));
            var before = File.ReadAllBytes(source);
            foreach (var level in new[] { -4, -12 }) {
                manager.StartUndoGroup();
                manager.ExecuteCmd(TrackMixCommands.Volume(project.tracks[0], level));
                manager.EndUndoGroup();
            }
            manager.Undo();
            Assert.Equal(target, UtvProject.SaveCopy(target, project));
            Assert.True(File.Exists(target));
            Assert.Equal(before, File.ReadAllBytes(source));
            Assert.Equal(source, project.FilePath);
            Assert.Same(project, manager.Project);
            Assert.False(manager.ChangesSaved);
            Assert.True(manager.GetRedoState(out _));
            Assert.Throws<IOException>(() => UtvProject.SaveCopy(target, project));
            Assert.Throws<IOException>(() => UtvProject.SaveCopy(source, project));
            static string ReadId(string file) {
                using var db = new UtvProject.Database(file, 1);
                return (string)JsonNode.Parse(db.Read("SELECT body FROM revision"))!["id"]!;
            }
            Assert.NotEqual(ReadId(source), ReadId(target));
            Formats.LoadProject([target]);
            Assert.Equal(-4, manager.Project.tracks[0].Volume);
            manager.Redo();
            Assert.Equal(-12, manager.Project.tracks[0].Volume);
            manager.Undo();
            manager.Undo();
            Assert.Equal(0, manager.Project.tracks[0].Volume);
        } finally {
            manager.ExecuteCmd(new LoadProjectNotification(previous));
            folder.Delete(true);
        }
    }

    [Theory]
    [InlineData("-journal")]
    [InlineData("-wal")]
    [InlineData("-shm")]
    public void SidecarsBlockReplacingAnInterruptedProject(string suffix) {
        var folder = Directory.CreateTempSubdirectory("native-sidecar-");
        try {
            var target = Path.Combine(folder.FullName, "unfinished.utv");
            File.WriteAllText(target + suffix, "keep");
            Assert.Throws<IOException>(() => UtvProject.SaveAs(target, OpenUtau.Core.Format.Ustx.Create(), false, true));
            Assert.Throws<IOException>(() => UtvProject.SaveCopy(target, OpenUtau.Core.Format.Ustx.Create()));
            Assert.Throws<IOException>(() => UtvProject.SaveTemplate(target, OpenUtau.Core.Format.Ustx.Create(), true));
            Assert.False(File.Exists(target));
            Assert.Equal("keep", File.ReadAllText(target + suffix));
        } finally {
            folder.Delete(true);
        }
    }
}
