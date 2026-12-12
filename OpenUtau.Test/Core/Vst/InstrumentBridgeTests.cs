using System;
using System.Linq;
using Xunit;

namespace OpenUtau.Core.Vst {
    public class InstrumentBridgeTests {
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
