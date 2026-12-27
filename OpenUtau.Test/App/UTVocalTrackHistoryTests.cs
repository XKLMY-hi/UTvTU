using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.UTVocal;
using Xunit;

namespace OpenUtau.Test.App;

public partial class UTVocalTests {
    sealed class HistoryClassicSinger : USinger {
        public HistoryClassicSinger() { found = loaded = true; }
        public override string Id { get; } = "history-" + Guid.NewGuid().ToString("N");
        public override string Name => "Original";
        public override USingerType SingerType => USingerType.Classic;
        public override IList<USubbank> Subbanks => Array.Empty<USubbank>();
    }

    [Fact]
    public void TrackHistoryCannotSmuggleOtherChangesOrLoadUnknownRenderers() {
        var state = new UtvHistory.TrackSourceState("original", "phonemizer", Renderers.WORLDLINE_R, null, null);
        var edit = new UtvHistory.TrackSourceEdit(Guid.NewGuid(), UtvHistory.TrackSourceKind.Renderer,
            state, state with { Renderer = Renderers.WORLDLINE_R11 });
        Assert.Equal(edit.After, edit.Verify(state, true));
        Assert.Equal(state, edit.Verify(edit.After, false));
        Assert.Throws<InvalidDataException>(() => edit.Verify(edit.After, true));
        Assert.False((edit with { After = state with { Singer = "different" } }).CanPersist());
        Assert.False((edit with { After = state with { Renderer = "foreign" } }).CanPersist());
        Assert.False((edit with { Kind = UtvHistory.TrackSourceKind.Phonemizer }).CanPersist());
        Assert.False((edit with { Kind = (UtvHistory.TrackSourceKind)99 }).CanPersist());
    }

    [Fact]
    public void TrackSourcesPersistAcrossReorderMissingResourcesUndoAndReinstall() {
        if (!OperatingSystem.IsWindows()) return;
        using var dispatcher = TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var directory = Directory.CreateTempSubdirectory("utv-voice-source-");
        var manager = DocManager.Inst;
        var previous = manager.Project;
        var original = new HistoryClassicSinger();
        var singer = new UTVSinger(UTVSinger.Save(directory.FullName, Guid.NewGuid().ToString(), "sample", "", Pixel(), Pixel(),
            [new ExtractedVoice("Soft", Parameter(1))], false));
        var singers = SingerManager.Inst.Singers;
        singers.Add(original.Id, original);
        singers.Add(singer.Id, singer);
        try {
            const string plugin = "Tests.UnavailablePhonemizer";
            var source = Ustx.Create();
            var track = source.tracks[0];
            track.Singer = original;
            track.Volume = -6;
            track.RendererSettings = new URenderSettings { renderer = Renderers.WORLDLINE_R };
            track.RendererSettings.Validate(track);
            source.tracks.Add(new UTrack(source) { TrackNo = 1 });
            string path = UtvProject.CreateCopy(Path.Combine(directory.FullName, "song"), source);
            Formats.LoadProject([path]);
            UTrack Current() => manager.Project.tracks.Single(t => t.Volume == -6);
            void Reload() {
                Assert.Equal(0, manager.GetUtvCopyCounts().Omitted);
                UtvProject.SaveExisting(path, manager.Project);
                Formats.LoadProject([path]);
            }
            void Edit(params UCommand[] commands) {
                manager.StartUndoGroup();
                try { foreach (var command in commands) manager.ExecuteCmd(command); }
                finally { manager.EndUndoGroup(); }
            }
            void CheckOriginal(string renderer) {
                Assert.Same(original, Current().Singer);
                Assert.Equal(renderer, Current().RendererSettings.renderer);
                Assert.Equal(typeof(DefaultPhonemizer).FullName, Current().Phonemizer.Id);
            }
            void CheckMissing() {
                Assert.False(Current().Singer.Found);
                Assert.Equal(singer.Id, Current().Singer.Name);
                Assert.Equal(plugin, Current().Phonemizer.Id);
                Assert.Equal(Renderers.UTVOCAL, Current().RendererSettings.renderer);
            }
            Assert.Equal(1, manager.CaptureUtvHistory(manager.Project, manager.CopyHistory).Version);
            Edit(new TrackChangeRenderSettingCommand(manager.Project, Current(), new URenderSettings { renderer = Renderers.WORLDLINE_R11 }));
            Edit(new TrackChangeSingerCommand(manager.Project, Current(), singer),
                new TrackChangePhonemizerCommand(manager.Project, Current(), UTrack.ResolvePhonemizer(plugin, true)));
            Assert.IsType<UTVRenderer>(Current().RendererSettings.Renderer);
            manager.Undo();
            CheckOriginal(Renderers.WORLDLINE_R11);
            manager.Redo();
            Edit(new MoveTrackCommand(manager.Project, Current(), false));
            Assert.Equal(1, Current().TrackNo);
            Assert.Equal(14, manager.CaptureUtvHistory(manager.Project, manager.CopyHistory).Version);
            singers.Remove(singer.Id);
            Reload();
            Assert.Equal((3, 0, 0), manager.GetUtvCopyCounts());
            CheckMissing();
            manager.Undo();
            Assert.Equal(0, Current().TrackNo);
            manager.Undo();
            CheckOriginal(Renderers.WORLDLINE_R11);
            manager.Undo();
            CheckOriginal(Renderers.WORLDLINE_R);
            Reload();
            Assert.Equal((0, 3, 0), manager.GetUtvCopyCounts());
            manager.Redo();
            CheckOriginal(Renderers.WORLDLINE_R11);
            manager.Redo();
            CheckMissing();
            Reload();
            CheckMissing();
            var counts = manager.GetUtvCopyCounts();
            singers.Add(singer.Id, singer);
            manager.ExecuteCmd(new SingersRefreshedNotification());
            Assert.Same(singer, Current().Singer);
            Assert.True(manager.ChangesSaved);
            Assert.Equal(counts, manager.GetUtvCopyCounts());
            singers[singer.Id] = new UTVSinger(singer.Package);
            manager.ExecuteCmd(new SingersRefreshedNotification());
            Assert.Same(singer, Current().Singer);
            manager.Redo();
            Reload();
            Assert.Equal(1, Current().TrackNo);
            Assert.Equal(singer.Id, Current().Singer.Id);
            Assert.IsType<UTVRenderer>(Current().RendererSettings.Renderer);
            Assert.Equal(plugin, Current().Phonemizer.Id);
        } finally {
            manager.ExecuteCmd(new LoadProjectNotification(previous));
            singers.Remove(singer.Id);
            singers.Remove(original.Id);
            directory.Delete(true);
        }
    }
}
