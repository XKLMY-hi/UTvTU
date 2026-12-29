using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Vst;

public class MidiTakeTests {
    static TimeAxis Clock() {
        var project = Format.Ustx.Create();
        project.tempos.Clear();
        project.tempos.Add(new UTempo { position = 0, bpm = 120 });
        project.tempos.Add(new UTempo { position = 960, bpm = 60 });
        project.timeAxis.BuildSegments(project);
        return project.timeAxis;
    }

    [Fact]
    public void KeepsTheAttackAndLengthAcrossATempoChangeAndClosesHeldKeys() {
        var take = new MidiTake(Clock(), 480);
        take.Receive(-3, 0x90, 51, 91);
        take.Receive(250, 0x99, 60, 71);
        take.Receive(500, 0x9f, 60, 88);
        take.Receive(1000, 0x89, 60, 64);
        var result = take.Finish(1500);
        Assert.Equal(2, result.Count);
        Assert.Equal((240, 480, 10, 71), (result[0].Tick, result[0].Length, result[0].Channel, result[0].Velocity));
        Assert.Equal((480, 480, 16), (result[1].Tick, result[1].Length, result[1].Channel));
        take.Receive(1800, 0x90, 60, 127);
        Assert.Equal(result, take.Finish(2400));
    }

    [Fact]
    public void PedalRetriggerAllNotesOffAndZeroVelocityAreScopedToOneChannel() {
        var take = new MidiTake(Clock(), 0);
        var edges = new List<PlayedKey>();
        void In(int ms, int status, int key, int value) => take.Receive(ms, status, key, value, edges.Add);
        In(0, 0x90, 38, 127);
        In(0, 0x91, 38, 40);
        In(0, 0xb0, 64, 127);
        In(125, 0x90, 38, 0);
        In(125, 0x81, 38, 0);
        Assert.Equal(new PlayedKey(38, 0, 2), edges[2]);
        Assert.Equal(3, edges.Count);
        In(250, 0x90, 38, 90);
        In(300, 0x80, 38, 0);
        In(375, 0xb0, 64, 0);
        In(500, 0x91, 38, 86);
        In(625, 0xb1, 123, 0);
        Assert.Equal(new[] { 240, 120, 120, 120 }, take.Finish(750).Select(n => n.Length));
        Assert.Equal(4, edges.Count(e => e.Velocity == 0));
    }

    [Fact]
    public void OptionalSnapMovesOnlyOnsetsAndInvalidMessagesDoNothing() {
        var take = new MidiTake(Clock(), 0, 120);
        take.Receive(0, 0xf8, 1, 90);
        take.Receive(0, 0x90, -1, 100);
        take.Receive(0, 0x90, 0, 128);
        take.Receive(double.NaN, 0x90, 0, 1);
        take.Receive(65, 0x90, 0, 1);
        take.Receive(115, 0x90, 0, 0);
        take.Receive(250, 0x9f, 127, 127);
        var notes = take.Finish(250);
        Assert.Equal(2, notes.Count);
        Assert.Equal((120, 48), (notes[0].Tick, notes[0].Length));
        Assert.Equal(1, notes[1].Length);
        Assert.All(notes, n => Assert.True(n.IsValid()));
    }

    sealed class Device : IVstInstrumentProcessor {
        public List<InstrumentEvent> Events { get; } = new();
        public void ResetVoices() { }
        public void Process(long position, int frames, ReadOnlySpan<InstrumentEvent> events,
                ReadOnlySpan<InstrumentAudioBus> input, ReadOnlySpan<InstrumentAudioBus> output) {
            foreach (var e in events) Events.Add(e);
        }
    }

    [Fact]
    public void MonitoringTheSamePitchOnTwoChannelsDoesNotStealAKey() {
        var device = new Device();
        var source = new InstrumentPreviewSource(device);
        var block = new float[1024];
        source.Press(36, 112, 10);
        source.Press(36, 56, 16);
        source.Read(block, 0, block.Length);
        Assert.Equal(new[] { 9, 15 }, device.Events.Select(e => e.Channel));
        Assert.Equal(2, device.Events.Select(e => e.Id).Distinct().Count());
        source.Release(36, 16);
        for (int i = 0; i < 14; ++i) source.Read(block, 0, block.Length);
        Assert.Equal(15, Assert.Single(device.Events.Where(e => !e.On)).Channel);
        source.Stop();
        Assert.Equal(9, device.Events[^1].Channel);
        Assert.False(device.Events[^1].On);
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Press(36, 50, 17));
    }
}
