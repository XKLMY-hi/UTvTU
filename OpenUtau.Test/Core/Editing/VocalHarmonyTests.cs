using System;
using System.IO;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Core.Editing;

[Collection("UtvDesktop")]
public class VocalHarmonyTests {
    static (UProject, UVoicePart, UNote[]) Voice() {
        var project = OpenUtau.Core.Format.Ustx.Create();
        project.tracks.Add(new UTrack("Other") { TrackNo = 1 });
        project.tracks[0].TrackName = "Lead";
        var part = new UVoicePart { name = "Original", position = 930, Duration = 1920, trackNo = 0 };
        project.parts.Add(part);
        var notes = new[] { project.CreateNote(60, 120, 180), project.CreateNote(60, 300, 240),
            project.CreateNote(60, 600, 120), project.CreateNote(60, 900, 180) };
        foreach (var note in notes) part.notes.Add(note);
        notes[0].lyric = "a";
        notes[1].lyric = "+~";
        notes[0].tuning = 12;
        notes[0].vibrato.length = 50;
        notes[0].GetPhonemeOverride(0).offset = 5;
        notes[0].phonemeExpressions.Add(new UExpression("uvfuture") { index = 0, value = 2 });
        part.curves.Add(new UCurve(project.expressions["pitd"]) { xs = [120, 440, 1080], ys = [12, -9, 2] });
        var curve = new UMaskedCurve("tenc");
        curve.SetValues([(120, 0.5f), (125, 0.65f)]);
        part.maskedCurves.Add(curve);
        new SetHarmonyCommand(project, 0, new UChordChart(UScaleMode.Major,
            [UChord.Create(1050, 1230, 0, UChordQuality.Minor)])).Execute();
        return (project, part, notes);
    }

    [Fact]
    public void SelectionKeepsConnectedSyllablesLocalTimesAndIndependentTuning() {
        var (project, part, notes) = Voice();
        var lead = project.tracks[0];
        lead.Mute = lead.Muted = true;
        lead.Automation = new UTrackAutomation([new(480, -3)], []);
        lead.Volume = -1;
        var preview = new VocalHarmony(project, part, [notes[1], notes[3]], VocalInterval.ThirdAbove, true);
        Assert.Equal(1, preview.IncludedByTie);
        Assert.Equal(1, preview.ChordTones);
        Assert.Equal(new[] { 63, 64, 64 }, preview.Notes.Select(n => n.Tone));
        Assert.All(notes, n => Assert.Equal(60, n.tone));
        var (track, copy) = preview.Create("Upper");
        Assert.Equal((1, 1050, 960), (copy.trackNo, copy.position, copy.Duration));
        Assert.Equal(new[] { 0, 180, 780 }, copy.notes.Select(n => n.position));
        Assert.Equal(new[] { "a", "+~", notes[3].lyric }, copy.notes.Select(n => n.lyric));
        Assert.Equal(12, copy.notes.First().tuning);
        Assert.Equal(50, copy.notes.First().vibrato.length);
        Assert.Equal(5, copy.notes.First().GetPhonemeOverride(0).offset);
        Assert.Equal("uvfuture", Assert.Single(copy.notes.First().phonemeExpressions).abbr);
        Assert.NotSame(lead.Phonemizer, track.Phonemizer);
        Assert.NotSame(lead.RendererSettings, track.RendererSettings);
        Assert.Empty(track.VstSlots);
        Assert.True(track.Automation.IsEmpty);
        Assert.Equal(-6, track.Volume);
        Assert.False(track.Mute);
        Assert.Equal(new[] { 0, 320, 960 }, copy.curves[0].xs);
        Assert.True(copy.maskedCurves[0].TrySample(0, out float energy));
        Assert.Equal(0.5f, energy);
        copy.curves[0].ys[0] = 8;
        copy.maskedCurves[0].runs[0].ys[0] = 1;
        copy.notes.First().GetPhonemeOverride(0).offset = 12;
        copy.notes.First().vibrato.length = 12;
        Assert.Equal(12, part.curves[0].ys[0]);
        Assert.Equal(0.5f, part.maskedCurves[0].runs[0].ys[0]);
        Assert.Equal(5, notes[0].GetPhonemeOverride(0).offset);
        Assert.Equal(50, notes[0].vibrato.length);
        Assert.Equal(2, project.tracks.Count);
        Assert.Single(project.parts);
        notes[1].lyric = "new";
        Assert.False(preview.IsCurrent);
        Assert.Throws<InvalidOperationException>(() => preview.Create("Obsolete"));
    }

    [Theory]
    [InlineData(VocalInterval.Unison, 60)]
    [InlineData(VocalInterval.ThirdAbove, 64)]
    [InlineData(VocalInterval.ThirdBelow, 57)]
    [InlineData(VocalInterval.SixthAbove, 69)]
    [InlineData(VocalInterval.SixthBelow, 52)]
    [InlineData(VocalInterval.OctaveAbove, 72)]
    [InlineData(VocalInterval.OctaveBelow, 48)]
    public void DiatonicPreviewUsesTheProjectScaleAndPreservesWholePart(VocalInterval interval, int expected) {
        var (project, part, _) = Voice();
        var preview = new VocalHarmony(project, part, [], interval, false);
        var copy = preview.Create("Double").Part;
        Assert.Equal((part.position, part.Duration), (copy.position, copy.Duration));
        Assert.All(copy.notes, n => Assert.Equal(expected, n.tone));
        Assert.Equal(0, preview.ChordTones);
        new KeyCommand(project, 4).Execute();
        Assert.False(preview.IsCurrent);
    }

    [Fact]
    public void ExtremePitchesOverlapsAndForeignSelectionsCannotBeSilentlyClipped() {
        var (project, part, notes) = Voice();
        new SetHarmonyCommand(project, 0, UChordChart.Empty.WithScale(UScaleMode.NaturalMinor)).Execute();
        var preview = new VocalHarmony(project, part, [], VocalInterval.ThirdAbove, true);
        Assert.Equal(63, preview.Lowest);
        notes[3].tone = 124;
        var high = new VocalHarmony(project, part, [], VocalInterval.OctaveAbove, false);
        Assert.False(high.InRange);
        Assert.Throws<InvalidOperationException>(() => high.Create("High"));
        Assert.Throws<InvalidOperationException>(() => new VocalHarmony(project, part,
            [project.CreateNote(60, 0, 120)], VocalInterval.ThirdAbove, false));
        notes[2].duration = 340;
        Assert.Throws<InvalidOperationException>(() => new VocalHarmony(project, part, [], VocalInterval.ThirdAbove, true));
    }

    [Fact]
    public void AddedVoiceSurvivesUndoReopenRedoWithExpressiveDataAndAdjacentTracks() {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var before = (doc.Project, doc.Recovered, doc.EnableUtvRecovery, doc.playPosTick);
        var folder = Directory.CreateTempSubdirectory("utv-harmony-");
        try {
            doc.EnableUtvRecovery = false;
            var (project, lead, notes) = Voice();
            doc.ExecuteCmd(new LoadProjectNotification(project));
            var copy = new VocalHarmony(project, lead, [notes[0]], VocalInterval.ThirdAbove, true).Create("Double");
            doc.StartUndoGroup("harmony.create");
            doc.ExecuteCmd(new AddTrackCommand(project, copy.Track));
            doc.ExecuteCmd(new AddPartCommand(project, copy.Part));
            doc.EndUndoGroup();
            Assert.Equal((1, 0, 0), doc.GetUtvCopyCounts());
            Assert.Equal(new[] { "Lead", "Double", "Other" }, project.tracks.Select(t => t.TrackName));
            doc.Undo();
            Assert.Single(doc.Project.parts);
            var file = UtvProject.CreateCopy(Path.Combine(folder.FullName, "double"), project);
            Formats.LoadProject([file]);
            Assert.Equal((0, 1, 0), doc.GetUtvCopyCounts());
            doc.Redo();
            Assert.Equal(new[] { "Lead", "Double", "Other" }, doc.Project.tracks.Select(t => t.TrackName));
            UtvProject.SaveExisting(file, doc.Project);
            Formats.LoadProject([file]);
            var harmony = doc.Project.parts.OfType<UVoicePart>().Single(p => p.trackNo == 1);
            Assert.Equal((1050, 420), (harmony.position, harmony.Duration));
            Assert.Equal(new[] { 63, 64 }, harmony.notes.Select(n => n.tone));
            Assert.Equal(2, Assert.Single(harmony.notes.First().phonemeExpressions).value);
            Assert.Equal(0.5f, harmony.maskedCurves.Single().runs.Single().ys.First());
            doc.Undo();
            Assert.Equal(4, Assert.IsType<UVoicePart>(Assert.Single(doc.Project.parts)).notes.Count);
        } finally {
            doc.ExecuteCmd(new LoadProjectNotification(before.Project));
            doc.ExecuteCmd(new SetPlayPosTickNotification(before.playPosTick));
            doc.EnableUtvRecovery = before.EnableUtvRecovery;
            doc.Recovered = before.Recovered;
            folder.Delete(true);
        }
    }
}
