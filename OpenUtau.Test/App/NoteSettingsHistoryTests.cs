using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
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
    public void VibratoFadesRestoreBothEndsWhenAnEditShortenedTheOtherEnd(bool fadeIn) {
        var p = Project();
        var part = new UVoicePart();
        var note = p.CreateNote(60, 0, 480);
        part.notes.Add(note);
        note.vibrato.@in = 30;
        note.vibrato.@out = 40;
        UCommand command = fadeIn
            ? new VibratoFadeInCommand(part, note, 97)
            : new VibratoFadeOutCommand(part, note, 97);
        command.Execute();
        Assert.Equal(fadeIn ? (97f, 3f) : (3f, 97f), (note.vibrato.@in, note.vibrato.@out));
        command.Unexecute();
        Assert.Equal((30f, 40f), (note.vibrato.@in, note.vibrato.@out));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(10)]
    public void SingingNoteSettingsRoundTripAcrossMixedVibratoAndNoteMembership(int rewind) {
        if (!OperatingSystem.IsWindows()) return;
        var doc = DocManager.Inst;
        var previous = (doc.EnableUtvRecovery, doc.BackgroundUtvRecovery);
        var project = Project();
        var part = new UVoicePart { trackNo = 0, Duration = 1920 };
        var first = project.CreateNote(60, 0, 240);
        var second = project.CreateNote(62, 480, 120);
        first.vibrato = new UVibrato { length = 11, @in = 15, @out = 45, depth = 19 };
        first.phonemeOverrides.Add(new UPhonemeOverride { index = 0, preutterDelta = 2.5f, attackTimeDelta = -3.25f });
        part.notes.Add(first);
        part.notes.Add(second);
        project.parts.Add(part);
        void Edit(params UCommand[] commands) {
            doc.StartUndoGroup("tune", true);
            foreach (var cmd in commands) doc.ExecuteCmd(cmd);
            doc.EndUndoGroup();
        }
        try {
            string path = UtvProject.CreateCopy(Path.Combine(directory, "vocal"), project);
            Formats.LoadProject([path]);
            UVoicePart Part(UProject p) => Assert.IsType<UVoicePart>(Assert.Single(p.parts));
            part = Part(doc.Project);
            first = part.notes.First();
            second = part.notes.Last();
            doc.EnableUtvRecovery = doc.BackgroundUtvRecovery = true;
            Edit(new ChangeNoteTuningCommand(part, [first, second], [17, -12]));
            Edit(new ChangeNotePhonemizerCommand(part, first, "sample-phonemizer"));
            Edit(new SetVibratoCommand(part, first, new UVibrato {
                length = 40, depth = 24, period = 133.5f, @in = 20, @out = 30, volLink = 17,
            }));
            Edit(new VibratoLengthCommand(part, first, 65));
            Edit(new VibratoFadeInCommand(part, first, 90), new VibratoDepthCommand(part, first, 55),
                new VibratoPeriodCommand(part, first, 222.25f), new VibratoShiftCommand(part, first, 34),
                new VibratoVolumeLinkCommand(part, first, -23), new VibratoDriftCommand(part, first, 8));
            Edit(new ResizeNoteCommand(part, first, 120), new VibratoLengthCommand(part, first, 50));
            Edit(new ChangePhonemeAliasCommand(part, first, 1, "ka"), new PhonemeOffsetCommand(part, first, 1, 45));
            Edit(new ClearPhonemeTimingCommand(part, first));
            doc.StartUndoGroup("drag", true);
            foreach (int i in Enumerable.Range(1, 60))
                doc.ExecuteCmd(new VibratoDepthCommand(part, first, i + 55));
            doc.EndUndoGroup();
            Edit(new RemoveNoteCommand(part, first));
            Assert.Equal((10, 0, 0), doc.GetUtvCopyCounts());
            for (int i = 0; i < rewind; ++i) doc.Undo();
            var recovered = UtvProject.OpenCopy(Preferences.Default.RecoveryPath);
            Assert.Equal(10 - rewind, UtvHistory.For(recovered)!.Cursor);
            Assert.Equal(10, UtvHistory.For(recovered)!.Groups.Length);
            Assert.Equal(part.notes.Count, Part(recovered).notes.Count);
            UtvProject.SaveExisting(path, doc.Project);
            using (var db = new UtvProject.Database(path, 1)) {
                var history = JsonNode.Parse(db.Read("SELECT body FROM revision"))!["utvtu_desktop_v2"]!["history"]!;
                Assert.Equal(25, (int)history["Version"]!);
                Assert.Single(history["Groups"]![8]!["Steps"]!.AsArray());
            }
            doc.EnableUtvRecovery = false;
            Formats.LoadProject([path]);
            part = Part(doc.Project);
            Assert.Equal((10 - rewind, rewind, 0), doc.GetUtvCopyCounts());
            for (int i = rewind; i < 10; ++i) doc.Undo();
            first = part.notes.First();
            second = part.notes.Last();
            Assert.Equal((0, 0), (first.tuning, second.tuning));
            Assert.Null(first.PhonemizerOverride);
            Assert.Equal(240, first.duration);
            Assert.Equal((11f, 15f, 45f, 19f), (first.vibrato.length, first.vibrato.@in, first.vibrato.@out, first.vibrato.depth));
            var initial = Assert.Single(first.phonemeOverrides.Where(o => !o.IsEmpty));
            Assert.Equal(2.5f, initial.preutterDelta);
            Assert.Equal(-3.25f, initial.attackTimeDelta);
            for (int i = 0; i < 7; ++i) doc.Redo();
            Assert.Equal((17, -12), (first.tuning, second.tuning));
            Assert.Equal("sample-phonemizer", first.PhonemizerOverride);
            Assert.Equal(360, first.duration);
            Assert.Equal((50f, 90f, 10f, 55f), (first.vibrato.length, first.vibrato.@in, first.vibrato.@out, first.vibrato.depth));
            Assert.Equal((222.25f, 34f, 8f, -23f), (first.vibrato.period, first.vibrato.shift, first.vibrato.drift, first.vibrato.volLink));
            Assert.Equal(45, first.GetPhonemeOverride(1).offset);
            doc.Redo();
            Assert.Equal("ka", first.GetPhonemeOverride(1).phoneme);
            Assert.Null(first.GetPhonemeOverride(1).offset);
            doc.Redo();
            Assert.Equal(115f, first.vibrato.depth);
            doc.Redo();
            Assert.Same(second, Assert.Single(part.notes));
            doc.Undo();
            Assert.Same(first, part.notes.First());
            UtvProject.SaveExisting(path, doc.Project);
            Formats.LoadProject([path]);
            Assert.Equal((9, 1, 0), doc.GetUtvCopyCounts());
        } finally {
            UtvProject.CloseRecovery(doc.Project);
            (doc.EnableUtvRecovery, doc.BackgroundUtvRecovery) = previous;
        }
    }
}
