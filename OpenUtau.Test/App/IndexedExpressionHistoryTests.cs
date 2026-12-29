using System;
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
    public void ExpressionUndoRestoresExactSparseValuesWithoutWaitingForPhonemization() {
        var project = Ustx.Create();
        var track = project.tracks[0];
        var part = new UVoicePart { trackNo = 0, Duration = 1920 };
        project.parts.Add(part);
        var note = project.CreateNote(62, 0, 480);
        part.notes.Add(note);
        var velocity = project.expressions[Ustx.VEL];
        note.phonemeExpressions.Add(new UExpression(velocity) { index = 3, value = 136 });
        note.phonemeExpressions.Add(new UExpression("uvfuture") { index = 7, value = 765 });
        void Original() {
            Assert.Equal(2, note.phonemeExpressions.Count);
            Assert.Equal(765, note.phonemeExpressions.Single(e => e.index == 7).value);
            Assert.Equal(136, note.phonemeExpressions.Single(e => e.index == 3).value);
        }
        foreach (UCommand command in new UCommand[] {
            new SetNoteExpressionCommand(project, track, part, note, Ustx.VEL, [84]),
            new SetNotesSameExpressionCommand(project, track, part, [note], Ustx.VEL, 77),
        }) {
            command.Execute();
            Assert.Equal(0, note.phonemeExpressions.Single(e => e.abbr == Ustx.VEL).index);
            command.Unexecute();
            Original();
        }
        var phone = new UPhoneme { Parent = note, index = 3 };
        var clear = new SetPhonemeExpressionCommand(project, track, part, phone, Ustx.VEL, null);
        clear.Execute();
        Assert.Equal("uvfuture", Assert.Single(note.phonemeExpressions).abbr);
        clear.Unexecute();
        Original();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(0, null, 0)]
    [InlineData(6, null, 0)]
    [InlineData(0, 0, 120)]
    public void IndexedExpressionsSurviveResetVoiceControlsRecoveryAndMissingSinger(int rewind, int? legacyIndex = 0, int tension = 0) {
        if (!OperatingSystem.IsWindows()) return;
        using var dispatcher = TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var folder = Directory.CreateTempSubdirectory("utv-parameters-");
        var doc = DocManager.Inst;
        var previous = doc.Project;
        var singer = new UTVSinger(UTVSinger.Save(folder.FullName, Guid.NewGuid().ToString(), "test", "", Pixel(), Pixel(),
            [new ExtractedVoice("Soft", Parameter(1))], false));
        SingerManager.Inst.Singers.Add(singer.Id, singer);
        try {
            var source = Ustx.Create();
            var track = source.tracks[0];
            track.Singer = singer;
            track.RendererSettings.Validate(track);
            var voice = new UVoicePart { trackNo = 0, Duration = 1920 };
            var first = source.CreateNote(60, 0, 300);
            first.phonemeExpressions.Add(new UExpression("uvt") { index = legacyIndex, value = tension });
            first.phonemeExpressions.Add(new UExpression(UTVControls.ByName["uvt"]) { index = 3, value = 28 });
            first.phonemeExpressions.Add(new UExpression("uvfuture") { index = 7, value = 888 });
            first.phonemeExpressions.Add(new UExpression(source.expressions[Ustx.VEL]) { index = 4, value = 88 });
            voice.notes.Add(first);
            voice.notes.Add(source.CreateNote(60, 300, 60));
            source.parts.Add(voice);
            string path = UtvProject.CreateCopy(Path.Combine(folder.FullName, "project"), source);
            Formats.LoadProject([path]);
            var p = doc.Project;
            UVoicePart Part() => Assert.IsType<UVoicePart>(Assert.Single(doc.Project.parts));
            UNote First() => Part().notes.First();
            void Edit(UCommand command) {
                doc.StartUndoGroup("expression", true);
                doc.ExecuteCmd(command);
                doc.EndUndoGroup();
            }
            track = p.tracks[0];
            Edit(new SetNoteExpressionCommand(p, track, Part(), First(), "uvt", [17]));
            var tail = Part().notes.Last();
            tail.Extends = First();
            Edit(new SetPhonemeExpressionCommand(p, track, Part(), new UPhoneme { Parent = tail, index = 4 }, Ustx.VEL, 114));
            Edit(new SetNotesSameExpressionCommand(p, track, Part(), Part().notes, Ustx.VEL, 120));
            Edit(new ResetExpressionsCommand(Part(), First()));
            Edit(new SetNoteExpressionCommand(p, track, Part(), First(), "uvt", [33]));
            Edit(new SetNoteExpressionCommand(p, track, Part(), First(), Ustx.VEL, [77]));
            Assert.Equal((6, 0, 0), doc.GetUtvCopyCounts());
            var history = doc.CaptureUtvHistory(p, doc.CopyHistory);
            Assert.Equal(26, history.Version);
            var recovered = UtvProject.OpenCopy(path);
            var replay = UtvHistory.For(recovered)!;
            foreach (var gesture in history.Groups)
                replay.Recover(recovered, JsonSerializer.Serialize(new UtvHistory.RecoveryEdit(gesture.Name, gesture.Steps)));
            var recoveredFirst = Assert.IsType<UVoicePart>(Assert.Single(recovered.parts)).notes.First();
            Assert.Equal(33, UTVControls.Read(recoveredFirst, "uvt"));
            Assert.Equal(77, recoveredFirst.phonemeExpressions.Single(e => e.abbr == Ustx.VEL).value);

            for (int i = 0; i < rewind; ++i) doc.Undo();
            UtvProject.SaveExisting(path, p);
            SingerManager.Inst.Singers.Remove(singer.Id);
            Formats.LoadProject([path]);
            Assert.Equal((6 - rewind, rewind, 0), doc.GetUtvCopyCounts());
            for (int i = rewind; i < 6; ++i) doc.Undo();
            Assert.Equal(4, First().phonemeExpressions.Count);
            Assert.Equal(888, First().phonemeExpressions.Single(e => e.index == 7).value);
            Assert.Equal(tension, UTVControls.Read(First(), "uvt"));
            Assert.Equal(legacyIndex, First().phonemeExpressions.Single(e => e.abbr == "uvt" && e.index != 3).index);
            Assert.Equal(28, First().phonemeExpressions.Single(e => e.index == 3).value);
            Assert.Equal(88, First().phonemeExpressions.Single(e => e.index == 4).value);
            Assert.Empty(Part().notes.Last().phonemeExpressions);
            doc.Redo();
            doc.Redo();
            Assert.Equal(17, UTVControls.Read(First(), "uvt"));
            Assert.Equal(114, First().phonemeExpressions.Single(e => e.index == 4).value);
            doc.Redo();
            Assert.All(Part().notes, n => Assert.Equal(120, n.phonemeExpressions.Single(e => e.abbr == Ustx.VEL).value));
            doc.Redo();
            Assert.Empty(First().phonemeExpressions);
            doc.Redo();
            doc.Redo();
            Assert.Equal(33, UTVControls.Read(First(), "uvt"));
            Assert.Equal(77, First().phonemeExpressions.Single(e => e.abbr == Ustx.VEL).value);
            UtvProject.SaveExisting(path, doc.Project);
            Formats.LoadProject([path]);
            Assert.Equal((6, 0, 0), doc.GetUtvCopyCounts());
        } finally {
            doc.ExecuteCmd(new LoadProjectNotification(previous));
            SingerManager.Inst.Singers.Remove(singer.Id);
            folder.Delete(true);
        }
    }
}
