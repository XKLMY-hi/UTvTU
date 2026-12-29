#nullable enable
using System;
using System.IO;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

// Register the explicitly configured local instrument in memory only. No scan or
// change to the user's catalogue. Used in the serialized desktop collection.
internal sealed class LocalSynth : IDisposable {
    internal readonly VstPluginEntry Entry;
    readonly VstPluginEntry? previous;
    readonly Dictionary<string, VstPluginEntry> catalogue;

    public LocalSynth() {
        string? path = Environment.GetEnvironmentVariable("UTVTU_TEST_SYNTH");
        string? uid = Environment.GetEnvironmentVariable("UTVTU_TEST_SYNTH_UID");
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(uid))
            Assert.Skip("Configure a local VST3 instrument.");
        Entry = new() { Uid = uid!, Path = path!, Type = VstPluginType.VST3, Role = VstPluginRole.Instrument, Name = "Synth" };
        var field = typeof(VstPluginRegistry).GetField("_entries", BindingFlags.NonPublic | BindingFlags.Instance);
        catalogue = (Dictionary<string, VstPluginEntry>)field!.GetValue(VstPluginRegistry.Inst)!;
        catalogue.TryGetValue(Entry.Uid, out previous);
        catalogue[Entry.Uid] = Entry;
    }

    public void Dispose() {
        if (previous == null) catalogue.Remove(Entry.Uid);
        else catalogue[Entry.Uid] = previous;
    }

    internal static UWavePart Clip(UProject project, int tick = 0, string uid = "test") {
        var part = new UWavePart {
            trackNo = 0, position = tick, name = "Synth",
            instrument = new UInstrumentClip {
                PluginUid = uid, PluginName = "Synth", Live = true,
                Notes = { new UInstrumentNote { Key = 66, Length = 960, Velocity = 83 } },
            },
        };
        part.Load(project);
        return part;
    }
}

[Collection("UtvDesktop")]
public sealed class LiveInstrumentSourceTests {
    readonly UProject project = OpenUtau.Core.Format.Ustx.Create();

    [Fact]
    public void ClipsWithSameSoundShareOneClockAndUniqueVoicesButKeepEnvelopesIndependent() {
        var a = LocalSynth.Clip(project, 480);
        var b = LocalSynth.Clip(project, 720);
        b.instrument!.Notes[0].Channel = 16;
        var plan = Assert.Single(LiveInstrumentPlan.Capture(project, [a, b]));
        Assert.Equal(22050, plan.First);
        Assert.Equal(33075, plan.Notes[1].Start);
        Assert.Equal(15, plan.Notes[1].Channel);
        Assert.Equal(83f / 127, plan.Notes[1].Velocity);
        Assert.NotEqual(plan.Notes[0].Id, plan.Notes[1].Id);
        Assert.Equal(2, LiveInstrumentPlan.Capture(project, [a, b], b).Length);
        b.instrument.StateBase64 = "AAAA";
        Assert.Equal(2, LiveInstrumentPlan.Capture(project, [a, b]).Length);
        b.instrument.StateBase64 = null;
        b.skip = 240;
        b.fadein = 120;
        b.fadeout = 240;
        b.Load(project);
        var plans = LiveInstrumentPlan.Capture(project, [a, b]);
        Assert.Equal(2, plans.Length);
        Assert.Equal(33075, plans[1].Notes[0].Start);
        Assert.Equal(66150, plans[1].Notes[0].End);
        Assert.Equal(5512, plans[1].FadeIn);
        Assert.Equal(11025, plans[1].FadeOut);
        Assert.Same(project.tracks[0], plans[1].Sound.Track);
        project.tempos[0].bpm = 60;
        project.ValidateFull();
        Assert.Equal(44100, Assert.Single(LiveInstrumentPlan.Capture(project, [a])).First);
    }

    [Fact]
    public void ShortBuffersStayInTimeAndFadeOnlyTheStarvedInstrument() {
        if (!OperatingSystem.IsWindows()) return;
        var plan = Assert.Single(LiveInstrumentPlan.Capture(project, [LocalSynth.Clip(project)]));
        var key = Guid.NewGuid().ToString("N");
        using var ring = new InstrumentStream(key, false);
        using var producer = new InstrumentStream(key, true);
        producer.Begin(1, 0);
        var source = new LiveInstrumentSource(plan, ring, 1);
        var samples = Enumerable.Repeat(.5f, 2 * 80).ToArray();
        producer.Write(1, 0, samples);
        var mix = Enumerable.Repeat(.375f, 2 * 180 + 7).ToArray();
        Assert.Equal(360, source.Mix(0, mix, 5, 360));
        Assert.Equal(.875f, mix[5]);
        Assert.InRange(mix[165], .8f, .875f);
        Assert.Equal(.375f, mix[364]);
        Assert.Equal(.375f, mix[365]);
        Assert.Equal(1, source.Underruns);
        Assert.Equal(180, producer.Requested(1));
        producer.Write(1, 180, samples);
        Array.Clear(mix);
        Assert.Equal(520, source.Mix(360, mix, 0, 160));
        Assert.InRange(mix[0], 0.001f, .1f);
        Assert.Equal(.5f, mix[159]);
        Assert.Equal(1, source.Underruns);
        source.Retire();
        Assert.Equal(int.MaxValue, producer.Requested(1));
    }

    [Fact]
    public void OddCallbackSizesAndFadesMatchTheIndependentSnapshotWithoutAllocation() {
        if (!OperatingSystem.IsWindows()) return;
        var plan = Assert.Single(LiveInstrumentPlan.Capture(project,
            [LocalSynth.Clip(project)])) with { First = 10, End = 110, FadeIn = 12, FadeOut = 20 };
        var key = Guid.NewGuid().ToString("N");
        using var ring = new InstrumentStream(key, false);
        using var producer = new InstrumentStream(key, true);
        var samples = Enumerable.Range(0, 200).Select(i => (i + 1) * .001f).ToArray();
        var source = new LiveInstrumentSource(plan, ring, 7);
        var reference = new LiveInstrumentSource(plan, samples);
        var mix = new float[256];
        var expected = new float[256];
        Assert.Equal(220, reference.Mix(0, expected, 4, 246));
        producer.Begin(7, 10);
        producer.Write(7, 10, samples);
        int end = 0;
        for (int i = 0; i < 245; i += 7) end = source.Mix(i, mix, 4 + i, 7);
        Assert.Equal(220, end);
        Assert.Equal(expected, mix);
        Assert.Equal(0, mix[24]);
        Assert.Equal(0, mix[223]);
        Assert.Equal(samples[87], mix[111]);
        Assert.Equal(0, source.Underruns);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 4096; ++i) {
            producer.Begin(7, 10);
            producer.Write(7, 10, samples);
            source.Mix(0, mix, 4, 246);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }

    [Fact]
    public async Task PlainUstxReceivesIndependentAudioWhileTheWorkingDocumentStaysLive() {
        using var synth = new LocalSynth();
        var folder = Directory.CreateTempSubdirectory("utv-live-copy-");
        try {
            var part = LocalSynth.Clip(project, 240, synth.Entry.Uid);
            part.fadein = 11;
            part.trim = 41;
            part.Load(project);
            project.parts.Add(part);
            var destination = Path.Combine(folder.FullName, "交付.ustx");
            await UstxCompatibility.ExportCleanUstxAsync(destination, project);
            Assert.DoesNotContain("instrument:", await File.ReadAllTextAsync(destination));
            var copy = UstxCompatibility.Load(destination);
            var audio = Assert.IsType<UWavePart>(Assert.Single(copy.parts));
            await audio.Peaks;
            Assert.Null(audio.instrument);
            Assert.True(audio.Samples.Any(v => Math.Abs(v) > .0001f));
            Assert.Equal((240, 11, 41), (audio.position, audio.fadein, audio.trim));
            Assert.False(Path.IsPathRooted(audio.relativePath));
            Assert.StartsWith("交付.instruments", audio.relativePath);
            Assert.Empty(part.FilePath);
            Assert.True(part.IsLiveInstrument);
            Assert.Null(part.Samples);
            Assert.Null(part.instrument!.StateBase64);
        } finally { folder.Delete(true); }
    }

    [Fact]
    public async Task StalePlainUstxCopyDoesNotReplaceTheDestinationOrLeaveAnAudioFolder() {
        using var synth = new LocalSynth();
        var folder = Directory.CreateTempSubdirectory("utv-stale-copy-");
        try {
            project.parts.Add(LocalSynth.Clip(project, 240, synth.Entry.Uid));
            string path = Path.Combine(folder.FullName, "prior.ustx");
            await File.WriteAllTextAsync(path, "previous");
            await Assert.ThrowsAsync<MessageCustomizableException>(() =>
                UstxCompatibility.ExportCleanUstxAsync(path, project, () => false));
            Assert.Equal("previous", await File.ReadAllTextAsync(path));
            Assert.Empty(folder.EnumerateDirectories());
            Assert.Single(folder.EnumerateFiles());
        } finally { folder.Delete(true); }
    }

    [Fact]
    public async Task IndependentOfflineSnapshotIncludesLeadingSilenceAndReleaseAndUsesNoProjectMedia() {
        using var synth = new LocalSynth();
        var part = LocalSynth.Clip(project, 480, synth.Entry.Uid);
        var plan = Assert.Single(LiveInstrumentPlan.Capture(project, [part]));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var source = await InstrumentRender.RenderSnapshot(plan, timeout.Token);
        var mix = new float[plan.End * 2 + 256];
        Assert.Equal(plan.End * 2, source.Mix(0, mix, 0, mix.Length));
        Assert.True(mix.AsSpan(0, 2 * plan.First).IndexOfAnyExcept(0f) < 0);
        Assert.True(mix.All(float.IsFinite));
        Assert.True(mix.Max(Math.Abs) > .001);
        Assert.True(mix.AsSpan(plan.End * 2).IndexOfAnyExcept(0f) < 0);
        Assert.Null(part.Samples);
        Assert.Empty(part.FilePath);
    }
}
