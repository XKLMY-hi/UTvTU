using System;
using System.Text;
using K4os.Hash.xxHash;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.Core.Vst {
    public class VstPluginRegistryTest {
        [Theory]
        [InlineData(VstPluginRole.Instrument)]
        [InlineData(VstPluginRole.Effect)]
        [InlineData(VstPluginRole.Unknown)]
        public void Vst2ProbeRoleSurvivesPreferences(VstPluginRole role) {
            var entry = new VstPluginEntry { Uid="vst2:fixture",Type=VstPluginType.VST2,Role=role };
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(VstPluginRegistry.ToCache(entry));
            var cached = Newtonsoft.Json.JsonConvert.DeserializeObject<OpenUtau.Core.Util.Preferences.VstCachedEntry>(json)!;
            var restored = VstPluginRegistry.FromCache(cached);
            Assert.Equal(role,restored.Role);
            Assert.Equal(role != VstPluginRole.Instrument,restored.IsEffect);
        }

        [Theory]
        [InlineData("\"Instrument|Synth\"")]
        [InlineData("[\" instrument | sampler \"]")]
        public void PackedVst3CategoriesDoNotLeakIntoTheEffectsRack(string categories) {
            var json = """{"Classes":[{"Category":"Audio Module Class","CID":"abcd","Sub Categories":TAGS}]}""";
            var entry = VstPluginRegistry.ParseVst3ModuleInfo(json.Replace("TAGS",categories),"fixture.vst3")!;
            Assert.Equal(VstPluginRole.Instrument,entry.Role);
            Assert.False(VstPluginRegistry.FromCache(VstPluginRegistry.ToCache(entry)).IsEffect);
        }

        [Fact]
        public void OldCachePreservesUnclassifiedPluginsAndRecognizesPackedTags() {
            var old = new OpenUtau.Core.Util.Preferences.VstCachedEntry { Type=2 };
            Assert.Equal(VstPluginRole.Unknown,VstPluginRegistry.FromCache(old).Role);
            Assert.True(VstPluginRegistry.FromCache(old).IsEffect);
            old.Type = 3;
            old.Subs.Add("Instrument|Synth");
            Assert.False(VstPluginRegistry.FromCache(old).IsEffect);
        }

        [Fact]
        public void BuildVst2Uid_DeterministicForSameName() {
            string a = VstPluginRegistry.BuildVst2Uid("Synth1");
            string b = VstPluginRegistry.BuildVst2Uid("Synth1");
            Assert.Equal(a, b);
        }

        [Fact]
        public void BuildVst2Uid_DifferentForDifferentNames() {
            string a = VstPluginRegistry.BuildVst2Uid("Synth1");
            string b = VstPluginRegistry.BuildVst2Uid("Synth2");
            Assert.NotEqual(a, b);
        }

        [Fact]
        public void BuildVst2Uid_HasCorrectFormat() {
            string uid = VstPluginRegistry.BuildVst2Uid("Synth1");
            Assert.StartsWith("vst2:", uid);
            string hex = uid.Substring("vst2:".Length);
            Assert.Equal(16, hex.Length);
            // lowercase hex
            foreach (char c in hex)
                Assert.True((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'),
                    $"unexpected char {c} in uid {uid}");
        }

        [Fact]
        public void BuildVst2Uid_MatchesIndependentXxHash() {
            string dllName = "MyPlugin";
            string uid = VstPluginRegistry.BuildVst2Uid(dllName);
            ulong expected = XXH64.DigestOf(Encoding.UTF8.GetBytes(dllName));
            Assert.Equal($"vst2:{expected:x8}", uid);
        }
    }
}
