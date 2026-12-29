using System;
using System.Linq;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

public class BuiltinSynthTests {
    static InstrumentAudioBus[] Buffers(int frames) =>
        new[] { new InstrumentAudioBus(new[] { new float[frames], new float[frames] }) };

    static float[] Tone(string uid, int key, float velocity) {
        var synth = new BuiltinSynth(uid);
        var bus = Buffers(4096);
        var player = new InstrumentPlayer(synth, new[] { new InstrumentNote(7, 31, 3000, key, velocity) });
        player.Process(0, 4096, default, bus);
        var data = bus[0].Channels[0].ToArray();
        Assert.True(data.Take(31).All(x => x == 0));
        Assert.True(data.All(float.IsFinite));
        player.Stop();
        synth.Process(0, 4096, default, default, bus);
        Assert.True(bus[0].Channels.SelectMany(x => x).All(x => x == 0));
        return data;
    }

    [Fact]
    public void SoundsAreDistinctVelocitySensitiveAndDoNotNeedARegisteredPlugin() {
        var keys = BuiltinInstruments.Sounds.Select(s => s.Uid).ToArray();
        Assert.Equal(5, keys.Distinct().Count());
        Assert.False(BuiltinInstruments.Contains(BuiltinInstruments.Piano + "-unknown"));
        Assert.Throws<ArgumentException>(() => new BuiltinSynth("arbitrary"));
        var blocks = keys.Select(uid => {
            var key = uid == BuiltinInstruments.Drums ? 36 : 60;
            var loud = Tone(uid, key, 1);
            Assert.InRange(loud.Max(x => Math.Abs(x)), .03f, .99f);
            var quiet = Tone(uid, key, .25f);
            Assert.True(quiet.Sum(x => x * x) < loud.Sum(x => x * x) / 4);
            Assert.Equal(loud, Tone(uid, key, 1));
            return loud;
        }).ToArray();
        for (int i = 0; i < blocks.Length; ++i)
            for (int j = i + 1; j < blocks.Length; ++j)
                Assert.False(blocks[i].SequenceEqual(blocks[j]));
    }

    [Fact]
    public void PercussionOneShotsAndHatChokeAreIndependentOfNoteOff() {
        var kit = new BuiltinSynth(BuiltinInstruments.Drums);
        var bus = Buffers(12000);
        kit.Process(0, 12000, new InstrumentEvent[] { new(0, 1, true, 46, 1, 0, 0),
            new(4, 1, false, 46, 0, 0, 0), new(5000, 2, true, 42, 1, 0, 0) }, default, bus);
        var l = bus[0].Channels[0];
        Assert.True(l.Skip(4000).Take(1000).Any(x => Math.Abs(x) > .01f));
        Assert.True(l.Skip(10000).All(x => Math.Abs(x) < .000001f));
        Assert.False(Tone(BuiltinInstruments.Drums, 36, 1).SequenceEqual(Tone(BuiltinInstruments.Drums, 38, 1)));
    }

    [Fact]
    public void ChordsHaveIndependentReleasesAndSteadyProcessingDoesNotAllocate() {
        var synth = new BuiltinSynth(BuiltinInstruments.Pad);
        var bus = Buffers(512);
        var held = new InstrumentEvent[] { new(0, 1, true, 60, 1, 0, 0), new(30, 2, true, 60, .8f, 1, 0),
            new(240, 1, false, 60, 0, 0, 0) };
        synth.Process(0, 512, held, default, bus);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 1; i < 321; i++) synth.Process(i * 512, 512, default, default, bus);
        long extra = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, extra);
        Assert.True(bus[0].Channels[0].Any(x => Math.Abs(x) > .005f));
        synth.Process(0, 512, new InstrumentEvent[] { new(0, 2, false, 60, 0, 1, 0) }, default, bus);
        for (int i = 1; i < 321; i++) synth.Process(i * 512, 512, default, default, bus);
        Assert.True(bus[0].Channels[0].All(x => x == 0));
    }
}
