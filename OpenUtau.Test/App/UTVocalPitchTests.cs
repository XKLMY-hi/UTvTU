using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.UTVocal;
using Xunit;

namespace OpenUtau.Test.App;

public partial class UTVocalTests {
    [Fact]
    public void PitchFillRequiresAVocalEngineBeforeSchedulingTheWorker() {
        var project = Ustx.Create();
        var part = new UVoicePart { trackNo = 0 };
        project.tracks[0].Singer = null;
        Assert.Throws<ArgumentException>(() => new FillVocalPitch(project, part, [], _ => { }));
        project.tracks[0].Singer = new ClassicStub();
        Assert.Throws<ArgumentException>(() => new FillVocalPitch(project, part, [], _ => { }));
    }

    [Fact]
    public void PitchFillKeepsExplicitZerosManualSegmentsAndMasks() {
        var project = Ustx.Create();
        var part = new UVoicePart { Duration = 480 };
        var current = new UCurve(project.expressions[Ustx.PITD]);
        current.Set(20, 30, 20, 30);
        current.Set(30, 45, 20, 30);
        current.Set(80, 0, 80, 0);
        part.curves.Add(current);
        var mask = new UMaskedCurve(Ustx.RPIT);
        mask.Set(55, 6200, 65, 6100);
        part.maskedCurves.Add(mask);
        var xs = current.xs.ToArray();
        var ys = current.ys.ToArray();
        SortedDictionary<int, int> points = new() {
            [-5] = 30, [5] = 14, [20] = -10, [25] = -40, [30] = -30, [45] = 23, [60] = 48, [80] = 62, [480] = -10,
        };
        var command = FillVocalPitch.BuildCommand(project, part, points, out int added);
        Assert.Equal(2, added);
        Assert.NotNull(command);
        command.Execute();
        Assert.Equal(14, current.Sample(5));
        Assert.Equal(23, current.Sample(45));
        Assert.Equal(38, current.Sample(25));
        Assert.Equal(0, current.Sample(60));
        Assert.Equal(0, current.Sample(80));
        Assert.True(mask.TrySample(60, out var pitch));
        Assert.Equal(6150, pitch);
        Assert.Null(FillVocalPitch.BuildCommand(project, part, points, out _));
        command.Unexecute();
        Assert.Equal(xs, current.xs);
        Assert.Equal(ys, current.ys);
    }

    [Theory]
    [InlineData("apply")]
    [InlineData("part")]
    [InlineData("project")]
    [InlineData("singer")]
    [InlineData("cancel")]
    [InlineData("revision")]
    [InlineData("document")]
    [InlineData("replace")]
    public void VocalPitchCommitOnlyAppliesToCapturedPhrase(string action) {
        using var dispatcher = TestSupport.DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false);
        var directory = Directory.CreateTempSubdirectory("utv-fill-");
        var manager = DocManager.Inst;
        var previous = manager.Project;
        try {
            var bankPath = UTVSinger.Save(directory.FullName, "test", "test", "", Pixel(), Pixel(),
                [new ExtractedVoice("Soft", Parameter(1))], false);
            var singer = new UTVSinger(bankPath, version => new TestEngine(version));
            var phrase = OneNote(singer);
            Array.Fill(phrase.pitches, 6000f);
            Array.Fill(phrase.pitchesBeforeDeviation, 6000f);
            if (action == "apply") {
                // Edited tuning/bend and unvoiced or padded frames must never acquire a PITD point.
                int bend = FillVocalPitch.PitchIndex(phrase, 5);
                int tuning = FillVocalPitch.PitchIndex(phrase, 10);
                phrase.pitches[bend] = 6030f;
                phrase.pitchesBeforeDeviation[tuning] = 6020f;
                var offsets = new SortedDictionary<int, int>();
                FillVocalPitch.Collect(phrase, 480, new OpenUtau.Core.Render.RenderPitchResult {
                    ticks = [-5, 0, 5, 10, 15, 20],
                    tones = [60.5f, 60.5f, 60.5f, 60.5f, 60.5f, 60.5f],
                    voiced = [true, true, true, true, false, true],
                }, offsets);
                Assert.Equal(new[] { 0, 20 }, offsets.Keys);
            }
            var project = Ustx.Create();
            manager.ExecuteCmd(new LoadProjectNotification(project));
            var track = project.tracks[0];
            track.Singer = singer;
            track.RendererSettings.Validate(track);
            var part = new UVoicePart { trackNo = 0, position = 480, Duration = 1920 };
            var note = project.CreateNote(60, 0, 480);
            part.notes.Add(note);
            part.renderPhrases.Add(phrase);
            project.parts.Add(part);
            using var cancel = new CancellationTokenSource();
            int? count = null;
            var edit = new FillVocalPitch(project, part, [note], result => count = result);
            edit.RunAsync(project, part, [note], manager, (_, _) => { }, cancel.Token);
            Assert.Null(count);
            switch (action) {
                case "part": project.parts.Remove(part); break;
                case "project": manager.ExecuteCmd(new LoadProjectNotification(Ustx.Create())); break;
                case "singer": track.Singer = new ClassicStub(); break;
                case "cancel": cancel.Cancel(); break;
                case "revision": part.phraseGeneration++; break;
                case "replace":
                    part.notes.Remove(note);
                    part.notes.Add(project.CreateNote(60, 0, 480));
                    break;
                case "document":
                    manager.StartUndoGroup("command.batch.note", true);
                    try {
                        manager.ExecuteCmd(new ChangeNoteTuningCommand(part, note, 10));
                        // The new document revision predates publication of the new render snapshot.
                        Assert.False(edit.CanApply(manager, part.GetRenderRequest().revision));
                    } finally { manager.EndUndoGroup(); }
                    break;
            }
            dispatcher.PumpAll();
            if (action == "apply") {
                Assert.Equal(1, count);
                Assert.Equal(1200, Assert.Single(part.curves).Sample(100));
                Assert.Null(manager.ActiveUndoGroup);
                manager.Undo();
                Assert.True(Assert.Single(part.curves).IsEmpty);
                manager.Redo();
                Assert.Equal(1200, Assert.Single(part.curves).Sample(100));
            } else {
                Assert.Null(count);
                Assert.Empty(part.curves);
            }
        } finally {
            manager.ExecuteCmd(new LoadProjectNotification(previous));
            directory.Delete(true);
        }
    }

    internal static (UVoicePart Part, UNote[] Notes) PitchGroup(UProject project, string folder) {
        var singer = new UTVSinger(UTVSinger.Save(folder, "test", "test", "", Pixel(), Pixel(),
            [new ExtractedVoice("Soft", Parameter(1))], false), version => new TestEngine(version) {
                PreviewPitch = phrase => new() {
                    tones = [60.5f, 60.5f], ticks = [0, phrase.duration], voiced = [true, true],
                },
            });
        var track = project.tracks[0];
        track.Singer = singer;
        track.RendererSettings.Validate(track);
        var part = new UVoicePart { trackNo = 0, position = 480, Duration = 1920 };
        project.parts.Add(part);
        // Two real phrases. Index 0 supplies pitch context only, index 2 has no separate phone.
        var notes = new[] { 0, 120, 360, 600, 1080 }.Select(t => project.CreateNote(60, t, t == 0 ? 120 : 240)).ToArray();
        for (int i = 0; i < notes.Length; ++i) {
            var note = notes[i];
            note.ExtendedDuration = note.duration;
            note.lyric = i == 2 ? "+" : "あ";
            if (i > 0) { note.Prev = notes[i - 1]; notes[i - 1].Next = note; }
            part.notes.Add(note);
        }
        notes[2].Extends = notes[1];
        notes[1].ExtendedDuration += notes[2].duration;
        foreach (int i in new[] { 1, 3, 4 }) {
            var note = notes[i];
            var phone = new UPhoneme { position = note.position, phoneme = note.lyric, Parent = note };
            phone.Validate(new ValidateOptions(), project, track, part, note);
            Assert.False(phone.Error);
            part.phonemes.Add(phone);
        }
        var phrases = OpenUtau.Core.Pipeline.PhraseSource.FromPart(project, track, part, 0).BuildPhrases();
        Assert.Equal(2, phrases.Length);
        foreach (var phrase in phrases) {
            Array.Fill(phrase.pitches, 6000f);
            Array.Fill(phrase.pitchesBeforeDeviation, 6000f);
            part.renderPhrases.Add(phrase);
        }
        return (part, notes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PitchReviewUsesRealGroupsAndKeepsInterpolationInsideTheConfirmedRange(bool whole) {
        using var dispatcher = TestSupport.DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false);
        var directory = Directory.CreateTempSubdirectory("utv-pitch-range-");
        var manager = DocManager.Inst;
        var previous = manager.Project;
        try {
            var project = Ustx.Create();
            manager.ExecuteCmd(new LoadProjectNotification(project));
            var (part, notes) = PitchGroup(project, directory.FullName);
            FillVocalPitch.Scope Scope(params int[] index) =>
                new FillVocalPitch(project, part, index.Select(i => notes[i]), _ => { }).Analyze(default);
            var context = Scope(0, 1);
            Assert.False(context.Ready);
            Assert.Equal(1, context.Missing);
            Assert.Throws<InvalidOperationException>(() => context.Generate(true, (_, _) => { }, default));
            var scope = Scope(2);
            Assert.True(scope.Ready);
            Assert.Equal((1, 2, 0), (scope.Selected, scope.Extra, scope.Missing));
            Assert.Equal(new FillVocalPitch.Range(600, 1320, 3, 1, "あ + あ"), Assert.Single(scope.Ranges));
            var both = Scope(1, 2, 4);
            Assert.Equal(2, both.Ranges.Count);
            Assert.Equal((3, 1, 0), (both.Selected, both.Extra, both.Missing));
            using var source = new CancellationTokenSource();
            Assert.Throws<OperationCanceledException>(() => both.Generate(false, (i, n) => {
                Assert.Equal(2, n);
                if (i == 1) source.Cancel();
            }, source.Token));
            Assert.Empty(part.curves);
            var protectedPitch = new UCurve(project.expressions[Ustx.PITD]);
            protectedPitch.Set(410, -20, 410, -20);
            protectedPitch.Set(420, -20, 410, -20);
            Assert.Equal(-20, protectedPitch.Sample(415));
            part.curves.Add(protectedPitch);
            var progress = new List<(int, int)>();
            var draft = scope.Generate(whole, (i, n) => progress.Add((i, n)), default);
            Assert.Equal(new[] { (0, 1), (1, 1) }, progress);
            Assert.Null(draft.Apply(manager, source.Token));
            Assert.Equal(0, protectedPitch.Sample(490));
            Assert.True(draft.Apply(manager, default) > 0);
            Assert.Equal(-20, protectedPitch.Sample(415));
            Assert.Equal(50, protectedPitch.Sample(490));
            Assert.Equal(whole ? 50 : 0, protectedPitch.Sample(359));
            Assert.Equal(whole ? 50 : 0, protectedPitch.Sample(600));
            Assert.Equal(whole ? 50 : 0, protectedPitch.Sample(700));
            Assert.Equal(0, protectedPitch.Sample(1090));
            Assert.Null(draft.Apply(manager, default));
            manager.Undo();
            Assert.Equal(0, protectedPitch.Sample(490));
            Assert.Equal(-20, protectedPitch.Sample(415));
        } finally {
            manager.ExecuteCmd(new LoadProjectNotification(previous));
            directory.Delete(true);
        }
    }
}
