using System;
using System.Diagnostics;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.Core.SignalChain;

public sealed class TrackBusMixTests(ITestOutputHelper log) {
    sealed class Stereo(float left, float right, int duration = int.MaxValue) : ISignalSource {
        public int Calls;
        public int Resets;
        public bool Ready = true;
        public bool IsReady(int position, int count) => Ready;
        public void Reset() => Resets++;
        public int Mix(int position, float[] buffer, int index, int count) {
            Calls++;
            int end = Math.Min(duration, position + count);
            for (int i = position; i < end; ++i) buffer[index + i - position] += (i & 1) == 0 ? left : right;
            return end;
        }
    }

    static TrackBusMix.Input Feed(ISignalSource source, TrackRouting routing) {
        var track = new UTrack { Routing = routing };
        return new TrackBusMix.Input(track, source, routing);
    }

    [Theory]
    [InlineData(0, 256)]
    [InlineData(1, 257)]
    [InlineData(6, 137)]
    public void GroupVectorBalanceAndSendsHandleOddBlocksAndNeverReturnTheDryInput(int position, int count) {
        var group = UMixBus.Create("Band", MixBusKind.Group) with { GainDb = -3, Pan = 40 };
        var echo = UMixBus.Create("Echo", MixBusKind.Delay);
        var room = UMixBus.Create("Room", MixBusKind.Reverb);
        var route = TrackRouting.Direct.Output(group.Id).Send(room.Id, -9.5).Send(echo.Id, 0);
        var dest = new float[count + 4];
        var mix = new TrackBusMix([Feed(new Stereo(.25f, -.125f), route)], new([group, room, echo]));
        mix.Mix(position, dest, 2, count);
        float g = (float)Math.Pow(10, -.15);
        for (int j = 0; j < count; j++) {
            bool left = ((position + j) & 1) == 0;
            Assert.Equal(left ? .25f * g * (float)Math.Cos(.2 * Math.PI) : -.125f * g, dest[j + 2], 6);
        }
        Assert.Equal(0, dest[1]);
        Assert.Equal(0, dest[^2]);
        var bus = mix.ReadAndResetChannels(group.Id);
        Assert.Equal(20 * Math.Log10(.25f * g * Math.Cos(.2 * Math.PI)), bus.Left, 4);
        Assert.Equal(20 * Math.Log10(.125f * g), bus.Right, 4);
        Assert.Equal((-60f, -60f), mix.ReadAndResetChannels(group.Id));
        Assert.Equal((-60f, -60f), mix.ReadAndResetChannels(echo.Id));
        Array.Clear(dest);
        mix = new TrackBusMix([Feed(new Stereo(1e-10f, -1e-10f), route)],
            new([group, room with { Solo = true }, echo with { Solo = true }]));
        mix.Mix(position, dest, 2, count);
        Assert.All(dest, sample => Assert.Equal(0, sample));
    }

    [Fact]
    public void GroupBalancesStereoOnceSumsIntoExistingDestinationAndTracksPeak() {
        var group = UMixBus.Create("Vocal", MixBusKind.Group) with { Pan = -100 };
        var route = TrackRouting.Direct.Output(group.Id);
        var a = new Stereo(.5f, -.6f);
        var b = new Stereo(-.125f, .4f);
        var c = new Stereo(.125f, .25f);
        var mix = new TrackBusMix([Feed(a, route), Feed(b, route), Feed(c, TrackRouting.Direct)], new([group]));
        var dest = Enumerable.Repeat(.125f, 269).ToArray();
        Assert.Equal(277, mix.Mix(20, dest, 3, 257));
        for (int i = 0; i < 257; ++i) Assert.Equal((i & 1) == 0 ? .625f : .375f, dest[i + 3], 6);
        Assert.Equal(.125f, dest[2]);
        Assert.Equal(.125f, dest[260]);
        Assert.Equal(20 * Math.Log10(.375), mix.ReadAndResetPeakDb(group.Id), 4);
        Assert.Equal(-60, mix.ReadAndResetPeakDb(group.Id));
        mix.Reconfigure(new([group with { Solo = true }]));
        Array.Clear(dest);
        mix.Mix(300, dest, 0, 256);
        Assert.Equal(.375f, dest[0]);
        Assert.Equal(0, dest[1], 6);
        mix.Reconfigure(new([group with { Muted = true }]));
        Array.Clear(dest);
        mix.Mix(556, dest, 0, 256);
        Assert.Equal(.125f, dest[254]);
        Assert.Equal(.25f, dest[255]);
        Assert.Equal(3, a.Calls);
        b.Ready = false;
        Assert.False(mix.IsReady(812, 256));
    }

    [Fact]
    public void SharedReturnsUseOneRenderPerTrackNoDryDuplicationAndSeeksFlushTails() {
        var group = UMixBus.Create("Voices", MixBusKind.Group) with { GainDb = -6 };
        var echo = UMixBus.Create("Echo", MixBusKind.Delay) with { DelayMs = 10, Feedback = 0, GainDb = 0 };
        var room = UMixBus.Create("Room", MixBusKind.Reverb) with { GainDb = 0 };
        var first = new Stereo(.6f, .2f, 2);
        var second = new Stereo(.1f, .25f, 2);
        var a = Feed(first, TrackRouting.Direct.Output(group.Id).Send(echo.Id, -6).Send(room.Id, -3));
        var b = Feed(second, TrackRouting.Direct.Send(echo.Id, 0));
        var bank = new MixBusBank([group, echo, room]);
        var mix = new TrackBusMix([a, b], bank);
        var dest = new float[4096];
        double gain = Math.Pow(10, -.3);
        Assert.Equal(4096, mix.Mix(0, dest, 0, dest.Length));
        Assert.Equal(1, first.Calls);
        Assert.Equal(1, second.Calls);
        Assert.Equal(.6 * gain + .1, dest[0], 5);
        Assert.Equal(.2 * gain + .25, dest[1], 5);
        Assert.Equal(.6 * gain * gain + .1, dest[882], 5);
        Assert.Equal(.2 * gain * gain + .25, dest[883], 5);
        Assert.Contains(dest.Skip(2100), x => x != 0);
        mix.Reset();
        Array.Clear(dest);
        Assert.True(mix.Mix(4800, dest, 0, dest.Length) <= 4800);
        Assert.Equal(1, first.Resets);
        Assert.All(dest, x => Assert.Equal(0, x));
        // Solo the wet return. It still needs input from the otherwise silent group.
        var wet = new TrackBusMix([a, b], bank.Upsert(echo with { Solo = true }));
        Assert.Equal(884, wet.Mix(0, dest, 0, dest.Length));
        Assert.Equal(0, dest[0]);
        Assert.Equal(.6 * gain * gain + .1, dest[882], 5);
        Assert.All(dest.Skip(884), x => Assert.Equal(0, x));
        var muted = new TrackBusMix([a], bank.Upsert(group with { Muted = true }));
        Array.Clear(dest);
        Assert.Equal(2, muted.Mix(0, dest, 0, dest.Length));
        Assert.All(dest, x => Assert.Equal(0, x));
    }

    [Fact]
    public void NewSendWorksDuringPlaybackAndLevelChangesPreserveTheDelayMemory() {
        var source = new Stereo(.5f, .25f, 514);
        var feed = Feed(source, TrackRouting.Direct);
        var mix = new TrackBusMix([feed], MixBusBank.Empty);
        var echo = UMixBus.Create("Echo", MixBusKind.Delay) with { DelayMs = 10, Feedback = 0, GainDb = 0 };
        var dest = new float[2048];
        mix.Mix(0, dest, 0, 256);
        feed.Owner.Routing = TrackRouting.Direct.Send(echo.Id, 0);
        mix.Reconfigure(new([echo]));
        mix.Mix(256, dest, 256, 256);
        mix.Reconfigure(new([echo with { GainDb = -6 }]));
        mix.Mix(512, dest, 512, 1536);
        Assert.Equal(0, dest[882]);
        Assert.Equal(.5 * Math.Pow(10, -.3), dest[1138], 5);
        Assert.Equal(.25 * Math.Pow(10, -.3), dest[1139], 5);
        Assert.Equal(3, source.Calls);
    }

    [Fact]
    public void EightFeedsTwoSharedEffectsAndOneGroupStayAllocationFree() {
        var group = UMixBus.Create("Voices", MixBusKind.Group);
        var room = UMixBus.Create("Room", MixBusKind.Reverb);
        var echo = UMixBus.Create("Echo", MixBusKind.Delay);
        var route = TrackRouting.Direct.Output(group.Id).Send(room.Id, -12).Send(echo.Id, -10);
        var feeds = Enumerable.Range(0, 8).Select(_ => Feed(new Stereo(.01f, -.005f), route)).ToArray();
        var mix = new TrackBusMix(feeds, new([group, room, echo]));
        var output = new float[256];
        for (int i = 0; i < 128; ++i) mix.Mix(i * 256, output, 0, 256);
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        long started = Stopwatch.GetTimestamp();
        for (int i = 0; i < 4096; ++i) {
            Array.Clear(output);
            mix.Mix(i * 256, output, 0, 256);
        }
        var elapsed = Stopwatch.GetElapsedTime(started);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
        log.WriteLine($"Mix bus 8x128, 2 returns, 4096 callbacks, mean {elapsed.TotalMicroseconds/4096:F2}us allocated={allocated}B");
        Assert.Equal(0, allocated);
        Assert.All(feeds, f => Assert.Equal(4224, ((Stereo)f.Source).Calls));
        Assert.All(output, x => Assert.True(float.IsFinite(x)));
    }
}
