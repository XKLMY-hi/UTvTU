#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

[Collection("UtvDesktop")]
public class InstrumentEnvelopeTests {
    [Fact]
    public async Task BuiltinChordsHavePerVoiceFadesInOneProcessorInPreviewAndExport() {
        var project = SharedScorePlaybackTests.Project();
        var part = (UVoicePart)project.parts[0];
        var shortNote = part.notes.Single(n => n.tone == 64);
        shortNote.Performance = shortNote.Playing with { FadeInTicks = 48, FadeOutTicks = 120 };
        var plan = Assert.Single(LiveInstrumentPlan.CaptureScores(project));
        Assert.Null(plan.OutputFades);
        Assert.Single(plan.VoiceFades!, e => e.Active);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var rack = new LiveInstrumentRack();
        try {
            var snapshot = await InstrumentRender.RenderSnapshot(plan, timeout.Token);
            var live = await rack.PrepareAsync(plan, 0, timeout.Token);
            var a = new float[4096];
            var b = new float[4096];
            live.Mix(0, a, 0, a.Length);
            snapshot.Mix(0, b, 0, b.Length);
            Assert.Equal(a, b);
            Assert.Equal(1, rack.Count);
            var seek = await rack.PrepareAsync(plan, 10100, timeout.Token);
            seek.Mix(20200, a = new float[4096], 0, a.Length);
            snapshot.Mix(20200, b = new float[4096], 0, b.Length);
            Assert.True(a.All(float.IsFinite) && a.Any(x => x != 0));
            Assert.True(b.All(float.IsFinite) && b.Any(x => x != 0));
            // The unedited voice has its normal phase, decay and release after
            // the other one has been fully faded out.
            part.notes.Remove(shortNote);
            var solo = await InstrumentRender.RenderSnapshot(Assert.Single(LiveInstrumentPlan.CaptureScores(project)), timeout.Token);
            var c = new float[4096];
            solo.Mix(20200, c, 0, c.Length);
            Assert.False(c.AsSpan(0, 1400).SequenceEqual(b.AsSpan(0, 1400)));
            Assert.True(c.AsSpan(1900).SequenceEqual(b.AsSpan(1900)));
        } finally { await rack.ClearAsync(); }
    }

    [Fact]
    public void EnvelopeUsesTempoMapAndFitsShortHitsWithoutChangingStoredDuration() {
        var project = SharedScorePlaybackTests.Project();
        project.tempos.Add(new UTempo(480, 60));
        project.ValidateFull();
        var note = ((UVoicePart)project.parts[0]).notes.Single(n => n.tone == 60);
        note.Performance = note.Playing with { FadeInTicks = 240, FadeOutTicks = 240 };
        var plan = Assert.Single(LiveInstrumentPlan.CaptureScores(project));
        var shape = Assert.Single(plan.VoiceFades!, e => e.Active);
        Assert.Equal(11025, shape.Attack);
        Assert.Equal(22050, shape.Release);
        Assert.Equal(0f, shape.Gain(0));
        Assert.Equal(1f, shape.Gain(11025));
        Assert.Equal(0f, shape.Gain(shape.End - 1));
        note.duration = 60;
        shape = Assert.Single(Assert.Single(LiveInstrumentPlan.CaptureScores(project)).VoiceFades!, e => e.Active);
        Assert.Equal(shape.End - shape.Start, shape.Attack + shape.Release);
        Assert.Equal(240, note.Playing.FadeOutTicks);
    }

    [Fact]
    public void VstChordsShareIdenticalEnvelopesWithoutDuckingOtherNotesAndReuseLayers() {
        var project = SharedScorePlaybackTests.Project("external");
        var score = (UVoicePart)project.parts.Single();
        var note = score.notes.Single(n => n.tone == 64);
        note.Performance = note.Playing with { FadeInTicks = 120, FadeOutTicks = 120 };
        var chord = note.Clone();
        chord.tone = 67;
        score.notes.Add(chord);
        var later = note.Clone();
        later.position = 480;
        score.notes.Add(later);
        var plans = LiveInstrumentPlan.CaptureScores(project);
        Assert.Equal(2, plans.Length);
        Assert.NotEqual(plans[0].Sound, plans[1].Sound);
        Assert.Equal(60, Assert.Single(plans[0].Notes).Key);
        var altered = plans[1];
        Assert.Equal(3, altered.Notes.Length);
        var shapes = altered.OutputFades!;
        Assert.Equal(2, shapes.Length);
        var samples = Enumerable.Repeat(1f, 2 * (altered.End - altered.First)).ToArray();
        var source = new LiveInstrumentSource(altered, samples);
        float Value(int frame) {
            var mix = new float[2];
            source.Mix(frame * 2, mix, 0, 2);
            Assert.Equal(mix[0], mix[1]);
            return mix[0];
        }
        Assert.Equal(0, Value(0));
        Assert.Equal(0, Value(shapes[0].End + 4));
        Assert.Equal(0, Value(shapes[1].Start));
        Assert.InRange(Value(shapes[1].Start + shapes[1].Attack / 2), .49f, .51f);
        Assert.InRange(Value(shapes[0].Release / 2), .49f, .51f);
        score.notes.Remove(score.notes.Single(n => n.tone == 60));
        later.Performance = null;
        var one = Assert.Single(LiveInstrumentPlan.CaptureScores(project));
        Assert.Equal(3, one.Notes.Length);
        Assert.Equal(1, one.OutputFades![1].Gain(one.OutputFades[1].Start));
    }

    [Fact]
    public async Task HostedLayersRunOfflineAndLiveAndAreRetiredWhenFadesAreRemoved() {
        using var synth = new LocalSynth();
        var project = SharedScorePlaybackTests.Project(synth.Entry.Uid);
        var note = ((UVoicePart)project.parts[0]).notes.Single(n => n.tone == 64);
        note.Performance = note.Playing with { FadeInTicks = 96, FadeOutTicks = 120 };
        var plans = LiveInstrumentPlan.CaptureScores(project);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var rack = new LiveInstrumentRack();
        try {
            foreach (var plan in plans) {
                var source = await rack.PrepareAsync(plan, 0, timeout.Token);
                var output = new float[4096];
                source.Mix(0, output, 0, output.Length);
                Assert.True(output.Any(s => Math.Abs(s) > .00001f));
            }
            await rack.Reconcile(project);
            Assert.Equal(2, rack.Count);
            var faded = Assert.Single(plans, p => p.OutputFades != null);
            var tail = new float[512];
            var delivered = await InstrumentRender.RenderSnapshot(faded, timeout.Token);
            delivered.Mix((int)faded.Notes.Single().End * 2, tail, 0, tail.Length);
            Assert.All(tail, s => Assert.Equal(0, s));
            note.Performance = null;
            await rack.Reconcile(project);
            Assert.Equal(1, rack.Count);
        } finally { await rack.ClearAsync(); }
    }
}
