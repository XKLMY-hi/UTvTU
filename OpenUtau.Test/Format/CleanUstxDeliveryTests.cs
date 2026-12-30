using System;
using System.IO;
using System.Linq;
using NAudio.Wave;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.Format {
    [Collection("WorkspaceSession")]
    public sealed class CleanUstxDeliveryTests : IDisposable {
        readonly string root = Directory.CreateTempSubdirectory("utv-delivery-").FullName;

        [Fact]
        public void SharedScoresRemainNotationWithoutWakingAnInactiveSinger() {
            var project = OpenUtau.Core.Format.Ustx.Create();
            var track = project.tracks[0];
            track.Singer = USinger.CreateMissing("UTVocal/remembered-singer");
            track.Sound = UTrackSound.Instrument("test:missing", "No local plugin");
            var part = InstrumentScore.CreatePart(project, 0, 60, "Keys", [
                new UInstrumentNote { Key = 59, Length = 480, Velocity = 87, Channel = 15 }
            ]);
            part.notes.First().lyric = "saved-lyrics";
            project.parts.Add(part);
            var copy = Path.Combine(root, "notes.ustx");
            UstxCompatibility.ExportCleanUstx(copy, project);
            string yaml = File.ReadAllText(copy);
            Assert.DoesNotContain("remembered-singer", yaml);
            Assert.DoesNotContain("utv_performance", yaml);
            Assert.DoesNotContain("test:missing", yaml);
            Assert.Contains("saved-lyrics", yaml);
            Assert.Equal(15, part.notes.First().Playing.Channel);
            Assert.Equal("UTVocal/remembered-singer", track.Singer!.Name);
            Assert.True(track.IsInstrument);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async System.Threading.Tasks.Task CopyReopensAtNewLocationWithoutChangingTheWorkingDocument(bool saved) {
            string source = Directory.CreateDirectory(Path.Combine(root, "素材")).FullName;
            string target = Directory.CreateDirectory(Path.Combine(root, "交付", "副本")).FullName;
            string media = Path.Combine(source, "冻结.wav");
            using (var writer = new WaveFileWriter(media, new WaveFormat(44100, 16, 1))) {
                writer.Write(new byte[8820], 0, 8820);
            }
            byte[] before = File.ReadAllBytes(media);
            var project = new UProject {
                name = "Vocal", FilePath = Path.Combine(source, "live.utv"), Saved = saved, key = 3,
                album = new ProjectAlbum { coverJpeg = "private-cover" },
                tempos = new() { new UTempo(0, 112) },
            };
            var track = project.tracks.Single();
            track.TrackName = "Track"; track.Volume = -3; track.Pan = .25;
            track.VstSlots.Add(new VstPluginSlot { PluginUid = "private-effect" });
            track.MixFx = new UMixFx { Enabled = true };
            track.EffectRack = new();
            var instrument = new UInstrumentClip {
                PluginUid = "private-instrument", StateBase64 = "cGF0Y2g=",
                Notes = new() { new UInstrumentNote() },
            };
            var wave = new UWavePart {
                FilePath = media, name = "Frozen", position = 480, relativePath = "old-link",
                instrument = instrument, fadein = 4, fadeout = 3, skip = 2, trim = 1, fileDurationMs = 100,
            };
            var relativeOnly = new UWavePart { relativePath = "冻结.wav", position = 96 };
            project.parts.Add(wave);
            project.parts.Add(relativeOnly);
            var note = project.CreateNote(60, 0, 240);
            var expressions = note.phonemeExpressions;
            project.parts.Add(new UVoicePart { notes = new() { note }, duration = 480 });
            var colors = track.VoiceColorNames;

            string output = Path.Combine(target, "delivery.ustx");
            UstxCompatibility.ExportCleanUstx(Path.ChangeExtension(output, ".utv"), project);

            string yaml = File.ReadAllText(output);
            foreach (string key in new[] { "album:", "ustxp_version:", "mix_fx:", "effect_rack:",
                "vst_slots:", "instrument:", "private-", "cGF0Y2g=" }) {
                Assert.DoesNotContain(key, yaml);
            }
            var copy = UstxCompatibility.Load(output);
            Assert.Equal(project.name, copy.name);
            Assert.Equal(3, copy.key);
            Assert.Equal(112, copy.tempos.Single().bpm);
            Assert.Equal(-3, copy.tracks.Single().Volume);
            Assert.Equal(.25, copy.tracks.Single().Pan);
            var waves = copy.parts.OfType<UWavePart>().ToArray();
            await System.Threading.Tasks.Task.WhenAll(waves.Select(w => w.Peaks));
            Assert.Equal(new[] { 96, 480 }, waves.Select(w => w.position));
            Assert.All(waves, w => {
                Assert.Equal(media, w.FilePath);
                Assert.False(Path.IsPathRooted(w.relativePath));
                Assert.False(w.Missing);
                Assert.Null(w.instrument);
            });
            Assert.Equal((4, 3, 2, 1), (waves[1].fadein, waves[1].fadeout, waves[1].skip, waves[1].trim));
            Assert.Single(copy.parts.OfType<UVoicePart>().Single().notes);
            Assert.Equal(before, File.ReadAllBytes(media));
            Assert.Equal(output, Assert.Single(Directory.GetFiles(target)));
            Assert.Equal(saved, project.Saved);
            Assert.Equal(Path.Combine(source, "live.utv"), project.FilePath);
            Assert.Null(project.waveParts);
            Assert.Null(project.voiceParts);
            Assert.Equal("old-link", wave.relativePath);
            Assert.Same(instrument, wave.instrument);
            Assert.Same(expressions, note.phonemeExpressions);
            Assert.Same(colors, track.VoiceColorNames);
            Assert.NotNull(track.MixFx);
            Assert.Single(track.VstSlots);
        }

        [Fact]
        public void CopyCannotReplaceSourceAfterExtensionNormalization() {
            string original = Path.Combine(root, "live.ustx");
            File.WriteAllText(original, "original");
            var project = new UProject { FilePath = original };
            Assert.Throws<MessageCustomizableException>(() =>
                UstxCompatibility.ExportCleanUstx(Path.Combine(root, ".", "live.ustxp"), project));
            Assert.Equal("original", File.ReadAllText(original));
            Assert.False(project.Saved);
        }

        [Fact]
        public void FailureLeavesPreviousDeliveryAndSourceStateIntact() {
            string previous = Path.Combine(root, "delivery.ustx");
            File.WriteAllText(previous, "previous");
            var project = new UProject();
            var wave = new UWavePart { name = "No path" };
            project.parts.Add(wave);
            Assert.Throws<InvalidDataException>(() => UstxCompatibility.ExportCleanUstx(previous, project));
            Assert.Equal("previous", File.ReadAllText(previous));
            Assert.False(project.Saved);
            Assert.Null(project.waveParts);
            Assert.Null(wave.relativePath);
            Assert.Single(Directory.GetFiles(root));
        }

        [Fact]
        public void TemplateDoesNotDiscardRecoveryOrOverwriteActiveUtv() {
            var prefs = Preferences.Default;
            string previous = prefs.RecoveryPath;
            bool recovered = DocManager.Inst.Recovered;
            var project = new UProject { FilePath = Path.Combine(root, "live.utv") };
            project.parts.Add(new UVoicePart());
            try {
                prefs.RecoveryPath = Path.Combine(root, "recovery.utv");
                DocManager.Inst.Recovered = true;
                string template = Path.Combine(root, "template.utv");
                UtvProject.SaveTemplate(template, project);
                Assert.Empty(UtvProject.OpenCopy(template).parts);
                Assert.Throws<MessageCustomizableException>(() =>
                    UtvProject.SaveTemplate(Path.Combine(root, "live.utv"), project, true));
                Assert.Equal(Path.Combine(root, "recovery.utv"), prefs.RecoveryPath);
                Assert.True(DocManager.Inst.Recovered);
                Assert.False(project.Saved);
                Assert.Single(project.parts);
            } finally {
                prefs.RecoveryPath = previous;
                DocManager.Inst.Recovered = recovered;
            }
        }

        public void Dispose() => Directory.Delete(root, true);
    }
}
