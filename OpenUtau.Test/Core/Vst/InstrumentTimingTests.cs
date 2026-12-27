using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

public class InstrumentTimingTests {
    static UWavePart Add(UProject project, int position, string plugin = "A", string sound = "AA==") {
        var clip = new UInstrumentClip {
            PluginUid = plugin, StateBase64 = sound, Notes = { new UInstrumentNote { Length = 480 } },
        };
        var part = new UWavePart { position = position, instrument = clip };
        project.parts.Add(part);
        clip.FrozenTiming = InstrumentTiming.Capture(project.timeAxis, project.resolution, position, clip);
        Assert.NotNull(clip.FrozenTiming);
        return part;
    }

    [Fact]
    public void ClockUsesTheOriginalUntrimmedOriginAndIgnoresUnrelatedChanges() {
        var project = OpenUtau.Core.Format.Ustx.Create();
        var part = Add(project, 480);
        var after = Add(project, 4800);
        var clip = part.instrument!;
        Assert.Equal(clip.FrozenTiming, clip.Copy(true).FrozenTiming);
        part.skip = 240;
        part.position += 240;
        project.tempos.Add(new UTempo(4800, 72));
        project.timeAxis.BuildSegments(project);
        Assert.Same(after, Assert.Single(InstrumentTiming.StaleClips(project)));
        project.tempos.Add(new UTempo(600, 96));
        project.tempos.Add(new UTempo(720, 120));
        project.tempos.Sort((a, b) => a.position.CompareTo(b.position));
        project.timeAxis.BuildSegments(project);
        Assert.True(InstrumentTiming.NeedsUpdate(project, part));
        part.position = 1280;
        Assert.False(InstrumentTiming.NeedsUpdate(project, part));
        part.position = 4800;
        Assert.True(InstrumentTiming.NeedsUpdate(project, part));
        clip.FrozenTiming = null;
        Assert.False(InstrumentTiming.NeedsUpdate(project, part));
        clip.FrozenTiming = "unknown-version";
        Assert.False(InstrumentTiming.NeedsUpdate(project, part));
        Assert.False(InstrumentTiming.NeedsUpdate(project, new UWavePart()));
    }

    [Fact]
    public void MeterInTheTailInvalidatesOnlyTheClipsWhoseTransportChanges() {
        var project = OpenUtau.Core.Format.Ustx.Create();
        var first = Add(project, 0);
        var later = Add(project, 7680);
        project.timeSignatures.Add(new UTimeSignature(1, 3, 4));
        project.timeSignatures.Add(new UTimeSignature(2, 4, 4));
        project.timeAxis.BuildSegments(project);
        Assert.True(InstrumentTiming.NeedsUpdate(project, first));
        Assert.False(InstrumentTiming.NeedsUpdate(project, later));
        project.timeSignatures.RemoveRange(1, 2);
        project.timeAxis.BuildSegments(project);
        Assert.Empty(InstrumentTiming.StaleClips(project));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefreshKeepsEachPresetAcrossDifferentPluginsAndDropsIncompleteBatches(bool fail) {
        var project = OpenUtau.Core.Format.Ustx.Create();
        var first = Add(project, 0);
        var second = Add(project, 1000, "B", "AQ==");
        project.tempos[0].bpm = 90;
        project.timeAxis.BuildSegments(project);
        var folder = Directory.CreateTempSubdirectory();
        try {
            Task<InstrumentRender.Result> Render(UInstrumentClip clip, int tick, CancellationToken token) {
                var original = (tick == 0 ? first : second).instrument!;
                Assert.Equal(original.StateBase64, clip.StateBase64);
                Assert.Equal(original.PluginUid, clip.PluginUid);
                Assert.NotSame(original.Notes, clip.Notes);
                if (fail && tick > 0) throw new IOException();
                var path = Path.Combine(folder.FullName, tick + ".wav");
                File.WriteAllBytes(path, new byte[] { 1, 2 });
                var report = new InstrumentRender.Report("Ag==", 1, 2, 3, 4, 5, 0, 0, 100, .5f);
                return Task.FromResult(new InstrumentRender.Result(path, report));
            }
            async Task Run() {
                using var batch = await InstrumentBatch.RefreshAsync(project, InstrumentTiming.StaleClips(project),
                    Render, null, CancellationToken.None);
                Assert.Equal(new[] { "AA==", "AQ==" }, batch.Items.Select(i => i.Sound.StateBase64));
            }
            if (fail) await Assert.ThrowsAsync<IOException>(Run);
            else await Run();
            Assert.Empty(Directory.EnumerateFiles(folder.FullName));
            Assert.Equal(2, InstrumentTiming.StaleClips(project).Count);
        } finally {
            folder.Delete(true);
        }
    }
}
