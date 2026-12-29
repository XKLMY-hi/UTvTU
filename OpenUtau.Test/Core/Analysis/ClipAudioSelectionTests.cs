using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using NAudio.Wave;
using OpenUtau.Core.Analysis;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.Core.Analysis;

public class ClipAudioSelectionTests {
    sealed class PaddedPrediction : MidiExtractor<object> {
        public float[] Input;
        protected override int ExpectedSampleRate => 44100;
        protected override List<TranscribedNote> TranscribeWaveform(float[] samples, object options) {
            Input = samples;
            return [new(.125f, 0, false), new(1, 60, true), new(.5f, 61, true)];
        }
        protected override void DisposeManaged() { }
    }

    [Fact]
    public void BothModelsHearOnlyTheSelectedPortionIncludingClipFades() {
        var folder = Directory.CreateTempSubdirectory("analysis-");
        try {
            var project = OpenUtau.Core.Format.Ustx.Create();
            string path = Path.Combine(folder.FullName, "input.wav");
            using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(44100, 2))) {
                // Distinct DC levels make incorrect source offsets observable.
                var samples = new float[44100 * 2 * 2];
                for (int i = 0; i < samples.Length; i += 2) {
                    samples[i] = i / 44100 * .25f;
                    samples[i + 1] = .25f;
                }
                writer.WriteSamples(samples, 0, samples.Length);
            }
            var clip = new UWavePart { FilePath = path, position = 1920, skip = 480, trim = 480, fadein = 240 };
            clip.Load(project);
            Assert.Equal(960, clip.Duration);
            Assert.Equal((1920, 2880), ClipAudioSelection.Intersect(clip, 0, 0));
            var range = ClipAudioSelection.Intersect(clip, 2400, 3600);
            Assert.Equal((2400, 2880), range);
            var audio = ClipAudioSelection.Read(project, clip, range.Start, range.End);
            Assert.Equal(22050, audio.Mono.Length);
            Assert.All(audio.Mono, value => Assert.Equal(.375f, value, 4));
            using var extractor = new PaddedPrediction();
            var result = extractor.Transcribe(project, audio, null, null, null, (_, _) => { });
            Assert.Same(audio.Mono, extractor.Input);
            Assert.Equal((2400, 2880), (result.position, result.End));
            var note = Assert.Single(result.notes);
            Assert.Equal((120, 360), (note.position, note.duration));
            var full = extractor.Transcribe(project, clip, null, null, null, (_, _) => { });
            Assert.Equal(1920, full.position);
            Assert.Equal(44100, extractor.Input.Length);
            Assert.Equal(0f, extractor.Input[0]);
            Assert.Equal(.25f, extractor.Input[12000], 4);
            Assert.Equal(.375f, extractor.Input[^1], 4);
            Assert.Equal(.75f, clip.Samples[^2], 4);
            Assert.Throws<OperationCanceledException>(() =>
                ClipAudioSelection.Read(project, clip, 1920, 2160, new CancellationToken(true)));
            Assert.Throws<ArgumentOutOfRangeException>(() => ClipAudioSelection.Read(project, clip, 480, 960));
        } finally {
            folder.Delete(true);
        }
    }
}
