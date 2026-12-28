#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Render;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

[Collection("UtvDesktop")]
public sealed class LiveInstrumentLoopTests {
    sealed class Trace : IVstInstrumentProcessor {
        internal readonly List<(long Position, int Id, bool On)> Edges = new();
        internal int Resets;
        public void ResetVoices() => Resets++;
        public void Process(long start, int frames, ReadOnlySpan<InstrumentEvent> events,
                ReadOnlySpan<InstrumentAudioBus> inputs, ReadOnlySpan<InstrumentAudioBus> outputs) {
            foreach (var e in events) Edges.Add((start + e.Offset, e.Id, e.On));
            for (int i = 0; i < frames; i++) {
                outputs[0].Channels[0][i] = start + i;
                outputs[0].Channels[1][i] = -start - i;
            }
        }
    }

    [Fact]
    public void EditingTheDraftKeepsUnchangedHeldVoicesAndOnlyUpdatesTheUnrenderedFuture() {
        if (!OperatingSystem.IsWindows()) return;
        var key = Guid.NewGuid().ToString("N");
        using var consumer = new InstrumentStream(key, false);
        using var producer = new InstrumentStream(key, true);
        var trace = new Trace();
        InstrumentNote[] score = [new(0, 0, 5000, 52, .4f), new(1, 0, 5000, 54, .5f)];
        var clock = new InstrumentClock(44100, 0, [new(0, 0, 120, 4, 4)]);
        var request = new InstrumentStreamRequest(6, 0, 30000, score, clock, Ahead: 512, Interactive: true);
        using (var writer = new InstrumentStreamWriter(producer, trace, request)) {
            writer.Start();
            writer.UpdateScore(6, [new(0, 0, 8000, 54, .5f), new(1, 0, 1700, 66, .8f)]);
            writer.UpdateScore(5, []); // stale edit targeting an old generation
            var samples = new float[1024];
            Assert.Equal(512, consumer.Read(6, 0, samples));
            Assert.True(SpinWait.SpinUntil(() => consumer.BufferedFrames(6) >= 512, 5000));
        }
        Assert.Equal(new[] { (0L, 0, true), (0L, 1, true), (512L, 0, false), (512L, 2, true) }, trace.Edges);
        Assert.Equal(0, trace.Resets);
    }

    [Fact]
    public void EditingCoincidentKeysKeepsTheFirstVoiceAndTheOtherChannel() {
        if (!OperatingSystem.IsWindows()) return;
        var key = Guid.NewGuid().ToString("N");
        using var consumer = new InstrumentStream(key, false);
        using var producer = new InstrumentStream(key, true);
        var trace = new Trace();
        InstrumentNote[] score = [new(0, 0, 5000, 54, .4f), new(1, 0, 4800, 54, .8f), new(2, 0, 5000, 54, .6f, 3)];
        var clock = new InstrumentClock(44100, 0, [new(0, 0, 120, 4, 4)]);
        var request = new InstrumentStreamRequest(1, 0, 30000, score, clock, Ahead: 512, Interactive: true);
        using (var writer = new InstrumentStreamWriter(producer, trace, request)) {
            writer.Start();
            writer.UpdateScore(1, [score[2], score[0], score[1]]);
            writer.UpdateScore(1, [score[2], score[0]]);
            Assert.Equal(512, consumer.Read(1, 0, new float[1024]));
            Assert.True(SpinWait.SpinUntil(() => consumer.BufferedFrames(1) >= 512, 5000));
        }
        Assert.Equal(new[] { (0L, 0, true), (0L, 1, true), (0L, 2, true), (512L, 1, false) }, trace.Edges);
    }

    [Fact]
    public void LiveKeysReleaseEvenAcrossLoopsShorterThanTheMinimumTapTime() {
        var trace = new Trace();
        var source = new InstrumentPreviewSource(trace) { Streaming = true };
        var bus = new InstrumentAudioBus[] { new([new float[128], new float[128]]) };
        source.Press(62, 99);
        source.Release(62);
        for (int i = 0; i < 60; ++i) ((IVstInstrumentProcessor)source).Process(11025, 128, default, default, bus);
        Assert.Equal(2, trace.Edges.Count);
        Assert.True(trace.Edges[0].On);
        Assert.False(trace.Edges[1].On);
        Assert.Equal(trace.Edges[0].Id, trace.Edges[1].Id);
    }

    [Fact]
    public void RehearsalLoopsToTheLastBeatWithoutTheReleaseAllowance() {
        var project = OpenUtau.Core.Format.Ustx.Create();
        var part = LocalSynth.Clip(project, 480);
        Assert.Equal(1440, PlaybackManager.RepeatEnd(project, part));
        part.instrument!.Notes[0].Length = 980;
        part.Load(project);
        Assert.Equal(1920, PlaybackManager.RepeatEnd(project, part));
        part.trim = part.Duration - 700;
        part.Load(project);
        Assert.Equal(1180, PlaybackManager.RepeatEnd(project, part));
    }

    [Fact]
    public void UnalignedSeamReleasesBeforeChaseWithNoReinitializationOrLostOutputFrames() {
        if (!OperatingSystem.IsWindows()) return;
        var project = OpenUtau.Core.Format.Ustx.Create();
        var loop = new PlaybackLoop(153, 586, 3);
        const int start = 511;
        var plan = Assert.Single(LiveInstrumentPlan.Capture(project, [LocalSynth.Clip(project)])) with {
            Loop = loop,
            Notes = [new(1, 30, 700, 61, .9f), new(2, 153, 586, 61, .5f), new(3, 300, 350, 61, .7f)],
        };
        var key = Guid.NewGuid().ToString("N");
        using var ring = new InstrumentStream(key, false);
        using var producer = new InstrumentStream(key, true);
        var trace = new Trace();
        var request = new InstrumentStreamRequest(1, start, loop.End, plan.Notes, plan.Clock, Loop: loop);
        using (var writer = new InstrumentStreamWriter(producer, trace, request)) writer.Start();
        Assert.Equal(0, trace.Resets);
        Assert.Equal(new[] { (511L, 1, true), (511L, 2, true),
            (153L, 1, false), (153L, 2, false), (153L, 1, true), (153L, 2, true),
            (300L, 3, true), (350L, 3, false) }, trace.Edges.Take(8));
        var source = new LiveInstrumentSource(plan, ring, 1, start);
        var master = new MasterAdapter(new LoopingSource(new WaveMix([source]), loop));
        master.SetPosition(2 * start);
        var samples = new float[2500 * 2];
        int done = 0;
        foreach (int frames in new[] { 63, 128, 512, 1100, 697 }) {
            Assert.Equal(frames * 2, master.Read(samples, done * 2, frames * 2));
            done += frames;
            Assert.Equal(loop.MapFrame(start + done) * 2, master.Position);
        }
        for (int i = 0; i < done; i++) {
            int expected = loop.MapFrame(start + i);
            Assert.Equal((float)expected, samples[2 * i]);
            Assert.Equal((float)-expected, samples[2 * i + 1]);
        }
        Assert.Equal(0, source.Underruns);
    }

    sealed class Audio : ISignalSource {
        internal bool Ready;
        internal int Calls;
        public bool IsReady(int position, int count) => position >= 14 || Ready;
        public int Mix(int position, float[] buffer, int index, int count) {
            Calls++;
            if (position == 4) buffer[index] += 1;
            return 5;
        }
    }

    [Fact]
    public void PendingSynthesisOnTheOtherSideOfALoopNeverPartiallyConsumesTheFirstBlock() {
        var audio = new Audio();
        var master = new MasterAdapter(new LoopingSource(audio, new(2, 10, 0)));
        master.SetPosition(14);
        var data = new float[40];
        Assert.Equal(40, master.Read(data, 0, 40));
        Assert.True(master.IsWaiting);
        Assert.Equal(14, master.Position);
        Assert.Equal(0, audio.Calls);
        audio.Ready = true;
        Assert.Equal(40, master.Read(data, 0, 40));
        Assert.False(master.IsWaiting);
        Assert.Equal(6, master.Position);
        Assert.Equal(4, audio.Calls);
        Assert.Equal(1f, data[6]);
        Assert.Equal(1f, data[22]);
        Assert.Equal(1f, data[38]);
        Assert.Equal(3f, data.Sum());
    }

    [Fact]
    public void ARealLoopIncludesAnInstrumentThatEndedBeforeTheInitialPlayhead() {
        using var synth = new LocalSynth();
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false);
        var project = OpenUtau.Core.Format.Ustx.Create();
        var part = LocalSynth.Clip(project, 0, synth.Entry.Uid);
        part.trim = part.Duration - 100;
        part.Load(project);
        Assert.Equal(100, part.Duration);
        project.parts.Add(part);
        var rack = new LiveInstrumentRack();
        CancellationTokenSource handle = null!;
        try {
            using var lifetime = RenderCancellationLease.Replace(ref handle);
            var result = RenderEngine.RenderPlayback(project, lifetime, 117, 120, -1, e => throw e, rack: rack, loopStart: 0);
            var master = result!.Item1;
            Assert.NotNull(master.Loop);
            var key = LiveSound.For(project, part);
            int pid = rack.Status(key).Pid;
            Assert.True(pid > 0);
            var output = new float[2 * 1024];
            Assert.Equal(output.Length, master.Read(output, 0, output.Length));
            int silence = LiveInstrumentPlan.Frame(project.timeAxis, 120) - LiveInstrumentPlan.Frame(project.timeAxis, 117);
            Assert.True(output.AsSpan(0, silence * 2).IndexOfAnyExcept(0f) < 0);
            Assert.True(output.Max(Math.Abs) > .001);
            Assert.Equal(2 * (1024 - silence), master.Position);
            Assert.Equal((pid, 0, false), rack.Status(key));
        } finally {
            RenderCancellationLease.Retire(ref handle);
            rack.ClearAsync().GetAwaiter().GetResult();
        }
    }
}
