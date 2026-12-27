using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

public class InstrumentTrackTests {
    static UWavePart Clip(int tick, string uid = "X", string state = "AA==", int track = 0) => new() {
        trackNo = track, position = tick, skip = 20,
        instrument = new UInstrumentClip {
            PluginUid = uid, StateBase64 = state, PluginName = uid,
            Notes = { new UInstrumentNote { Key = 62, Tick = tick + 10 } },
        },
    };

    [Fact]
    public void TrackViewIgnoresWavesUnrelatedTracksAndOtherPlugins() {
        var project = OpenUtau.Core.Format.Ustx.Create();
        var track = Assert.Single(project.tracks);
        var first = Clip(100);
        var second = Clip(300);
        var third = Clip(500, state: "AQ==");
        var other = Clip(800, uid: "Y");
        project.parts.AddRange(new[] { second, new UWavePart(), other, third, first, Clip(110, track: 1) });
        Assert.Equal(new[] { first, second, third, other }, InstrumentTrack.Clips(project, track));
        Assert.Same(first, InstrumentTrack.Template(project, track, 0));
        Assert.Same(second, InstrumentTrack.Template(project, track, 490));
        Assert.Same(other, InstrumentTrack.Template(project, track, 910));
        Assert.Same(third, InstrumentTrack.Template(project, track, 910, "X"));
        Assert.Null(InstrumentTrack.Template(project, track, 910, "missing"));
        Assert.Null(InstrumentTrack.Template(project, new UTrack(project), 500));
        IReadOnlyList<UWavePart> Related(InstrumentScope scope) =>
            InstrumentTrack.Related(project, track, first, first.instrument, "X", scope);
        Assert.Empty(Related(InstrumentScope.Clip));
        Assert.Equal(new[] { second }, Related(InstrumentScope.MatchingSound));
        Assert.Equal(new[] { second, third }, Related(InstrumentScope.SamePlugin));
        Assert.Empty(InstrumentTrack.Related(project, track, first, first.instrument, "Y", InstrumentScope.MatchingSound));
        first.instrument!.StateBase64 = second.instrument!.StateBase64 = null;
        Assert.Empty(Related(InstrumentScope.MatchingSound));
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("silent")]
    [InlineData("failure")]
    [InlineData("discard")]
    public async Task FailedBatchDoesNotPublishOrLeakOtherClips(string mode) {
        var first = Clip(100);
        var other = Clip(500);
        var folder = Directory.CreateTempSubdirectory("utv-freeze-");
        var original = first.instrument!.Copy(false);
        original.StateBase64 = mode == "discard" ? "AQ==" : null;
        using var cancellation = new CancellationTokenSource();
        var ticks = new List<int>();
        Task<InstrumentRender.Result> Render(UInstrumentClip clip, int tick, CancellationToken token) {
            ticks.Add(tick);
            Assert.Equal(mode == "discard" ? "AQ==" : ticks.Count == 1 ? null : "Ag==", clip.StateBase64);
            if (ticks.Count == 2 && mode == "failure") throw new IOException("Worker failed");
            string path = Path.Combine(folder.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName, "instrument.wav");
            File.WriteAllBytes(path, new byte[] { 1, 2 });
            if (ticks.Count == 2 && mode == "cancel") cancellation.Cancel();
            var stats = new InstrumentRender.Report(ticks.Count == 1 ? "Ag==" : "Aw==", 1, 2, 3, 4, 5, 0, 0, 100,
                ticks.Count == 2 && mode == "silent" ? 0 : .5f);
            return Task.FromResult(new InstrumentRender.Result(path, stats));
        }
        try {
            async Task Run() {
                using var batch = await InstrumentBatch.RenderAsync(original, first, 80, new[] { other }, Render, null, cancellation.Token);
                Assert.All(batch.Items, item => Assert.Equal("AQ==", item.Sound.StateBase64));
                Assert.Equal(other.instrument!.InstanceId, batch.Items[1].Sound.InstanceId);
                Assert.Equal(510, Assert.Single(batch.Items[1].Sound.Notes).Tick);
                Assert.NotSame(other.instrument.Notes[0], batch.Items[1].Sound.Notes[0]);
            }
            if (mode == "failure") await Assert.ThrowsAsync<IOException>(Run);
            else if (mode == "silent") await Assert.ThrowsAsync<InstrumentBatch.SilentClipException>(Run);
            else if (mode == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
            else await Run();
            Assert.Equal(new[] { 80, 480 }, ticks);
            Assert.Equal("AA==", first.instrument.StateBase64);
            Assert.Equal("AA==", other.instrument!.StateBase64);
            Assert.Empty(folder.EnumerateFileSystemInfos());
        } finally { folder.Delete(true); }
    }
}
