using System;
using System.Linq;
using Xunit;
using System.Threading;
using System.Threading.Tasks;
using System.IO;

namespace OpenUtau.Core.Vst {
    public class InstrumentBridgeTests {
        [Fact]
        public async Task WorkerRendersInIsolationAndRejectsWrongClass() {
            string path = Environment.GetEnvironmentVariable("UTVTU_TEST_SYNTH");
            if (string.IsNullOrWhiteSpace(path)) Assert.Skip("No test synth configured.");
            string uid = Environment.GetEnvironmentVariable("UTVTU_TEST_SYNTH_UID")!;
            var dir = Directory.CreateTempSubdirectory("instrument-worker-");
            try {
                var request = new InstrumentRender.Request(path,uid,null,new[] {
                    new InstrumentNote(0,0,22050,60,0.8f),new InstrumentNote(1,0,22050,67,0.8f)
                });
                var result = await InstrumentRender.RunWorker(request,dir.FullName,CancellationToken.None);
                Assert.True(result.Stats.Peak > 0.001);
                Assert.NotEmpty(result.Stats.State);
                var project = new Ustx.UProject();
                project.tempos.Add(new Ustx.UTempo(481, 91));
                project.timeAxis.BuildSegments(project);
                var clock = InstrumentClock.Capture(project.timeAxis, 480, 44100, project.resolution);
                var synced = await InstrumentRender.RunWorker(request with {
                    Clock = clock, State = result.Stats.State,
                }, dir.FullName, CancellationToken.None);
                Assert.True(synced.Stats.Peak > 0.001);
                Assert.NotEmpty(synced.Stats.State);
                using (var reader = new NAudio.Wave.WaveFileReader(result.Wave)) {
                    Assert.Equal(2,reader.WaveFormat.Channels);
                    Assert.Equal(2.5,reader.TotalTime.TotalSeconds,3);
                }
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    InstrumentRender.RunWorker(request with { Uid="vst3:"+new string('0',32) },dir.FullName,CancellationToken.None));
                Assert.Equal(2, dir.GetDirectories().Length);
            } finally { dir.Delete(true); }
        }

        [Fact]
        public void BundleEnumeratesInstrumentsAndEffectsIndependently() {
            const string json = """
            {"Classes":[
              {"Category":"Audio Module Class","CID":"AAAA","Name":"Synth","Sub Categories":["Instrument"]},
              {"Category":"Component Controller Class","CID":"CCCC"},
              {"Category":"Audio Module Class","CID":"BBBB","Name":"Delay","Sub Categories":["Fx"]}
            ]}
            """;
            var entries = VstPluginRegistry.ParseVst3Classes(json,"bundle.vst3").ToArray();
            Assert.Equal(new[] { "vst3:aaaa","vst3:bbbb" },entries.Select(e => e.Uid));
            Assert.Equal(new[] { VstPluginRole.Instrument,VstPluginRole.Effect },entries.Select(e => e.Role));
        }

        [Fact]
        public void NativeInstrumentRoundTripWhenConfigured() {
            string path = Environment.GetEnvironmentVariable("UTVTU_TEST_SYNTH");
            if (string.IsNullOrWhiteSpace(path)) Assert.Skip("No test synth configured.");
            string uid = Environment.GetEnvironmentVariable("UTVTU_TEST_SYNTH_UID")!;
            byte[] state = null;
            for (int pass=0;pass<2;pass++) {
                using var synth = new NativeInstrument(path,uid,44100,512,state,pass==1);
                Assert.True(synth.EventBuses > 0 && synth.OutputBuses > 0);
                var player = new InstrumentPlayer(synth,new[] { new InstrumentNote(1,0,22050,60,0.8f) });
                var audio = new[] { new InstrumentAudioBus(new[] { new float[512], new float[512] }) };
                float peak = 0;
                for (int index=0;index<80;index++) {
                    player.Process(index*512,512,default,audio);
                    foreach (var sample in audio[0].Channels[0]) peak = Math.Max(peak,Math.Abs(sample));
                }
                Assert.True(float.IsFinite(peak) && peak > 0.0001f);
                state = synth.SaveState();
                Assert.NotEmpty(state);
            }
        }
    }
}
