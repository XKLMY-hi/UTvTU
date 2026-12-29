#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using NAudio.Wave;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

[Collection("UtvDesktop")]
public sealed class LiveInstrumentProjectTests : IDisposable {
    readonly DocManagerTestSetup.ScopedDispatcher dispatcher =
        DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
    readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("utv-live-");
    static DocManager Doc => DocManager.Inst;
    readonly UProject before = Doc.Project;
    readonly bool recovered = Doc.Recovered;
    readonly bool recovery = Doc.EnableUtvRecovery;
    readonly UProject project = OpenUtau.Core.Format.Ustx.Create();
    readonly UInstrumentClip clip = new() {
        PluginUid = "vst3:missing", PluginName = "Piano", StateBase64 = "AQID",
        Notes = { new UInstrumentNote { Key = 64, Channel = 13, Velocity = 87, Length = 960 },
            new UInstrumentNote { Key = 68, Tick = 30 } },
    };

    public LiveInstrumentProjectTests() {
        Doc.EnableUtvRecovery = false;
        Doc.ExecuteCmd(new LoadProjectNotification(project));
        Doc.Recovered = false;
    }

    void Verify(UProject current, int key) {
        var part = Assert.IsType<UWavePart>(Assert.Single(current.parts));
        Assert.True(part.IsLiveInstrument);
        Assert.Empty(part.FilePath);
        Assert.Empty(part.relativePath);
        Assert.Null(part.Samples);
        Assert.False(part.Missing);
        Assert.False(InstrumentTiming.NeedsUpdate(current, part));
        Assert.NotNull(part.instrument);
        Assert.Equal(clip.InstanceId, part.instrument.InstanceId);
        Assert.Equal("AQID", part.instrument.StateBase64);
        Assert.Equal((key, 13, 87), (part.instrument.Notes[0].Key, part.instrument.Notes[0].Channel, part.instrument.Notes[0].Velocity));
        Assert.Equal(1440, part.position);
    }

    [Fact]
    public void NoAudioNeededForSaveReopenEditAndHistoryIncludingInactiveNotes() {
        var part = InstrumentDialog.PublishLive(project, null, clip, 1440, project.tracks[0]);
        Assert.False(clip.Live);
        Verify(project, 64);
        var second = clip.Copy(false);
        second.Notes[0].Key = 62;
        InstrumentDialog.PublishLive(project, part, second);
        Verify(project, 62);
        Assert.Equal((2, 0, 0), Doc.GetUtvCopyCounts());
        string path = Path.Combine(folder.FullName, "music.utv");
        var save = new SaveProjectNotification(path);
        Doc.ExecuteCmd(save);
        Assert.True(save.Succeeded);
        Verify(project, 62);
        Assert.Empty(folder.EnumerateFiles("*.wav", SearchOption.AllDirectories));
        string manifest;
        using (var db = new UtvProject.Database(path, 1)) manifest = db.Read("SELECT body FROM revision LIMIT 1");
        var body = JsonNode.Parse(manifest)!;
        Assert.Empty(body["resources"]!.AsObject());
        var source = Assert.Single(body["sources"]!.AsObject()).Value!;
        Assert.Equal("midi", (string?)source["kind"]);
        Assert.Equal(12, (int)source["notes"]![0]!["channel"]!);
        Assert.Equal(62, (int)source["notes"]![0]!["pitch"]!);
        Formats.LoadProject([path]);
        Verify(Doc.Project, 62);
        Doc.Undo();
        Verify(Doc.Project, 64);
        UtvProject.SaveExisting(path, Doc.Project);
        Formats.LoadProject([path]);
        Verify(Doc.Project, 64);
        Doc.Redo();
        Verify(Doc.Project, 62);
        Doc.Undo();
        Doc.Undo();
        Assert.Empty(Doc.Project.parts);
        UtvProject.SaveExisting(path, Doc.Project);
        Formats.LoadProject([path]);
        Assert.Empty(Doc.Project.parts);
        Doc.Redo();
        Verify(Doc.Project, 64);
        Doc.Redo();
        Verify(Doc.Project, 62);
        var legacy = Path.Combine(folder.FullName, "piano.ustxp");
        Assert.True(Ustxp.Save(legacy, Doc.Project));
        Verify(Ustxp.Load(legacy), 62);
    }

    [Fact]
    public void LocalSoundIsStillPlayableAfterBothProjectFormatsAndUndo() {
        clip.PluginUid = BuiltinInstruments.Electric;
        clip.StateBase64 = null;
        InstrumentDialog.PublishLive(project, null, clip, 480, project.tracks[0]);
        string utv = Path.Combine(folder.FullName, "local.utv");
        Doc.ExecuteCmd(new SaveProjectNotification(utv));
        Formats.LoadProject([utv]);
        Doc.Undo();
        Assert.Empty(Doc.Project.parts);
        Doc.Redo();
        string legacy = Path.Combine(folder.FullName, "local.ustxp");
        Assert.True(Ustxp.Save(legacy, Doc.Project));
        foreach (var current in new[] { Doc.Project, Ustxp.Load(legacy) }) {
            var part = Assert.IsType<UWavePart>(Assert.Single(current.parts));
            Assert.True(part.IsLiveInstrument);
            Assert.Equal(480, part.position);
            var plan = Assert.Single(LiveInstrumentPlan.Capture(current, [part]));
            Assert.Equal(BuiltinInstruments.Electric, plan.Sound.Resolve(plan.Name).Uid);
            Assert.Equal(2, plan.Notes.Length);
        }
        Assert.Empty(folder.EnumerateFiles("*.wav", SearchOption.AllDirectories));
    }

    [Fact]
    public void LiveTimingFollowsBeatsAndCopyKeepsPatchButHasItsOwnIdentity() {
        var part = InstrumentDialog.PublishLive(project, null, clip, 1440, project.tracks[0]);
        double duration = part.fileDurationMs;
        project.tempos[0].bpm = 60;
        project.ValidateFull();
        Assert.True(part.fileDurationMs > duration);
        Assert.Equal(4000, part.fileDurationMs, 4);
        var copy = (UWavePart)part.Clone();
        Assert.True(copy.IsLiveInstrument);
        Assert.NotEqual(clip.InstanceId, copy.instrument!.InstanceId);
        Assert.Equal(clip.StateBase64, copy.instrument.StateBase64);
        Assert.Equal(part.Duration, copy.Duration);
        Assert.Null(copy.Samples);
        Assert.Empty(copy.FilePath);
    }

    [Fact]
    public void FreezingAndSwitchingBackDoNotLoseTheSavedWaveOrReplaceNotes() {
        var first = InstrumentDialog.PublishLive(project, null, clip, 1440, project.tracks[0]);
        string file = Path.Combine(folder.FullName, "freeze.wav");
        using (var writer = new WaveFileWriter(file, new WaveFormat(44100, 16, 1)))
            writer.Write(new byte[88200], 0, 88200);
        var frozen = InstrumentDialog.Publish(project, first, first.instrument!, file);
        Assert.False(frozen.IsLiveInstrument);
        Assert.NotNull(frozen.instrument!.FrozenTiming);
        Assert.Null(frozen.WaitForSamples(CancellationToken.None));
        InstrumentDialog.PublishLive(project, frozen, frozen.instrument);
        Verify(project, 64);
        var path = UtvProject.CreateCopy(Path.Combine(folder.FullName, "saved"), project);
        Formats.LoadProject([path]);
        Verify(Doc.Project, 64);
        Doc.Undo();
        var restored = Assert.IsType<UWavePart>(Assert.Single(Doc.Project.parts));
        Assert.False(restored.IsLiveInstrument);
        Assert.Null(restored.WaitForSamples(CancellationToken.None));
        Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(restored.FilePath));
        Doc.Undo();
        Verify(Doc.Project, 64);
    }

    public void Dispose() {
        Doc.ExecuteCmd(new LoadProjectNotification(before));
        Doc.Recovered = recovered;
        Doc.EnableUtvRecovery = recovery;
        dispatcher.Dispose();
        folder.Delete(true);
    }
}
