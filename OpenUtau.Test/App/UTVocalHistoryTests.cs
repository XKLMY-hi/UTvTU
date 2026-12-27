using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.UTVocal;
using Xunit;

namespace OpenUtau.Test.App;

public partial class UTVocalTests {
    [Fact]
    public void CopiedNotesRetainOpaqueFieldsWithoutSharingTheirKeyMap() {
        var note = Ustx.Create().CreateNote(60, 0, 480);
        note.Unknown = new UnknownYaml();
        var opaque = new YamlDotNet.RepresentationModel.YamlScalarNode("future");
        note.Unknown.Add("voice_detail", opaque);
        var copy = note.Clone();
        Assert.NotSame(note.Unknown, copy.Unknown);
        Assert.True(copy.Unknown.TryGet("voice_detail", out var value));
        Assert.Same(opaque, value);
        copy.Unknown.Add("voice_detail", new YamlDotNet.RepresentationModel.YamlScalarNode("edited"));
        Assert.True(note.Unknown.TryGet("voice_detail", out value));
        Assert.Same(opaque, value);
    }

    [Theory]
    [InlineData("uvunknown", "null")]
    [InlineData("uvc", "32")]
    [InlineData("uvl", "0.25")]
    [InlineData("uvs", "-1")]
    [InlineData("uvt", "101")]
    [InlineData("uvt", "1e100")]
    public void HistoryRejectsUnknownOrInvalidVocalTargets(string key, string value) {
        var target = new UtvHistory.ParameterTarget(UtvHistory.ParameterKind.Vocal, Guid.NewGuid(), key, Guid.NewGuid());
        Assert.Throws<InvalidDataException>(() => target.Validate(value));
    }

    [Fact]
    public void NativeVocalEditsAndGeneratedPitchCanUndoAndRedoWithoutBankAfterSave() {
        if (!OperatingSystem.IsWindows()) return;
        using var dispatcher = TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var directory = Directory.CreateTempSubdirectory("utv-vocal-history-");
        var manager = DocManager.Inst;
        var previous = manager.Project;
        var singer = new UTVSinger(UTVSinger.Save(directory.FullName, Guid.NewGuid().ToString(), "sample", "", Pixel(), Pixel(),
            [new ExtractedVoice("Soft", Parameter(1)), new ExtractedVoice("Cute", Parameter(2))], false));
        SingerManager.Inst.Singers.Add(singer.Id, singer);
        try {
            var source = Ustx.Create();
            var track = source.tracks[0];
            track.Singer = singer;
            track.RendererSettings.Validate(track);
            var part = new UVoicePart { trackNo = 0, Duration = 1920 };
            source.parts.Add(part);
            var note = source.CreateNote(60, 0, 480);
            note.phonemeExpressions.Add(new UExpression("uvfuture") { index = 0, value = 777 });
            note.phonemeExpressions.Add(new UExpression(UTVControls.ByName["uvt"]) { index = 0, value = 0 });
            note.phonemeExpressions.Add(new UExpression(UTVControls.ByName["uvt"]) { index = 1, value = 9 });
            part.notes.Add(note);
            part.notes.Add(source.CreateNote(64, 480, 480));
            string path = UtvProject.CreateCopy(Path.Combine(directory.FullName, "song"), source);
            Formats.LoadProject([path]);
            UVoicePart Part() => manager.Project.parts.OfType<UVoicePart>().Single();
            void Reload() {
                UtvProject.SaveExisting(path, manager.Project);
                Formats.LoadProject([path]);
                var first = Part().notes.First().Clone();
                Assert.Equal(777, Assert.Single(first.phonemeExpressions, e => e.abbr == "uvfuture").value);
                Assert.Equal(9, Assert.Single(first.phonemeExpressions, e => e.abbr == "uvt" && e.index == 1).value);
            }
            void CheckValues() {
                Assert.All(Part().notes, n => Assert.Equal(45, UTVControls.From(n).Tension));
                Assert.Equal(1, UTVControls.From(Part().notes.First()).Voice);
                Assert.Equal(5, UTVControls.From(Part().notes.Last()).Style);
            }
            int Pitch() => Part().curves.FirstOrDefault(c => c.abbr == Ustx.PITD)?.Sample(120) ?? 0;
            var p = manager.Project;
            manager.StartUndoGroup();
            foreach (int value in new[] { 10, 45 })
                manager.ExecuteCmd(new SetNotesSameExpressionCommand(p, p.tracks[0], Part(), Part().notes, "uvt", value));
            manager.ExecuteCmd(new SetNoteExpressionCommand(p, p.tracks[0], Part(), Part().notes.First(), "uvc", [1]));
            manager.ExecuteCmd(new SetNoteExpressionCommand(p, p.tracks[0], Part(), Part().notes.Last(), "uvs", [5]));
            manager.EndUndoGroup();
            var pitch = FillVocalPitch.BuildCommand(p, Part(), new SortedDictionary<int, int> { [120] = 33 }, out int count);
            Assert.Equal(1, count);
            manager.StartUndoGroup();
            manager.ExecuteCmd(pitch);
            manager.EndUndoGroup();
            Reload();
            CheckValues();
            Assert.Equal(33, Pitch());
            var history = UtvHistory.For(manager.Project);
            var doc = history.Capture(manager.Project, history.Groups, history.Cursor);
            Assert.Equal(14, doc.Version);
            Assert.Equal(2, doc.Groups.Length);
            Assert.Equal(3, doc.Groups[0].Steps.Length);
            SingerManager.Inst.Singers.Remove(singer.Id);
            Reload();
            Assert.False(manager.Project.tracks[0].Singer.Found);
            manager.Undo();
            Assert.Equal(0, Pitch());
            CheckValues();
            manager.Undo();
            Assert.Equal(0, UTVControls.Read(Part().notes.First(), "uvt"));
            Assert.Null(UTVControls.Read(Part().notes.Last(), "uvt"));
            Assert.Null(UTVControls.Read(Part().notes.First(), "uvc"));
            Assert.Null(UTVControls.Read(Part().notes.Last(), "uvs"));
            Reload();
            var recovered = UtvProject.OpenCopy(path);
            var recovery = UtvHistory.For(recovered);
            foreach (var gesture in doc.Groups)
                recovery.Recover(recovered, JsonSerializer.Serialize(new UtvHistory.RecoveryEdit(gesture.Name, gesture.Steps)));
            var recoveredPart = recovered.parts.OfType<UVoicePart>().Single();
            Assert.Equal(33, recoveredPart.curves.Single(c => c.abbr == Ustx.PITD).Sample(120));
            Assert.All(recoveredPart.notes, n => Assert.Equal(45, UTVControls.From(n).Tension));
            manager.Redo();
            CheckValues();
            manager.Redo();
            Assert.Equal(33, Pitch());
            SingerManager.Inst.Singers.Add(singer.Id, singer);
            Reload();
            Assert.Equal(singer.Id, manager.Project.tracks[0].Singer.Id);
            Assert.Equal(33, Pitch());
            CheckValues();
        } finally {
            manager.ExecuteCmd(new LoadProjectNotification(previous));
            SingerManager.Inst.Singers.Remove(singer.Id);
            directory.Delete(true);
        }
    }
}
