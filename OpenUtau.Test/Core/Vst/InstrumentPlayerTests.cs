using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.Core.Vst {
    public class InstrumentPlayerTests {
        [Fact]
        public void MidiImportKeepsOverlappingNotesAndScalesTicks() {
            var path = System.IO.Path.GetTempFileName();
            try {
                System.IO.File.WriteAllBytes(path,new byte[] {
                    77,84,104,100,0,0,0,6,0,0,0,1,0,96,
                    77,84,114,107,0,0,0,20,0,144,60,80,0,145,67,100,
                    96,128,60,0,0,129,67,0,0,255,47,0
                });
                var notes = OpenUtau.Core.Ustx.UInstrumentClip.ImportMidi(path,480);
                Assert.Equal(2,notes.Count);
                Assert.All(notes,n => Assert.Equal((0,480),(n.Tick,n.Length)));
                Assert.Equal((67,100,2),(notes[1].Key,notes[1].Velocity,notes[1].Channel));
            } finally { System.IO.File.Delete(path); }
        }

        [Avalonia.Headless.XUnit.AvaloniaFact]
        public void EditorBindsToAnIndependentNoteList() {
            var project = new OpenUtau.Core.Ustx.UProject();
            var wave = new OpenUtau.Core.Ustx.UWavePart { instrument = new OpenUtau.Core.Ustx.UInstrumentClip {
                Notes = { new OpenUtau.Core.Ustx.UInstrumentNote() }
            } };
            var view = new OpenUtau.App.Views.InstrumentDialog(project,wave);
            var grid = Avalonia.Controls.ControlExtensions.FindControl<Avalonia.Controls.DataGrid>(view,"Notes");
            var note = grid.ItemsSource.Cast<OpenUtau.Core.Ustx.UInstrumentNote>().Single();
            note.Key = 66;
            Assert.Equal(60,wave.instrument.Notes[0].Key);
        }

        sealed class Probe : IVstInstrumentProcessor {
            internal readonly List<(long Sample,int Id,bool On)> Events = new();
            internal int Resets;
            internal int Blocks;
            public void ResetVoices() => Resets++;
            public void Process(long samplePosition,int frames,ReadOnlySpan<InstrumentEvent> events,
                    ReadOnlySpan<InstrumentAudioBus> inputs,ReadOnlySpan<InstrumentAudioBus> outputs) {
                Blocks++;
                Assert.True(inputs.IsEmpty);
                foreach (var e in events) {
                    Assert.InRange(e.Offset,0,frames-1);
                    Events.Add((samplePosition+e.Offset,e.Id,e.On));
                    if (e.On && !outputs.IsEmpty)
                        outputs[0].Channels[e.Channel][e.Offset] = e.Velocity;
                }
            }
        }

        static readonly InstrumentNote[] score = {
            new(1,0,64,60,0.5f), new(2,32,96,60,0.75f), new(3,64,127,60,1)
        };

        [Fact]
        public void PlaybackAndExportProduceTheSameEventsAcrossBlockSizes() {
            var playback = new Probe();
            var export = new Probe();
            var player = new InstrumentPlayer(playback,score);
            for (int i=0;i<4;i++) player.Process(i*64,64,default,default);
            new InstrumentPlayer(export,score.Reverse()).Process(0,256,default,default);
            Assert.Equal(4,playback.Blocks);
            Assert.Equal(new[] { (0L,1,true),(32L,2,true),(64L,1,false),(64L,3,true),
                (96L,2,false),(127L,3,false) },playback.Events);
            Assert.Equal(playback.Events,export.Events);
        }

        [Fact]
        public void SeekAndLoopResetVoicesAndChaseHeldNotes() {
            var probe = new Probe();
            var player = new InstrumentPlayer(probe,score);
            player.Process(0,16,default,default);
            player.Process(64,16,default,default);
            player.Process(32,16,default,default);
            player.Stop();
            Assert.Equal(3,probe.Resets);
            Assert.Equal(new[] { (0L,1,true),(64L,2,true),(64L,3,true),(32L,1,true),(32L,2,true) },probe.Events);
        }

        [Fact]
        public void AnInstrumentCanProduceAudioWithoutAnInputBus() {
            var player = new InstrumentPlayer(new Probe(),new[] { new InstrumentNote(7,107,110,48,0.75f,1) });
            var channels = new[] { new float[16],new float[16] };
            player.Process(100,16,default,new[] { new InstrumentAudioBus(channels) });
            Assert.Equal(0.75f,channels[1][7]);
            Assert.Equal(0f,channels[0][7]);
        }

        [Fact]
        public void InterleavedChordsKeepEventOrderAndDoNotReorderTheSource() {
            var notes = Enumerable.Range(0, 1500).Select(i =>
                new InstrumentNote(i, i / 12 * 64, i / 12 * 64 + (i % 3 + 1) * 64, 40 + i % 12, .85f))
                .Reverse().ToArray();
            var probe = new Probe();
            var player = new InstrumentPlayer(probe, notes);
            Assert.Equal(1499, notes[0].Id);
            for (int i = 0; i < 8300; i += 137) player.Process(i, 137, default, default);
            var expected = notes.SelectMany(n => new[] { (Sample: n.Start, n.Id, On: true), (Sample: n.End, n.Id, On: false) })
                .OrderBy(e => e.Sample).ThenBy(e => e.On).ThenBy(e => e.Id).ToArray();
            Assert.Equal(expected, probe.Events);
        }

        [Fact]
        public void InvalidAndDuplicateNotesAreRejectedAtPreparation() {
            Assert.Throws<ArgumentException>(() => new InstrumentPlayer(new Probe(), new[] {
                score[0] with { Id = 0 }, score[1] with { Id = 1 }, score[2] with { Id = 0 }
            }));
            Assert.Throws<ArgumentException>(() => new InstrumentPlayer(new Probe(),new[] { score[0],score[0] }));
            Assert.Throws<ArgumentException>(() => new InstrumentPlayer(new Probe(),new[] { score[0] with { End=0 } }));
            Assert.Throws<ArgumentException>(() => new InstrumentPlayer(new Probe(),new[] { score[0] with { Velocity=float.NaN } }));
        }
    }
}
