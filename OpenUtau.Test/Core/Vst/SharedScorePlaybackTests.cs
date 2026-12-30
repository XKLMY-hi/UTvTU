#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.Export;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

[Collection("UtvDesktop")]
public sealed class SharedScorePlaybackTests {
    internal static UProject Project(string uid = BuiltinInstruments.Piano) {
        var project = OpenUtau.Core.Format.Ustx.Create();
        project.tracks[0].Sound = UTrackSound.Instrument(uid, "First sound");
        project.parts.Add(InstrumentScore.CreatePart(project, 0, 0, "Score", [
            new UInstrumentNote { Key = 60, Velocity = 97, Length = 960, Channel = 2 },
            new UInstrumentNote { Key = 64, Velocity = 53, Length = 240 },
        ]));
        project.ValidateFull();
        return project;
    }

    [Fact]
    public void MultipleScoresShareOneTimelineAndRetainMidiAcrossTempoChanges() {
        var project = Project();
        var part = (UVoicePart)project.parts[0];
        part.notes.First().lyric = "你";
        project.tempos.Add(new UTempo(480, 60));
        project.parts.Add(InstrumentScore.CreatePart(project, 0, 480, "Answer", [
            new UInstrumentNote { Key = 68, Velocity = 127, Length = 480, Channel = 16 }
        ]));
        project.ValidateFull();
        var plan = Assert.Single(LiveInstrumentPlan.CaptureScores(project));
        Assert.Equal(3, plan.Notes.Length);
        Assert.Equal(3, plan.Notes.Select(n => n.Id).Distinct().Count());
        var answer = plan.Notes.Single(n => n.Key == 68);
        Assert.Equal((15, 1f), (answer.Channel, answer.Velocity));
        Assert.Equal(LiveInstrumentPlan.Rate / 2, answer.Start);
        Assert.Equal(LiveInstrumentPlan.Rate * 3 / 2, answer.End);
        Assert.Equal(answer.End + InstrumentTiming.TailSeconds * LiveInstrumentPlan.Rate, plan.End);
        Assert.Single(LiveInstrumentPlan.CaptureScores(project, startTick: 961));
        Assert.Empty(LiveInstrumentPlan.CaptureScores(project, startTick: 2200));
        var midi = InstrumentScore.ToClip(project.tracks[0], part);
        Assert.Equal(2, midi.Notes.Single(n => n.Key == 60).Channel);
        Assert.Equal(97, midi.Notes.Single(n => n.Key == 60).Velocity);
        Assert.Contains(part.notes, n => n.lyric == "你");
        Assert.All(((UVoicePart)project.parts[1]).notes, n => Assert.Equal("a", n.lyric));
        Assert.Empty(project.parts.OfType<UWavePart>());
        project.tracks[0].Sound = UTrackSound.Singer;
        Assert.Empty(LiveInstrumentPlan.CaptureScores(project));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResidentPreviewAndIndependentExportFollowScoreEditsWithoutWritingWaveClips(bool vst) {
        using var ui = DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false);
        using var synth = vst ? new LocalSynth() : null;
        var project = Project(synth?.Entry.Uid ?? BuiltinInstruments.Piano);
        var track = project.tracks[0];
        var score = (UVoicePart)project.parts.Single();
        var key = LiveSound.ForTrack(track);
        var rack = new LiveInstrumentRack();
        CancellationTokenSource live = null!, delivery = null!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        float[] Play() {
            using var lease = RenderCancellationLease.Replace(ref live, timeout.Token);
            var master = RenderEngine.RenderPlayback(project, lease, 0, -1, -1, error => throw error, rack: rack)!.Item1;
            var buffer = new float[4096];
            Assert.Equal(buffer.Length, master.Read(buffer, 0, buffer.Length));
            Assert.True(buffer.All(float.IsFinite));
            Assert.True(buffer.Any(s => Math.Abs(s) > .0001f));
            return buffer;
        }
        float[] Deliver() {
            var options = new ExportAudioOptions { EndTick = project.EndTick, TrackIndices = [0] };
            RenderEngine.ValidateExportWaves(project, options, timeout.Token);
            var mix = RenderEngine.RenderExport(project, TaskScheduler.Default, ref delivery, options, timeout.Token);
            var output = new float[4096];
            mix.Mix(0, output, 0, output.Length);
            Assert.True(output.All(float.IsFinite));
            Assert.True(output.Any(s => Math.Abs(s) > .0001f));
            return output;
        }
        try {
            var first = Play();
            int pid = rack.Status(key).Pid;
            Assert.True(pid > 0);
            Assert.Equal(!vst, pid == Environment.ProcessId);
            var original = Deliver();
            Assert.Equal(pid, rack.Status(key).Pid);
            foreach (var note in score.notes) note.tone += 9;
            project.ValidateFull();
            rack.Reconcile(project).GetAwaiter().GetResult();
            Assert.False(first.SequenceEqual(Play()));
            Assert.False(original.SequenceEqual(Deliver()));
            Assert.Equal(pid, rack.Status(key).Pid);
            Assert.Equal(0, rack.Status(key).Drops);
            Assert.Same(score, Assert.Single(project.parts));
            RenderCancellationLease.Retire(ref live);
            track.Sound = UTrackSound.Singer;
            rack.Reconcile(project).GetAwaiter().GetResult();
            Assert.Equal(0, rack.Count);
        } finally {
            RenderCancellationLease.Retire(ref live);
            RenderCancellationLease.Retire(ref delivery);
            rack.ClearAsync().GetAwaiter().GetResult();
        }
    }

    [Fact]
    public void StemSelectionIgnoresOtherTracksAndMissingInstrumentFailsBeforeDelivery() {
        var project = Project("missing-test");
        project.tracks.Add(new UTrack { TrackNo = 1, Sound = UTrackSound.Instrument(BuiltinInstruments.Bass, "Bass") });
        var copy = project.parts[0].Clone();
        copy.trackNo = 1;
        project.parts.Add(copy);
        var plan = Assert.Single(LiveInstrumentPlan.CaptureScores(project, selected: [1]));
        Assert.Equal(BuiltinInstruments.Bass, plan.Sound.Uid);
        Assert.Same(project.tracks[1], plan.Sound.Track);
        var options = new ExportAudioOptions { EndTick = project.EndTick, TrackIndices = [1] };
        RenderEngine.ValidateExportWaves(project, options, default);
        var error = Assert.Throws<MessageCustomizableException>(() => RenderEngine.ValidateExportWaves(
            project, options with { TrackIndices = [0] }, default));
        Assert.Contains("First sound", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PatchAuditionUsesOneIsolatedSynthWithoutEditingTheScore(bool empty) {
        using var synth = new LocalSynth();
        var project = Project(synth.Entry.Uid);
        var track = project.tracks.Single();
        var original = track.Sound;
        var part = (UVoicePart)project.parts.Single();
        if (empty) part.notes.Clear();
        var rack = new LiveInstrumentRack();
        CancellationTokenSource live = null!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var session = await InstrumentAudition.OpenAsync(InstrumentScore.ToClip(track, part),
            project, 0, timeout.Token, InstrumentOutput.Resident);
        try {
            using var lease = RenderCancellationLease.Replace(ref live, timeout.Token);
            var patch = new InstrumentPatchPreview(track, session);
            var master = RenderEngine.RenderPlayback(project, lease, 0, -1, -1, error => throw error,
                rack: rack, patch: patch)!.Item1;
            var buffer = new float[4096];
            Assert.Equal(buffer.Length, master.Read(buffer, 0, buffer.Length));
            Assert.True(buffer.All(float.IsFinite));
            Assert.Contains(buffer, sample => Math.Abs(sample) > .0001f);
            Assert.Equal(0, rack.Count);
            Assert.Same(original, track.Sound);
            Assert.Same(part, Assert.Single(project.parts));
            Assert.Equal(empty ? 0 : 2, part.notes.Count);
            RenderCancellationLease.Retire(ref live);
            string? state = await session.CaptureAsync(timeout.Token);
            Assert.NotEmpty(Convert.FromBase64String(state!));
            Assert.Same(original, track.Sound);
        } finally {
            RenderCancellationLease.Retire(ref live);
            await rack.ClearAsync();
        }
    }
}
