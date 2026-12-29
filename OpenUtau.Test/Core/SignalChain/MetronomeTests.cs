using System;
using System.Linq;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Core;

[Collection("UtvDesktop")]
public class MetronomeTests {
    sealed class Silence : ISignalSource {
        internal bool Ready;
        public bool IsReady(int position, int count) => Ready;
        public int Mix(int position, float[] buffer, int index, int count) => position + count;
    }

    static float[] Reference(bool accent) {
        var p = Preferences.Default;
        var click = new ToneGenerator(PlaybackManager.GetMetronomeGain());
        var frequency = accent ? p.MetronomeHighFrequency : p.MetronomeLowFrequency;
        click.StartTones(0, (frequency, 5, 10), (frequency + 880, 5, accent ? 10 : 5));
        click.EndTones(frequency, frequency + 880);
        var result = new float[1024];
        click.Mix(0, result, 0, result.Length);
        return result;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CountInMatchesTheOriginalEnvelopeAcrossBuffers(bool accent) {
        var engine = new MetronomeEngine();
        const int start = 253;
        var data = new float[start * 2 + 1024 + 4];
        data[1] = data[^2] = 1;
        engine.PlayClick(accent, start);
        for (int i = 0; i < data.Length - 4; i += 128) {
            int count = Math.Min(128, data.Length - i - 4);
            engine.Mix(i, data, 2 + i, count);
        }
        Assert.Equal(Reference(accent), data[(2 + start * 2)..^2]);
        Assert.True(data[2..(2 + start * 2)].All(v => v == 0));
        Assert.Equal(1, data[1]);
        Assert.Equal(1, data[^2]);
    }

    [Fact]
    public void WaitingForTheBackingDoesNotAdvanceClicksOrContaminateMusicLevels() {
        var project = Format.Ustx.Create();
        var silent = new Silence();
        var master = new MasterAdapter(silent);
        master.BeginMetering();
        var engine = new MetronomeEngine();
        engine.SetEnabled(true, project.timeAxis, 0);
        var read = new PlaybackOverlay(master, engine, 0);
        var actual = new float[1024];
        var waiting = new float[256];
        read.Read(waiting, 0, waiting.Length);
        Assert.True(waiting.All(x => x == 0));
        silent.Ready = true;
        read.Read(actual, 0, 128);
        silent.Ready = false;
        read.Read(waiting, 0, waiting.Length);
        Assert.True(waiting.All(x => x == 0));
        silent.Ready = true;
        read.Read(actual, 128, actual.Length - 128);
        Assert.Equal(Reference(true), actual);
        Assert.Equal(double.NegativeInfinity, master.Levels.TruePeak);
        Assert.Equal(actual.Length, master.Position);
        Assert.Equal(512, master.Waited);
    }

    [Fact]
    public void ScheduledClicksCoverRoundedSeeksAndAllocateNothingOnSteadyPlayback() {
        var project = Format.Ustx.Create();
        project.tempos[0].bpm = 137;
        project.timeAxis.BuildSegments(project);
        var engine = new MetronomeEngine();
        engine.SetEnabled(true);
        // The beat at 137 BPM is at a fractional sample before the rounded seek.
        int tick = 480;
        double ms = project.timeAxis.TickPosToMsPos(tick);
        int position = 2 * (int)Math.Round(ms * AudioSettings.SampleRate / 1000);
        engine.StartPlayback(project.timeAxis, tick);
        var data = new float[1024];
        engine.Mix(position, data, 0, data.Length);
        Assert.Equal(Reference(false), data);
        engine.Wrap(0);
        Array.Clear(data);
        engine.Mix(0, data, 0, data.Length);
        Assert.Equal(Reference(true), data);
        int nonempty = 0;
        long initial = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 4096; ++i) {
            Array.Clear(data);
            engine.Mix(data.Length + i * 256, data, 0, 256);
            if (data[128] != 0) ++nonempty;
        }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - initial;
        Assert.Equal(0, bytes);
        Assert.True(nonempty >= 20);
    }

    [Fact]
    public void MutingTheClickStopsPendingTailsAndChangesAreUsedOnTheNextBeat() {
        int original = Preferences.Default.MetronomeVolume;
        int frequency = Preferences.Default.MetronomeHighFrequency;
        try {
            var engine = new MetronomeEngine();
            var data = new float[1024];
            engine.PlayClick(true);
            engine.Mix(0, data, 0, 32);
            engine.SetEnabled(false);
            Array.Clear(data);
            engine.Mix(32, data, 0, data.Length);
            Assert.True(data.All(x => x == 0));
            Preferences.Default.MetronomeVolume = 37;
            Preferences.Default.MetronomeHighFrequency = 1470;
            engine.PlayClick(true);
            engine.Mix(0, data, 0, data.Length);
            Assert.Equal(Reference(true), data);
        } finally {
            Preferences.Default.MetronomeVolume = original;
            Preferences.Default.MetronomeHighFrequency = frequency;
        }
    }
}
