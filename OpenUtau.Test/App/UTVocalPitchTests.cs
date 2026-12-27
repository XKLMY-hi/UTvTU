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
}
