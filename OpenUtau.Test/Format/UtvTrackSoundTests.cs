#nullable enable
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
public class UtvTrackSoundTests : IDisposable {
    readonly DocManagerTestSetup.ScopedDispatcher dispatcher =
        DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
    static DocManager Doc => DocManager.Inst;
    static UProject Project => Doc.Project;
    readonly UProject initial = Project;
    readonly bool recovered = Doc.Recovered;
    readonly bool recovery = Doc.EnableUtvRecovery;
    readonly int playPosition = Doc.playPosTick;
    readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("utv-sound-");
    static readonly UTrackSound Instrument = UTrackSound.Instrument("test:sound", "Keys", "AQID");
    static UVoicePart Score => Assert.IsType<UVoicePart>(Assert.Single(Project.parts));

    string Create() {
        Doc.EnableUtvRecovery = false;
        var project = OpenUtau.Core.Format.Ustx.Create();
        project.tracks.Add(new UTrack { TrackNo = 1, TrackName = "Second" });
        var score = new UVoicePart { Duration = 1920 };
        var note = project.CreateNote(60, 0, 960);
        note.lyric = "月[yu e]";
        note.tuning = 7;
        score.notes.Add(note);
        project.parts.Add(score);
        Doc.ExecuteCmd(new LoadProjectNotification(project));
        var path = UtvProject.CreateCopy(Path.Combine(directory.FullName, "notes"), project);
        Formats.LoadProject([path]);
        return path;
    }

    static void Apply(UCommand command) {
        Doc.StartUndoGroup("track.sound");
        Doc.ExecuteCmd(command);
        Doc.EndUndoGroup();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void OneScoreAcrossSourcesPreservesLyricsChordsAndUndoCursor(int cursor) {
        string path = Create();
        var original = Score.notes.Single();
        Apply(new SetTrackSoundCommand(Project, Project.tracks[1], Instrument));
        Apply(new MovePartCommand(Project, Score, 240, 1));
        Assert.True(Score.PhonemesUpToDate);
        Assert.Empty(Score.renderPhrases);
        Assert.False(original.Error);
        var hit = Project.CreateNote(67, 0, 7);
        hit.lyric = "a";
        hit.Performance = new NotePerformance { Channel = 10, Velocity = 77 };
        Apply(new AddNoteCommand(Score, hit));
        Assert.All(Score.notes, n => Assert.False(n.Error || n.OverlapError));
        Apply(new SetNotePerformanceCommand(Score, [original], p => p with {
            Channel = 3, Velocity = 48, FadeInTicks = 24, FadeOutTicks = 72
        }));
        Assert.Equal((4, 0, 0), Doc.GetUtvCopyCounts());
        for (int i = cursor; i < 4; i++) Doc.Undo();
        UtvProject.SaveExisting(path, Project);
        using (var db = new UtvProject.Database(path, 1)) {
            var body = JsonNode.Parse(db.Read("SELECT body FROM revision"))!;
            Assert.Equal(30, (int)body["utvtu_desktop_v2"]!["history"]!["Version"]!);
        }
        Formats.LoadProject([path]);
        Assert.Equal((cursor, 4 - cursor, 0), Doc.GetUtvCopyCounts());
        Assert.Equal(cursor == 0 ? null : Instrument, Project.tracks[1].Sound);
        for (int i = cursor; i < 4; i++) Doc.Redo();
        Assert.Equal(Instrument, Project.tracks[1].Sound);
        Assert.Equal(Instrument, Project.tracks[1].CopyChannel(2, "Copy").Sound);
        Assert.Equal(1, Score.trackNo);
        var restored = Score.notes.Single(n => n.tone == 60);
        Assert.Equal(7, restored.tuning);
        Assert.Equal("月[yu e]", restored.lyric);
        Assert.Equal((48, 3, 24, 72), (restored.Playing.Velocity, restored.Playing.Channel,
            restored.Playing.FadeInTicks, restored.Playing.FadeOutTicks));
        Assert.Equal(restored.Playing, restored.Clone().Playing);
        Assert.Equal(7, Score.notes.Single(n => n.tone == 67).duration);
        Apply(new MovePartCommand(Project, Score, 0, 0));
        Assert.Contains(Score.notes, n => n.OverlapError);
        Assert.Equal("月[yu e]", restored.lyric);
        Assert.Equal("a", Score.notes.Single(n => n.tone == 67).lyric);
        Doc.Undo();
        Assert.All(Score.notes, n => Assert.False(n.Error || n.OverlapError));
        Doc.Undo();
        Assert.Null(restored.Performance);
        Doc.Undo();
        Assert.Same(restored, Assert.Single(Score.notes));
        Doc.Undo();
        Assert.Equal(0, Score.trackNo);
        Doc.Undo();
        Assert.Null(Project.tracks[1].Sound);
    }

    [Fact]
    public void DeletedSourceReturnsWithoutLoadingPluginAndExchangeCarriesOnlyNotes() {
        string path = Create();
        Apply(new SetTrackSoundCommand(Project, Project.tracks[0], Instrument));
        Apply(new SetNotePerformanceCommand(Score, Score.notes, p => p with { FadeOutTicks = 30 }));
        Apply(new RemoveTrackCommand(Project, Project.tracks[0]));
        UtvProject.SaveExisting(path, Project);
        Formats.LoadProject([path]);
        Doc.Undo();
        Assert.Equal(Instrument, Project.tracks[0].Sound);
        Assert.Equal(30, Score.notes.Single().Playing.FadeOutTicks);
        string clean = Path.Combine(directory.FullName, "copy.ustx");
        UstxCompatibility.ExportCleanUstx(clean, Project);
        string text = File.ReadAllText(clean);
        Assert.DoesNotContain("utv_sound", text);
        Assert.DoesNotContain("utv_performance", text);
        Assert.Contains("月[yu e]", text);
        Assert.Equal(30, Score.notes.Single().Playing.FadeOutTicks);
        Assert.False(Project.tracks[0].UsesSinger);
        Apply(new SetTrackSoundCommand(Project, Project.tracks[0], UTrackSound.Sample));
        Apply(new SetTrackSoundCommand(Project, Project.tracks[0], UTrackSound.Singer));
        UtvProject.SaveExisting(path, Project);
        Formats.LoadProject([path]);
        Assert.True(Project.tracks[0].UsesSinger);
        Doc.Undo();
        Assert.Equal(UTrackSound.Sample, Project.tracks[0].Sound);
        Doc.Undo();
        Assert.Equal(Instrument, Project.tracks[0].Sound);
    }

    [Fact]
    public void DiscardedInstrumentBranchDoesNotInvalidateVocalProject() {
        string path = Create();
        Apply(new AddTrackCommand(Project, new UTrack { Sound = Instrument, TrackNo = 2 }));
        UtvProject.SaveExisting(path, Project);
        Doc.Undo();
        Apply(new RenameTrackCommand(Project, Project.tracks[0], "Lead"));
        UtvProject.SaveExisting(path, Project);
        Formats.LoadProject([path]);
        Assert.Equal("Lead", Project.tracks[0].TrackName);
        Assert.Equal(2, Project.tracks.Count);
        Assert.All(Project.tracks, t => Assert.Null(t.Sound));
        Assert.Equal((1, 0, 0), Doc.GetUtvCopyCounts());
    }

    [Fact]
    public void InvalidSoundOrPerformanceCannotBeAssigned() {
        Assert.Throws<InvalidDataException>(() => UTrackSound.Instrument("", "Piano"));
        Assert.Throws<InvalidDataException>(() => UTrackSound.Instrument("missing", "Piano", "??"));
        Assert.Throws<InvalidDataException>(() => new UTrack { Sound = UTrackSound.Sample with { PluginUid = "test" } });
        Assert.Throws<InvalidDataException>(() => new UNote { Performance = new NotePerformance { Channel = 17 } });
        Assert.Throws<InvalidDataException>(() => new UNote { Performance = new NotePerformance { Velocity = 0 } });
        Assert.Throws<InvalidDataException>(() => new UNote { Performance = new NotePerformance { FadeInTicks = -1 } });
    }

    public void Dispose() {
        if (Doc.ActiveUndoGroup != null) Doc.EndUndoGroup();
        Doc.ExecuteCmd(new LoadProjectNotification(initial));
        Doc.ExecuteCmd(new SetPlayPosTickNotification(playPosition));
        Doc.EnableUtvRecovery = recovery;
        Doc.Recovered = recovered;
        directory.Delete(true);
        dispatcher.Dispose();
    }
}
