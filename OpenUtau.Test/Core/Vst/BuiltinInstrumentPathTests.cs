#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

public class BuiltinInstrumentPathTests {
    static UInstrumentClip Clip(string uid) => new() {
        PluginUid = uid, PluginName = "Local", Live = true,
        Notes = { new UInstrumentNote { Tick = 0, Length = 480, Key = 36, Velocity = 90 } }
    };

    [Fact]
    public async Task SharedMonitorDoesNotOpenAnExternalProcessOrRequireAnEditor() {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var project = OpenUtau.Core.Format.Ustx.Create();
        await using var session = await InstrumentAudition.OpenAsync(Clip(BuiltinInstruments.Piano),
            project, 0, ct, InstrumentOutput.SharedMemory);
        Assert.Equal(Environment.ProcessId, session.ProcessId);
        Assert.False(await session.OpenEditorAsync(ct));
        await session.PressAsync(60, 103, ct);
        var seq = await session.RenderBlockAsync(512, ct);
        var samples = new float[1024];
        Assert.True(session.Monitor!.TryRead(seq, samples, out var block));
        Assert.Equal(512, block.Frames);
        Assert.True(samples.Any(x => Math.Abs(x) > .001));
        await session.ReleaseAsync(60, ct);
        await session.StopAsync(ct);
        Assert.Null(await session.CaptureAsync(ct));
        Assert.Equal(0, await session.RenderBlockAsync(512, ct));
    }

    [Theory]
    [InlineData(BuiltinInstruments.Piano)]
    [InlineData(BuiltinInstruments.Electric)]
    [InlineData(BuiltinInstruments.Bass)]
    [InlineData(BuiltinInstruments.Pad)]
    [InlineData(BuiltinInstruments.Drums)]
    public async Task MatchingLiveFreezeAndExportWithNoPlugin(string uid) {
        var folder = Directory.CreateTempSubdirectory("utv-synth-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var rack = new LiveInstrumentRack();
        try {
            var project = OpenUtau.Core.Format.Ustx.Create();
            var clip = Clip(uid);
            var part = new UWavePart { trackNo = 0, instrument = clip };
            project.parts.Add(part);
            part.Load(project);
            project.ValidateFull();
            var plan = Assert.Single(LiveInstrumentPlan.Capture(project, [part]));
            var offline = await InstrumentRender.RenderSnapshot(plan, ct);
            var file = await InstrumentRender.RunAsync(clip, project.timeAxis, 0, folder.FullName, ct);
            Assert.Null(file.Stats.State);
            using var wave = new WaveFileReader(file.Wave);
            var frozen = new float[4096];
            wave.ReadExactly(System.Runtime.InteropServices.MemoryMarshal.AsBytes(frozen.AsSpan()));
            var live = await rack.PrepareAsync(plan, 0, ct);
            Assert.Equal(Environment.ProcessId, rack.Status(plan.Sound).Pid);
            var a = new float[4096];
            var b = new float[4096];
            Assert.Equal(a.Length, live.Mix(0, a, 0, a.Length));
            Assert.Equal(b.Length, offline.Mix(0, b, 0, b.Length));
            Assert.True(a.Any(x => Math.Abs(x) > .001));
            Assert.Equal(0, live.Underruns);
            Assert.Equal(a, b);
            Assert.Equal(a, frozen);
            live.Retire();
        } finally {
            await rack.ClearAsync();
            folder.Delete(true);
        }
    }
}
