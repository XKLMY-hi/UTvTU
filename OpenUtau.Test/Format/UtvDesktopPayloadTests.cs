using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Format;

[Collection("UtvDesktop")]
public class UtvDesktopPayloadTests {
    const string Key = "utvtu_desktop_v2";

    [Fact]
    public void NativeVoicesDoNotKeepASecondCopyOfTheYamlTree() {
        if (!OperatingSystem.IsWindows()) return;
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var before = (doc.Project, doc.Recovered, doc.EnableUtvRecovery, doc.playPosTick);
        var dir = Directory.CreateTempSubdirectory("utv-known-");
        try {
            doc.EnableUtvRecovery = false;
            var project = Ustx.Create();
            var voice = new UVoicePart { trackNo = 0, Duration = 1920 };
            for (int i = 0; i < 8; ++i) voice.notes.Add(project.CreateNote(60, 120 * i, 100));
            voice.notes.First().PhonemizerOverride = "test-phonemizer";
            project.parts.Add(voice);
            string path = UtvProject.CreateCopy(Path.Combine(dir.FullName, "Native"), project);
            Formats.LoadProject([path]);
            var copy = doc.Project;
            Assert.False(UstxYaml.HasAnyUnknown(copy));
            var note = copy.parts.OfType<UVoicePart>().Single().notes.First();
            Assert.Equal("test-phonemizer", note.PhonemizerOverride);
            Assert.NotNull(note.pitch);
            Assert.NotNull(note.vibrato);
            note.PhonemizerOverride = null;
            // Force a real extension merge while removing a nullable model field.
            note.Unknown = new UnknownYaml();
            note.Unknown.Add("future_note", UstxYaml.ParseTree("tag: preserved"));
            var saved = UtvProject.CreateCopy(Path.Combine(dir.FullName, "Cleared"), copy);
            var again = UtvProject.OpenCopy(saved);
            var restored = again.parts.OfType<UVoicePart>().Single().notes.First();
            Assert.Null(restored.PhonemizerOverride);
            Assert.Equal("future_note", Assert.Single(restored.Unknown!.Entries).Key);
            Assert.Contains("preserved", NativeData(saved));
        } finally {
            doc.ExecuteCmd(new LoadProjectNotification(before.Project));
            doc.ExecuteCmd(new SetPlayPosTickNotification(before.playPosTick));
            doc.EnableUtvRecovery = before.EnableUtvRecovery;
            doc.Recovered = before.Recovered;
            dir.Delete(true);
        }
    }

    [Fact]
    public void NativeReaderOnlyBuildsTheTreeForUnmatchedKeysOrNoteIdentityChecks() {
        var project = Ustx.Create();
        var voice = new UVoicePart { trackNo = 0, Duration = 1920 };
        voice.notes.Add(project.CreateNote(60, 0, 120));
        project.parts.Add(voice);
        string plain;
        try {
            project.BeforeSave();
            plain = ProjectYaml.Encode(project);
        } finally { project.AfterSave(); }

        var fast = ProjectYaml.DecodeDesktop(plain, "test.utv", false);
        Assert.Null(fast.Tree);
        Assert.Single(Assert.Single(fast.Project.voiceParts!).notes);
        Assert.NotNull(ProjectYaml.DecodeDesktop(plain, "test.utv", true).Tree);
        Assert.NotNull(ProjectYaml.Decode(plain, "input.ustx").Tree);

        // An extension present only on a note, with no project-level marker.
        string extended = plain.Replace("lyric: ", "\"future_note\": {test: [1, 2]}\n    lyric: ");
        Assert.NotEqual(plain, extended);
        var extra = ProjectYaml.DecodeDesktop(extended, "test.utv", false);
        Assert.NotNull(extra.Tree);
        var note = Assert.Single(Assert.Single(extra.Project.voiceParts!).notes);
        Assert.Equal("future_note", Assert.Single(note.Unknown!.Entries).Key);
        Assert.Contains("future_note", ProjectYaml.Encode(extra.Project));

        var legacy = ProjectYaml.DecodeDesktop("'ustxp_version': '1.0'\n" + plain, "test.utv", false);
        Assert.NotNull(legacy.Tree);
        Assert.False(UstxYaml.HasAnyUnknown(legacy.Project));
        Assert.Throws<MessageCustomizableException>(() =>
            ProjectYaml.DecodeDesktop("name: duplicate\n" + plain, "test.utv", false));
        Assert.Null(ProjectYaml.DecodeDesktop(plain, "test.utv", false).Tree);
    }

    [Fact]
    public void KnownKeysRespectAliasesOmissionAndIgnoredRuntimeFields() {
        foreach (var key in new[] { "ustx_version", "voice_parts", "wave_parts", "album", "exact_voice_lengths", "sections" })
            Assert.True(UstxYaml.IsKnownKey(typeof(UProject), key), key);
        foreach (var key in new[] { "singer", "phonemizer", "mix_fx", "effect_rack", "expression_graph" })
            Assert.True(UstxYaml.IsKnownKey(typeof(UTrack), key), key);
        foreach (var key in new[] { "pitch", "vibrato", "phonemizer", "phoneme_expressions" })
            Assert.True(UstxYaml.IsKnownKey(typeof(UNote), key), key);
        foreach (var key in new[] { "instrument", "audio" })
            Assert.True(UstxYaml.IsKnownKey(typeof(UWavePart), key), key);
        Assert.False(UstxYaml.IsKnownKey(typeof(UNote), "phonemizer_override"));
        Assert.False(UstxYaml.IsKnownKey(typeof(UNote), "adjusted_tone"));
        Assert.False(UstxYaml.IsKnownKey(typeof(UProject), "parts"));
        Assert.False(UstxYaml.IsKnownKey(typeof(UTrack), "future_track"));
        Assert.False(UstxYaml.IsKnownKey(typeof(UVoicePart), "future_parameters"));
    }

    static void Rewrite(string path, Action<JsonObject> change) {
        using var db = new UtvProject.Database(path, 2);
        var body = JsonNode.Parse(db.Read("SELECT body FROM revision"))!.AsObject();
        change(body);
        db.Run("UPDATE revision SET body=?1", body.ToJsonString());
    }

    internal static void WritePreviousFormat(string path, bool firstGeneration = false) {
        Rewrite(path, body => {
            var ext = body[Key]!.AsObject();
            ext.Remove("payload_version");
            ext["yaml"] = "ustxp_version: \"1.0\"\n" + (string)ext["yaml"]! + "\nfuture_payload: { name: keep }\n";
            if (firstGeneration) {
                ext.Remove("history");
                body.Remove(Key);
                body["utvtu_desktop_v1"] = ext;
            }
        });
    }

    static string NativeData(string path) {
        using var db = new UtvProject.Database(path, 1);
        var ext = JsonNode.Parse(db.Read("SELECT body FROM revision"))![Key]!;
        Assert.Equal(1, (int)ext["payload_version"]!);
        string yaml = (string)ext["yaml"]!;
        Assert.DoesNotContain("ustxp_version:", yaml);
        Assert.DoesNotContain("exact_voice_lengths:", yaml);
        return yaml;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LegacySnapshotsStayReadableAndOnlyUpgradeOnExplicitWrite(bool firstGeneration) {
        if (!OperatingSystem.IsWindows()) return;
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var folder = Directory.CreateTempSubdirectory("utv-payload-");
        var doc = DocManager.Inst;
        var previous = doc.Project;
        try {
            var p = OpenUtau.Core.Format.Ustx.Create();
            var part = new UVoicePart { trackNo = 0, Duration = 120 };
            var note = p.CreateNote(62, 0, 120);
            note.lyric = "da";
            part.notes.Add(note);
            p.parts.Add(part);
            var path = UtvProject.CreateCopy(Path.Combine(folder.FullName, "before"), p);
            NativeData(path);
            WritePreviousFormat(path, firstGeneration);
            var original = File.ReadAllBytes(path);
            Formats.LoadProject([path]);
            Assert.Equal(original, File.ReadAllBytes(path));
            var loaded = doc.Project;
            Assert.DoesNotContain("ustxp_version:", ProjectYaml.Encode(loaded));
            var voice = Assert.IsType<UVoicePart>(Assert.Single(loaded.parts));
            Assert.Equal(120, voice.Duration);
            doc.StartUndoGroup();
            doc.ExecuteCmd(new ChangeNoteLyricCommand(voice, Assert.Single(voice.notes), "ma"));
            doc.EndUndoGroup();
            string target = firstGeneration ? Path.Combine(folder.FullName, "copy.utv") : path;
            string suggestion = UtvProject.SuggestUpgradeCopy(loaded, path)!;
            Assert.NotNull(suggestion);
            Assert.Null(UtvProject.SuggestUpgradeCopy(loaded, suggestion));
            File.WriteAllText(suggestion + "-journal", "pending");
            Assert.NotEqual(suggestion, UtvProject.SuggestUpgradeCopy(loaded, path));
            File.Delete(suggestion + "-journal");
            if (firstGeneration) UtvProject.SaveAs(target, loaded, false, false);
            else {
                Assert.Throws<IOException>(() => UtvProject.SaveExisting(target, loaded, () => throw new IOException("interrupted")));
                Assert.Equal(suggestion, UtvProject.SuggestUpgradeCopy(loaded, path));
                UtvProject.SaveExisting(target, loaded);
            }
            Assert.Null(UtvProject.SuggestUpgradeCopy(loaded, path));
            Assert.Contains("future_payload", NativeData(target));
            if (firstGeneration) Assert.Equal(original, File.ReadAllBytes(path));
            Formats.LoadProject([target]);
            voice = Assert.IsType<UVoicePart>(Assert.Single(doc.Project.parts));
            Assert.Equal(120, voice.Duration);
            Assert.Equal("ma", Assert.Single(voice.notes).lyric);
            doc.Undo();
            Assert.Equal("da", Assert.Single(voice.notes).lyric);
        } finally {
            doc.ExecuteCmd(new LoadProjectNotification(previous));
            folder.Delete(true);
        }
    }

    [Fact]
    public void UstxImportIsNeverPromotedToPlusAndMigrationKeepsTheHeaderInProvenanceOnly() {
        if (!OperatingSystem.IsWindows()) return;
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var folder = Directory.CreateTempSubdirectory("utv-headers-");
        try {
            string path = Path.Combine(folder.FullName, "input.ustx");
            string source = ProjectYaml.Encode(OpenUtau.Core.Format.Ustx.Create());
            File.WriteAllText(path, source);
            var imported = Formats.ReadProject([path])!;
            Assert.DoesNotContain("ustxp_version:", ProjectYaml.Encode(imported));
            NativeData(UtvProject.CreateCopy(Path.Combine(folder.FullName, "converted"), imported));
            Assert.Equal(source, File.ReadAllText(path));
            string plus = Path.ChangeExtension(path, ".ustxp");
            File.WriteAllText(plus, "ustxp_version: \"1.0\"\n" + source);
            var final = UtvProject.ConvertUstxpFile(plus, Path.ChangeExtension(path, ".utv"), out _);
            NativeData(final);
            Assert.DoesNotContain("ustxp_version:", ProjectYaml.Encode(UtvProject.OpenCopy(final)));
            using var db = new UtvProject.Database(final, 1);
            var migration = JsonNode.Parse(db.Read("SELECT body FROM revision"))![Key]!["migration"]!;
            Assert.Equal("1.0", (string)migration["ustxp_version"]!);
            Assert.Equal(File.ReadAllBytes(plus), Convert.FromBase64String((string)migration["original_base64"]!));
        } finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("future")]
    [InlineData("mixed")]
    [InlineData("legacy-future")]
    [InlineData("mixed-null")]
    [InlineData("legacy-sequence")]
    public void MissingFutureAndConflictingPayloadVersionsFailBeforeEditing(string mode) {
        if (!OperatingSystem.IsWindows()) return;
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var folder = Directory.CreateTempSubdirectory("utv-payload-version-");
        try {
            var file = UtvProject.CreateCopy(Path.Combine(folder.FullName, "payload"), OpenUtau.Core.Format.Ustx.Create());
            Rewrite(file, body => {
                var ext = body[Key]!.AsObject();
                if (mode == "future") ext["payload_version"] = 999;
                if (mode is "missing" or "legacy-future" or "legacy-sequence") ext.Remove("payload_version");
                if (mode == "mixed-null") ext["yaml"] = "ustxp_version: null\n" + (string)ext["yaml"]!;
                if (mode == "legacy-sequence") ext["yaml"] = "ustxp_version: [1.0]\n" + (string)ext["yaml"]!;
                if (mode is "mixed" or "legacy-future")
                    ext["yaml"] = $"ustxp_version: \"{(mode == "mixed" ? "1.0" : "99.0")}\"\n" + (string)ext["yaml"]!;
            });
            Assert.Throws<InvalidDataException>(() => UtvProject.OpenCopy(file));
        } finally { folder.Delete(true); }
    }
}
