using System;
using System.IO;
using System.Linq;
using NAudio.Wave;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Format;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Format;

[Collection("UtvDesktop")]
public class AudioClipEditTests {
    static UWavePart Track(DirectoryInfo folder, UProject project) {
        var path = Path.Combine(folder.FullName, "stereo.wav");
        var samples = new float[44100 * 2 * 3];
        for (int i = 0; i < samples.Length; i += 2) {
            samples[i] = .1f + (i % 101) * .001f;
            samples[i + 1] = -.1f - (i % 71) * .001f;
        }
        using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(44100, 2)))
            writer.WriteSamples(samples, 0, samples.Length);
        var part = new UWavePart { FilePath = path, position = 1440, skip = 240, trim = 600,
            fadein = 820, fadeout = 480 };
        part.Load(project);
        Assert.Null(part.WaitForSamples(default));
        project.parts.Add(part);
        return part;
    }

    static float[] Read(UProject project) {
        float[] samples = new float[44100 * 2 * 6];
        foreach (var wave in project.parts.OfType<UWavePart>()) {
            Assert.Null(wave.WaitForSamples(default));
            wave.TrimSamples(project).Mix(0, samples, 0, samples.Length);
        }
        return samples;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CuttingThroughAFadeAndChangingTempoDoesNotLoseAnySamples(bool reverse) {
        var folder = Directory.CreateTempSubdirectory("edit-");
        try {
            var project = OpenUtau.Core.Format.Ustx.Create();
            project.tempos.Add(new UTempo { position = 1920, bpm = 143.7 });
            project.ValidateFull();
            var part = Track(folder, project);
            new SetAudioClipCommand(project, part, -3.5, reverse).Execute();
            var expected = Read(project);
            Assert.Contains(expected, x => x > 0);
            const int cut = 1947;
            var left = (UWavePart)PartRegion.Copy(project, part, part.position, cut, part.position);
            var right = (UWavePart)PartRegion.Copy(project, part, cut, part.End, cut);
            Assert.Equal(cut, left.End);
            Assert.Equal(part.End, right.End);
            Assert.Same(left.Samples, right.Samples);
            project.parts.Clear();
            project.parts.AddRange([left, right]);
            Assert.True(expected.AsSpan().SequenceEqual(Read(project)));
            var resize = new ResizeWavePartCommand(project, right, -120, true);
            resize.Execute();
            Assert.True(right.audio.Frames < part.audio.Frames - left.audio.Frames);
            resize.Unexecute();
            Assert.True(expected.AsSpan().SequenceEqual(Read(project)));
            var fade = new PartFadeInCommand(project, right, 0);
            fade.Execute();
            Assert.False(expected.AsSpan().SequenceEqual(Read(project)));
            fade.Unexecute();
            Assert.True(expected.AsSpan().SequenceEqual(Read(project)));
        } finally {
            folder.Delete(true);
        }
    }

    [Fact]
    public void SplitAndCrossfadeAffectOnlyAPartialOverlapOnTheSameTrack() {
        var folder = Directory.CreateTempSubdirectory("edit-pair-");
        try {
            var project = OpenUtau.Core.Format.Ustx.Create();
            var clip = Track(folder, project);
            var expected = Read(project);
            var split = AudioClipActions.Split(project, clip, 2400);
            foreach (var command in split) command.Execute();
            Assert.True(expected.AsSpan().SequenceEqual(Read(project)));
            var left = (UWavePart)project.parts[0];
            var right = (UWavePart)project.parts[1];
            Assert.Empty(AudioClipActions.Crossfade(project, right, []));
            right.position -= 120;
            var pair = AudioClipActions.Crossfade(project, right, []);
            Assert.Equal(2, pair.Length);
            foreach (var command in pair) command.Execute();
            Assert.Equal(120, left.fadeout);
            Assert.Equal(120, right.fadein);
            Assert.Equal(820, left.fadein);
            Assert.Equal(480, right.fadeout);
            project.parts.Add(PartRegion.Copy(project, right, right.position, right.End, right.position));
            Assert.Empty(AudioClipActions.Crossfade(project, right, []));
            Assert.Equal(2, AudioClipActions.Crossfade(project, right, [left, right]).Length);
            foreach (var command in pair.Reverse()) command.Unexecute();
            Assert.Equal(0, left.fadeout);
            Assert.Equal(0, right.fadein);
        } finally {
            folder.Delete(true);
        }
    }

    [Fact]
    public void ReverseUsesWholeStereoFramesAndSupportsOddBufferOffsets() {
        float[] samples = [11, -1, 22, -2, 33, -3, 44, -4, 55, -5];
        var source = new AudioClipSource(samples, 2, 3, 1, 1, 0, 0, -6.020599913279624, true);
        var actual = new float[8];
        source.Mix(6, actual, 1, 3);
        source.Mix(9, actual, 4, 3);
        Assert.Equal(new float[] { 0, 22, -2, 16.5f, -1.5f, 11, -1, 0 }, actual);
    }

    [Fact]
    public void CleanUstxBakesTheSelectedFramesOnceAndLeavesTheOriginalUntouched() {
        var folder = Directory.CreateTempSubdirectory("edited-ustx-");
        try {
            var project = OpenUtau.Core.Format.Ustx.Create();
            var clip = Track(folder, project);
            var original = clip.FilePath;
            new SetAudioClipCommand(project, clip, -4.5, true).Execute();
            var expected = Read(project);
            string path = Path.Combine(folder.FullName, "clean.ustx");
            UstxCompatibility.ExportCleanUstx(path, project);
            var clean = UstxCompatibility.Load(path);
            var audio = Assert.IsType<UWavePart>(Assert.Single(clean.parts));
            Assert.Null(audio.audio);
            Assert.Equal((0, 0, 0, 0), (audio.skip, audio.trim, audio.fadein, audio.fadeout));
            Assert.True(expected.AsSpan().SequenceEqual(Read(clean)));
            Assert.NotEqual(original, audio.FilePath);
            Assert.Equal(original, clip.FilePath);
            Assert.True(clip.audio.Reverse);
            Assert.DoesNotContain("gain_db:", File.ReadAllText(path));
        } finally {
            folder.Delete(true);
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task ChangedProjectDiscardsOnlyItsOwnUnpublishedAudio() {
        var folder = Directory.CreateTempSubdirectory("edited-ustx-");
        try {
            var project = OpenUtau.Core.Format.Ustx.Create();
            var clip = Track(folder, project);
            new SetAudioClipCommand(project, clip, 3, false).Execute();
            string path = Path.Combine(folder.FullName, "clean.ustx");
            string directory = Path.ChangeExtension(path, ".audio");
            Directory.CreateDirectory(directory);
            string prior = Path.Combine(directory, "prior.wav");
            File.WriteAllText(prior, "prior");
            File.WriteAllText(path, "previous");
            int check = 0;
            await Assert.ThrowsAsync<MessageCustomizableException>(() =>
                UstxCompatibility.ExportCleanUstxAsync(path, project, () => ++check == 1));
            Assert.Equal("previous", File.ReadAllText(path));
            Assert.Equal(prior, Assert.Single(Directory.GetFiles(directory)));
        } finally {
            folder.Delete(true);
        }
    }

    [Fact]
    public void ActiveAndUndoneEditsSurviveReopenWithoutChangingTheRecording() {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var before = (doc.Project, doc.Recovered, doc.EnableUtvRecovery, doc.playPosTick);
        var folder = Directory.CreateTempSubdirectory("edit-history-");
        try {
            doc.EnableUtvRecovery = false;
            var project = OpenUtau.Core.Format.Ustx.Create();
            var clip = Track(folder, project);
            var file = File.ReadAllBytes(clip.FilePath);
            doc.ExecuteCmd(new LoadProjectNotification(project));
            var original = Read(project);
            doc.StartUndoGroup("audio");
            doc.ExecuteCmd(new SetAudioClipCommand(project, clip, -4.5, true));
            doc.EndUndoGroup();
            var edited = Read(project);
            Assert.False(original.AsSpan().SequenceEqual(edited));
            Assert.Equal((1, 0, 0), doc.GetUtvCopyCounts());
            string path = UtvProject.CreateCopy(Path.Combine(folder.FullName, "edit"), project);
            Formats.LoadProject([path]);
            Assert.True(edited.AsSpan().SequenceEqual(Read(doc.Project)));
            doc.Undo();
            Assert.True(original.AsSpan().SequenceEqual(Read(doc.Project)));
            UtvProject.SaveExisting(path, doc.Project);
            Formats.LoadProject([path]);
            Assert.True(original.AsSpan().SequenceEqual(Read(doc.Project)));
            doc.Redo();
            Assert.True(edited.AsSpan().SequenceEqual(Read(doc.Project)));
            Assert.Equal(file, File.ReadAllBytes(clip.FilePath));
            Assert.Throws<InvalidDataException>(() => new SetAudioClipCommand(project, clip, double.NaN, true));
        } finally {
            doc.ExecuteCmd(new LoadProjectNotification(before.Project));
            doc.ExecuteCmd(new SetPlayPosTickNotification(before.playPosTick));
            doc.EnableUtvRecovery = before.EnableUtvRecovery;
            doc.Recovered = before.Recovered;
            // A rejected snapshot can have a decoder that was never attached
            // to the active document. Let it close the media handle on Windows.
            for (int attempt = 0; ; attempt++) {
                try { folder.Delete(true); break; }
                catch (IOException) when (attempt < 20) { System.Threading.Thread.Sleep(50); }
            }
        }
    }
}
