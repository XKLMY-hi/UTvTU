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
public sealed class RunningScoreTests {
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunningInstrumentAcceptsEditsWithoutRestartAndIgnoresOldTickets(bool vst) {
        using var synth = vst ? new LocalSynth() : null;
        var project = SharedScorePlaybackTests.Project(synth?.Entry.Uid ?? BuiltinInstruments.Piano);
        var track = project.tracks[0];
        var part = (UVoicePart)project.parts.Single();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var plan = Assert.Single(LiveInstrumentPlan.CaptureScores(project)) with {
            Notes = [new InstrumentNote(0, 12000, 20000, 63, .8f)], First = 0, End = 31000
        };
        await using var session = await InstrumentAudition.OpenAsync(InstrumentScore.ToClip(track, part),
            project, 0, token, InstrumentOutput.Resident);
        using var first = CancellationTokenSource.CreateLinkedTokenSource(token);
        var previous = await session.PrepareAsync(plan, 0, first.Token);
        int pid = session.ProcessId;
        first.Cancel();
        var source = await session.PrepareAsync(plan, 0, token);
        if (vst) Assert.Equal(1, session.ScoreUploads);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ReviseAsync(previous.Generation, [], token));
        await session.ReviseAsync(source.Generation, [], token);
        var buffer = new float[1024];
        float removed = 0, inserted = 0;
        for (int frame = 0; frame < 42000; frame += 512) {
            if (frame == 20480) {
                // The inserted note starts beyond the original end of the stream.
                source.MoveEnd(52000);
                await session.ReviseAsync(source.Generation, [new InstrumentNote(0, 31744, 41100, 70, .8f)], token, 52000);
            }
            Array.Clear(buffer);
            source.Mix(frame * 2, buffer, 0, buffer.Length);
            Assert.True(buffer.All(float.IsFinite));
            if (frame >= 13000 && frame < 20000) removed = Math.Max(removed, buffer.Max(v => Math.Abs(v)));
            if (frame > 33000) inserted = Math.Max(inserted, buffer.Max(v => Math.Abs(v)));
            await Task.Delay(10, token);
        }
        Assert.True(removed < .0001f, $"Removed note peak {removed}");
        Assert.True(inserted > .0001f, $"Inserted note peak {inserted}");
        Assert.Equal(0, source.Underruns);
        Assert.False(source.Failed);
        Assert.Equal(pid, session.ProcessId);
    }

    sealed class CountEvents : IVstInstrumentProcessor {
        internal int Released;
        public void ResetVoices() { }
        public void Process(long samplePosition, int frames, ReadOnlySpan<InstrumentEvent> events,
                ReadOnlySpan<InstrumentAudioBus> inputs, ReadOnlySpan<InstrumentAudioBus> outputs) {
            foreach (var e in events) if (!e.On) Released++;
        }
    }

    [Fact]
    public void DeletingAnEntireDenseChordHasRoomForAllOutstandingReleases() {
        var processor = new CountEvents();
        var first = new InstrumentPlayer(processor,
            Enumerable.Range(0, 5000).Select(i => new InstrumentNote(i, 0, 11025, i % 90, .7f)),
            editable: true, releaseCapacity: 0);
        first.Process(0, 128, default, default);
        Assert.Equal(5000, first.PeakVoices);
        var second = new InstrumentPlayer(processor, [], editable: true, releaseCapacity: first.PeakVoices);
        second.ContinueFrom(first);
        second.Process(128, 128, default, default);
        Assert.Equal(5000, processor.Released);
    }
}
