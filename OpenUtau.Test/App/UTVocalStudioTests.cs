#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Export;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.UTVocal;
using OpenUtau.Core.Vst;
using OpenUtau.Test.TestSupport;
using OpenUtau.Test.Core.Vst;
using Xunit;

namespace OpenUtau.Test.App;

public partial class UTVocalTests {
    // The two sources occupy different time ranges so a file containing only one cannot pass.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LocalVoiceAndInstrumentSurviveReopenAndReachTheSameDelivery(bool live, bool sharedScore) {
        string? voice = Environment.GetEnvironmentVariable("UTVOCAL_TEST_VOICE");
        string? plugin = Environment.GetEnvironmentVariable("UTVTU_TEST_SYNTH");
        string? uid = Environment.GetEnvironmentVariable("UTVTU_TEST_SYNTH_UID");
        if (string.IsNullOrWhiteSpace(voice) || string.IsNullOrWhiteSpace(plugin) || string.IsNullOrWhiteSpace(uid))
            Assert.Skip("Configure a local 2.1 voice and a test VST3 instrument.");
        var folder = Directory.CreateTempSubdirectory("utv-delivery-");
        try {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(180));
            var singer = new UTVSinger(UTVSinger.Save(folder.FullName, Guid.NewGuid().ToString(), "Voice", "",
                Pixel(), Pixel(), [new ExtractedVoice("Voice", File.ReadAllBytes(voice))], false));
            var project = Ustx.Create();
            project.tracks[0].Singer = singer;
            project.tracks[0].RendererSettings.Validate(project.tracks[0]);
            var vocal = new UVoicePart { trackNo = 0, position = 480, Duration = 1920 };
            var note = project.CreateNote(60, 0, 480);
            note.lyric = "あ";
            vocal.notes.Add(note);
            project.parts.Add(vocal);
            var clip = new UInstrumentClip {
                PluginUid = uid, PluginName = "Instrument",
                Notes = { new UInstrumentNote { Key = 60, Length = 480, Velocity = 90 } },
            };
            const int start = 1920;
            var request = new InstrumentRender.Request(plugin, uid, null,
                clip.Schedule(project.timeAxis, start, InstrumentRender.Rate),
                InstrumentClock.Capture(project.timeAxis, start, InstrumentRender.Rate, project.resolution));
            using var local = live ? new LocalSynth() : null;
            string? media = null;
            if (live) {
                await using var session = await InstrumentAudition.OpenAsync(clip, project, start, stop.Token, InstrumentOutput.Resident);
                clip.StateBase64 = await session.CaptureAsync(stop.Token);
                Assert.NotEmpty(clip.StateBase64!);
                Assert.Empty(folder.EnumerateFiles("*.wav", SearchOption.AllDirectories));
            } else {
                var freeze = await InstrumentRender.RunWorker(request, folder.FullName, stop.Token);
                Assert.True(freeze.Stats.Peak > .001);
                clip.StateBase64 = freeze.Stats.State;
                clip.FrozenTiming = InstrumentTiming.Capture(project.timeAxis, project.resolution, start, clip);
                media = freeze.Wave;
            }
            string output = Path.Combine(folder.FullName, "both.wav");
            DeliverReopened(project, singer, clip, start, media, output, stop.Token, sharedScore);
            using var reader = new WaveFileReader(output);
            Assert.Equal(44100, reader.WaveFormat.SampleRate);
            Assert.Equal(2, reader.WaveFormat.Channels);
            var stream = reader.ToSampleProvider();
            float PeakBetween(int first, int last) {
                int Sample(int tick) => (int)Math.Round(project.timeAxis.TickPosToMsPos(tick) * 44.1);
                reader.Position = Sample(first) * reader.WaveFormat.BlockAlign;
                var samples = new float[(Sample(last) - Sample(first)) * reader.WaveFormat.Channels];
                Assert.Equal(samples.Length, stream.Read(samples, 0, samples.Length));
                Assert.True(samples.All(float.IsFinite));
                return samples.Max(s => Math.Abs(s));
            }
            var voicePeak = PeakBetween(480, 960);
            var instrumentPeak = PeakBetween(start, start + 480);
            measurement.WriteLine(FormattableString.Invariant(
                $"Studio delivery live={live} score={sharedScore} voice={voicePeak:F5}, instrument={instrumentPeak:F5}, seconds={reader.TotalTime.TotalSeconds:F3}"));
            Assert.True(voicePeak > .0001f);
            Assert.True(instrumentPeak > .0001f);
        } finally { folder.Delete(true); }
    }

    // Commands, the temporary document and its scheduler belong to this thread.
    static void DeliverReopened(UProject project, UTVSinger singer, UInstrumentClip clip,
            int start, string? source, string output, CancellationToken token, bool sharedScore) {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher();
        var doc = DocManager.Inst;
        var original = doc.Project;
        bool recovered = doc.Recovered, recovery = doc.EnableUtvRecovery;
        var catalogue = SingerManager.Inst.Singers;
        catalogue.Add(singer.Id, singer);
        doc.EnableUtvRecovery = false;
        UWavePart? added = null, restored = null;
        try {
            doc.ExecuteCmd(new LoadProjectNotification(project));
            if (sharedScore) {
                var track = new UTrack(project) {
                    TrackNo = 1, Sound = UTrackSound.Instrument(clip.PluginUid, clip.PluginName, clip.StateBase64)
                };
                var music = InstrumentScore.CreatePart(project, 1, start, "Keys", clip.Notes);
                var key = music.notes.Single();
                key.Performance = key.Playing with { FadeInTicks = 35, FadeOutTicks = 70 };
                key.lyric = "声";
                doc.StartUndoGroup();
                try {
                    doc.ExecuteCmd(new AddTrackCommand(project, track));
                    doc.ExecuteCmd(new AddPartCommand(project, music));
                } finally { doc.EndUndoGroup(); }
            } else {
                added = source == null ? InstrumentDialog.PublishLive(project, null, clip, start)
                    : InstrumentDialog.Publish(project, null, clip, source, start);
            }
            string path = UtvProject.CreateCopy(Path.Combine(Path.GetDirectoryName(output)!, "song"), project);
            var reopened = UtvProject.OpenCopy(path);
            var part = reopened.parts.OfType<UVoicePart>().Single(p => p.trackNo == 0);
            if (sharedScore) {
                Assert.Empty(reopened.parts.OfType<UWavePart>());
                var music = reopened.parts.OfType<UVoicePart>().Single(p => p.trackNo == 1);
                Assert.Equal(clip.StateBase64, reopened.tracks[1].Sound!.StateBase64);
                var key = Assert.Single(music.notes);
                Assert.Equal(("声", 90, 35, 70), (key.lyric, key.Playing.Velocity,
                    key.Playing.FadeInTicks, key.Playing.FadeOutTicks));
                Assert.Empty(music.renderPhrases);
                Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(output)!, "*.wav", SearchOption.AllDirectories));
            } else {
                restored = Assert.Single(reopened.parts.OfType<UWavePart>());
                Assert.Equal(clip.InstanceId, restored.instrument!.InstanceId);
                Assert.Equal(clip.StateBase64, restored.instrument.StateBase64);
                Assert.Equal(90, Assert.Single(restored.instrument.Notes).Velocity);
                if (source == null) {
                    Assert.True(restored.IsLiveInstrument);
                    Assert.Empty(restored.FilePath);
                    Assert.Null(restored.Samples);
                } else {
                    Assert.NotEqual(source, restored.FilePath);
                    Assert.True(File.Exists(restored.FilePath));
                }
            }
            Assert.Same(singer, reopened.tracks[0].Singer);
            using var phonemizer = ClassicRenderSetup.StartPhonemizer(reopened);
            ClassicRenderSetup.PhonemizeAndWait(reopened, part);
            Assert.IsType<UTVRenderer>(Assert.Single(part.renderPhrases).renderer);
            var plan = new ExportDeliveryPlan(reopened, output, false, new ExportAudioOptions {
                Format = ExportWaveFormat.Float32, EndTick = start + 960,
                ProcessingMode = sharedScore ? ExportProcessingMode.Realtime : ExportProcessingMode.Offline
            }, reopened.tracks);
            new ConfiguredExportSession(plan).RunAsync(new System.Progress<ExportDeliveryProgress>(), token)
                .GetAwaiter().GetResult();
        } finally {
            doc.ExecuteCmd(new LoadProjectNotification(original));
            doc.EnableUtvRecovery = recovery;
            doc.Recovered = recovered;
            catalogue.Remove(singer.Id);
            foreach (var wave in new[] { added, restored }) {
                wave?.WaitForSamples(CancellationToken.None);
                wave?.Peaks?.GetAwaiter().GetResult();
            }
        }
    }
}
