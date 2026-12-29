#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.UTVocal;
using OpenUtau.Test.Core.Vst;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.App;

public partial class UTVocalTests {
    [Fact]
    public async Task LocalVocalVersionAuditionSubstitutesOnlyTheDraftWithoutChangingTransportOrHistory() {
        string? voice = Environment.GetEnvironmentVariable("UTVOCAL_TEST_VOICE");
        if (string.IsNullOrWhiteSpace(voice)) Assert.Skip("Configure a local UTVocal 2.1 voice.");
        var folder = Directory.CreateTempSubdirectory("utv-audition-");
        var doc = DocManager.Inst;
        var player = PlaybackManager.Inst;
        var previous = (doc.Project, doc.playPosTick, doc.Recovered, doc.EnableUtvRecovery, player.AudioOutput);
        var device = new LiveInstrumentPlaybackTests.Device();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        using var preRender = player.HoldPreRender();
        try {
            var singer = new UTVSinger(UTVSinger.Save(folder.FullName, Guid.NewGuid().ToString(), "Voice", "",
                Pixel(), Pixel(), [new ExtractedVoice("Voice", File.ReadAllBytes(voice))], false));
            var project = OpenUtau.Core.Format.Ustx.Create();
            project.tracks[0].Singer = singer;
            project.tracks[0].RendererSettings.Validate(project.tracks[0]);
            var vocal = new UVoicePart { trackNo = 0, position = 480, Duration = 960 };
            var note = project.CreateNote(60, 0, 480);
            note.lyric = "あ";
            vocal.notes.Add(note);
            project.parts.Add(vocal);
            VocalVersions.Store(project, vocal, [note], "A").Execute();
            var take = Assert.Single(vocal.VocalTakes);
            note.lyric = "い";
            player.AudioOutput = device;
            doc.EnableUtvRecovery = false;
            using var runner = ClassicRenderSetup.StartPhonemizer(project);
            ClassicRenderSetup.PhonemizeAndWait(project, vocal);
            var original = Assert.Single(vocal.renderPhrases);
            var mix = vocal.Mix;
            doc.ExecuteCmd(new SetPlayPosTickNotification(1200));
            var revision = doc.Revision;
            var before = doc.GetUtvCopyCounts();
            int position = doc.playPosTick;

            async Task<float[]> Listen(bool current) {
                var watch = Stopwatch.StartNew();
                var started = device.Started.WaitAsync(stop.Token);
                var play = player.AuditionVocalVersionAsync(project, vocal, take, current, _ => { }, stop.Token);
                if (await Task.WhenAny(play, started) == play) await play;
                await started;
                var output = new List<float>();
                var buffer = new float[1024];
                try {
                    while (true) {
                        stop.Token.ThrowIfCancellationRequested();
                        int count = device.Output.Read(buffer, 0, buffer.Length);
                        if (count == 0) break;
                        output.AddRange(buffer.AsSpan(0, count));
                        if (output.Count > 88200 * 2) throw new InvalidOperationException("Vocal preview did not finish.");
                    }
                } finally {
                    device.Stop();
                    await play;
                }
                var peak = output.Select(Math.Abs).Max();
                measurement.WriteLine($"Vocal A/B, current={current}, {output.Count / 2} frames, peak={peak:F4}, elapsed={watch.ElapsedMilliseconds} ms");
                Assert.All(output, value => Assert.True(float.IsFinite(value)));
                Assert.True(peak > .0001);
                Assert.Equal(position, doc.playPosTick);
                Assert.Equal(before, doc.GetUtvCopyCounts());
                Assert.Equal(revision, doc.Revision);
                Assert.Same(vocal, Assert.Single(project.parts));
                Assert.Same(original, Assert.Single(vocal.renderPhrases));
                Assert.Same(mix, vocal.Mix);
                Assert.Same(note, Assert.Single(vocal.notes));
                Assert.Equal("い", note.lyric);
                return output.ToArray();
            }
            var a = await Listen(true);
            var b = await Listen(false);
            Assert.True(a.Zip(b).Sum(pair => Math.Abs(pair.First - pair.Second)) > 1);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                player.AuditionVocalVersionAsync(project, vocal, take, false, _ => { }, cancelled.Token));
            Assert.Equal(0, device.Started.CurrentCount);
            Assert.Equal(before, doc.GetUtvCopyCounts());
        } finally {
            if (player.AudioOutput == device) player.StopPlayback();
            player.AudioOutput = previous.AudioOutput;
            using var dispatch = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
            doc.ExecuteCmd(new LoadProjectNotification(previous.Project));
            doc.ExecuteCmd(new SetPlayPosTickNotification(previous.playPosTick));
            doc.Recovered = previous.Recovered;
            doc.EnableUtvRecovery = previous.EnableUtvRecovery;
            device.Started.Dispose();
            folder.Delete(true);
        }
    }
}
