using System;
using System.IO;
using System.Linq;
using OpenUtau.Core.Format;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.Format {
    [CollectionDefinition("UtvDesktop", DisableParallelization = true)]
    public class UtvDesktopCollection { }

    [Collection("UtvDesktop")]
    public class UtvProjectTests {
        [Fact]
        public void ReadOnlyMigrationEmbedsWaveAndSurvivesRelocation() {
            if (!OperatingSystem.IsWindows()) return;
            using var dispatcher = OpenUtau.Test.TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
            var folder = Directory.CreateTempSubdirectory("utv-audio-");
            try {
                var origin = Path.Combine(folder.FullName,"legacy.ustxp");
                var fixture = Path.Combine(AppContext.BaseDirectory,"Files","Format","upstream-v0.10.ustxp");
                File.WriteAllText(origin,File.ReadAllText(fixture).Replace("0.10","0.11") + "\nfuture_field: preserved\n");
                var original = File.ReadAllBytes(origin);
                var target = Path.Combine(folder.FullName,"converted");
                Assert.Throws<FileNotFoundException>(() => UtvProject.ConvertUstxp(origin,target,out _));
                Assert.False(Directory.Exists(target));
                var backing = Directory.CreateDirectory(Path.Combine(folder.FullName,"backing"));
                var audio = Path.Combine(backing.FullName,"track.wav");
                using (var writer = new NAudio.Wave.WaveFileWriter(audio,new NAudio.Wave.WaveFormat(44100,16,1)))
                    writer.Write(new byte[88200],0,88200);
                UtvProject.ConvertUstxp(origin,target,out var report);
                Assert.Contains("project.future_field",report);
                Assert.Contains("0.11",report);
                Assert.Equal(original,File.ReadAllBytes(origin));
                Assert.False(File.Exists(origin + ".bak"));
                var moved = Path.Combine(folder.FullName,"relocated");
                Directory.Move(target,moved);
                var manifest = Path.Combine(moved,"project.utv");
                var reopened = Formats.ReadProject(new[]{manifest})!;
                var manager = DocManager.Inst;
                var previous = manager.Project;
                try {
                    manager.ExecuteCmd(new LoadProjectNotification(reopened));
                    var singing = reopened.parts.OfType<UVoicePart>().First();
                    manager.StartUndoGroup();
                    manager.ExecuteCmd(new ChangeNoteLyricCommand(singing,singing.notes.First(),"prior gesture"));
                    manager.EndUndoGroup();
                    var clip = reopened.parts.OfType<UWavePart>().Single();
                    var track = reopened.tracks[1];
                    track.VstSlots.Add(new OpenUtau.Core.Vst.VstPluginSlot {
                        PluginUid = "utv-test-missing", Bypassed = true, StateData = new byte[] { 7, 23, 91 }
                    });
                    manager.StartUndoGroup();
                    manager.ExecuteCmd(new MovePartCommand(reopened,clip,240,1));
                    manager.ExecuteCmd(new ResizeWavePartCommand(reopened,clip,-4,true));
                    manager.ExecuteCmd(new ResizeWavePartCommand(reopened,clip,-5,false));
                    manager.ExecuteCmd(new PartFadeInCommand(reopened,clip,11));
                    manager.ExecuteCmd(new PartFadeOutCommand(reopened,clip,22));
                    manager.ExecuteCmd(TrackMixCommands.Volume(track,-12));
                    manager.ExecuteCmd(TrackMixCommands.Pan(track,0.25));
                    manager.ExecuteCmd(TrackMixCommands.Mute(track,true));
                    manager.ExecuteCmd(TrackMixCommands.Solo(track,true));
                    manager.ExecuteCmd(new ChangeNoteLyricCommand(singing,singing.notes.First(),"mixed"));
                    manager.EndUndoGroup();
                    manager.Undo();
                    manager.ExecuteCmd(new SaveProjectNotification(""));
                    Assert.True(manager.ChangesSaved);
                    Formats.LoadProject(new[]{manifest});
                    var mixed = manager.Project;
                    var reopenedClip = mixed.parts.OfType<UWavePart>().Single();
                    var reopenedTrack = mixed.tracks[1];
                    var reopenedNote = mixed.parts.OfType<UVoicePart>().First().notes.First();
                    Assert.Equal("prior gesture",reopenedNote.lyric);
                    manager.Redo();
                    Assert.Equal((244,4,105,11,22),(reopenedClip.position,reopenedClip.skip,reopenedClip.trim,reopenedClip.fadein,reopenedClip.fadeout));
                    Assert.Equal((-12d,0.25,true,true),(reopenedTrack.Volume,reopenedTrack.Pan,reopenedTrack.Mute,reopenedTrack.Solo));
                    Assert.Equal("mixed",reopenedNote.lyric);
                    var slot = reopenedTrack.VstSlots.Single(v => v.PluginUid == "utv-test-missing");
                    Assert.True(slot.Bypassed);
                    Assert.Equal(new byte[] {7,23,91},slot.StateData);
                    manager.ExecuteCmd(new SaveProjectNotification(""));
                    Assert.True(manager.ChangesSaved);
                    Formats.LoadProject(new[]{manifest});
                    mixed = manager.Project;
                    reopenedClip = mixed.parts.OfType<UWavePart>().Single();
                    reopenedTrack = mixed.tracks[1];
                    reopenedNote = mixed.parts.OfType<UVoicePart>().First().notes.First();
                    Assert.Equal(244,reopenedClip.position);
                    Assert.Equal(-12,reopenedTrack.Volume);
                    manager.Undo();
                    Assert.Equal("prior gesture",reopenedNote.lyric);
                    Assert.Equal((0,0,100,10,20),(reopenedClip.position,reopenedClip.skip,reopenedClip.trim,reopenedClip.fadein,reopenedClip.fadeout));
                    Assert.Equal((0d,0d,false,false),(reopenedTrack.Volume,reopenedTrack.Pan,reopenedTrack.Mute,reopenedTrack.Solo));
                    manager.StartUndoGroup();
                    manager.ExecuteCmd(TrackMixCommands.Volume(reopenedTrack,-2));
                    manager.ExecuteCmd(TrackMixCommands.Volume(reopenedTrack,-3));
                    manager.EndUndoGroup();
                    Assert.False(manager.GetRedoState(out _));
                    manager.ExecuteCmd(new SaveProjectNotification(""));
                    Formats.LoadProject(new[]{manifest});
                    Assert.False(manager.GetRedoState(out _));
                    Assert.Equal(-3,manager.Project.tracks[1].Volume);
                    manager.Undo();
                    Assert.Equal(0,manager.Project.tracks[1].Volume);
                    manager.ExecuteCmd(new SaveProjectNotification(""));
                    reopened = manager.Project;
                    singing = reopened.parts.OfType<UVoicePart>().First();
                    manager.StartUndoGroup();
                    manager.ExecuteCmd(new ChangeNoteLyricCommand(singing,singing.notes.First(),"converted"));
                    manager.EndUndoGroup();
                    manager.ExecuteCmd(new SaveProjectNotification(""));
                    Assert.True(manager.ChangesSaved);
                    var saved = Formats.ReadProject(new[]{manifest})!;
                    Assert.Contains(saved.parts.OfType<UVoicePart>().First().notes,n => n.lyric == "converted");
                    Assert.Contains("future_field",Ustxp.SerializeForSave(saved));
                    var stale = Formats.ReadProject(new[]{manifest})!;
                    manager.StartUndoGroup();
                    manager.ExecuteCmd(new ChangeNoteLyricCommand(singing,singing.notes.First(),"newer"));
                    manager.EndUndoGroup();
                    manager.ExecuteCmd(new SaveProjectNotification(""));
                    manager.ExecuteCmd(new LoadProjectNotification(stale));
                    Assert.Throws<IOException>(() => UtvProject.SaveExisting(manifest,stale));
                    Assert.Contains(Formats.ReadProject(new[]{manifest})!.parts.OfType<UVoicePart>().First().notes,n => n.lyric == "newer");
                    manager.StartUndoGroup();
                    manager.ExecuteCmd(TrackMixCommands.Volume(stale.tracks[0],-6));
                    manager.ExecuteCmd(new ResizeNoteCommand(stale.parts.OfType<UVoicePart>().First(),stale.parts.OfType<UVoicePart>().First().notes.First(),1));
                    manager.EndUndoGroup();
                    Assert.Throws<NotSupportedException>(() => UtvProject.SaveExisting(manifest,stale));
                    var fallback = Path.Combine(folder.FullName,"fallback.ustxp");
                    manager.ExecuteCmd(new SaveProjectNotification(fallback));
                    Assert.Equal(-6,Ustxp.Load(fallback).tracks[0].Volume);
                } finally {
                    if (previous != null) manager.ExecuteCmd(new LoadProjectNotification(previous));
                }
                var wave = reopened.parts.OfType<UWavePart>().Single();
                Assert.Equal(File.ReadAllBytes(audio),File.ReadAllBytes(wave.FilePath));
                Assert.StartsWith(Path.Combine(moved,"media"),wave.FilePath);
                Assert.Equal(("track.wav",100,10,20),(wave.name,wave.trim,wave.fadein,wave.fadeout));
                var old = Ustxp.ReadForMigration(File.ReadAllText(origin),origin);
                Assert.Equal(old.tracks.Select(t => (t.Volume,t.Pan,t.Mute,t.Solo)),reopened.tracks.Select(t => (t.Volume,t.Pan,t.Mute,t.Solo)));
                File.Move(wave.FilePath,wave.FilePath+".unavailable");
                var missing = Formats.ReadProject(new[]{manifest})!.parts.OfType<UWavePart>().Single();
                Assert.StartsWith("[Missing]",missing.DisplayName);
                Assert.Equal(wave.FilePath,missing.FilePath);
            } finally { folder.Delete(true); }
        }

        [Fact]
        public void ReopenRestoresTheGestureCursorAndSameTickNoteIdentity() {
            if (!OperatingSystem.IsWindows()) return;
            using var dispatcher = OpenUtau.Test.TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
            var folder = Directory.CreateTempSubdirectory("utv-gesture-");
            var manager = DocManager.Inst;
            var previous = manager.Project;
            try {
                var fixture = Path.Combine(AppContext.BaseDirectory, "Files", "Format", "upstream-v0.10.ustxp");
                var source = Formats.ReadProject(new[] { fixture })!;
                source.parts.RemoveAll(part => part is UWavePart);
                var initial = source.parts.OfType<UVoicePart>().First();
                var twin = initial.notes.First().Clone();
                twin.lyric = "twin";
                initial.notes.Add(twin);
                string first = UtvProject.CreateCopy(Path.Combine(folder.FullName,"first"),source);
                Formats.LoadProject(new[] {first});
                var p = manager.Project;
                var part = p.parts.OfType<UVoicePart>().First();
                var note = part.notes.First(n => n.position == twin.position && n.lyric != "twin");
                var firstLyric = note.lyric;
                int firstLength = part.Duration;
                int pitch = note.tone;
                manager.StartUndoGroup();
                manager.ExecuteCmd(new ChangeNoteLyricCommand(part,note,"alpha"));
                manager.EndUndoGroup();
                manager.StartUndoGroup();
                manager.ExecuteCmd(new MoveNoteCommand(part,note,firstLength + 480,3));
                manager.ExecuteCmd(new ChangeNoteLyricCommand(part,note,"beta"));
                manager.EndUndoGroup();
                int extended = part.Duration;
                Assert.True(extended > firstLength);
                manager.StartUndoGroup();
                manager.ExecuteCmd(new ChangeNoteLyricCommand(part,note,"gamma"));
                manager.EndUndoGroup();
                manager.Undo();
                manager.Undo();
                Assert.Throws<IOException>(() => UtvProject.SaveExisting(first,p,() => throw new IOException("interrupted")));
                var unchanged = UtvProject.OpenCopy(first);
                Assert.DoesNotContain(unchanged.parts.OfType<UVoicePart>().Single().notes,n => n.lyric == "alpha");
                manager.ExecuteCmd(new SaveProjectNotification(""));
                Assert.True(manager.ChangesSaved);
                string middle = first;
                Formats.LoadProject(new[] {first});
                Formats.LoadProject(new[] {middle});
                part = manager.Project.parts.OfType<UVoicePart>().First();
                note = part.notes.Single(n => n.lyric == "alpha");
                Assert.Equal(twin.position,note.position);
                manager.Redo();
                Assert.Equal("beta",note.lyric);
                Assert.Equal(extended,part.Duration);
                manager.Redo();
                Assert.Equal("gamma",note.lyric);
                manager.Undo();
                manager.Undo();
                Assert.Equal(("alpha",twin.position,pitch,firstLength),(note.lyric,note.position,note.tone,part.Duration));
                Assert.Single(part.notes.Where(n => n.position == note.position && n.lyric == "twin"));
                manager.Undo();
                Assert.Equal(firstLyric,note.lyric);
                manager.StartUndoGroup();
                manager.ExecuteCmd(new ChangeNoteLyricCommand(part,note,"branch"));
                manager.EndUndoGroup();
                manager.Redo();
                Assert.Equal("branch",note.lyric);
                Assert.False(manager.GetRedoState(out _));
                string branch = UtvProject.CreateCopy(Path.Combine(folder.FullName,"branch"),manager.Project);
                Formats.LoadProject(new[] {branch});
                Assert.False(manager.GetRedoState(out _));
                manager.Undo();
                part = manager.Project.parts.OfType<UVoicePart>().First();
                note = part.notes.Single(n => n.lyric == firstLyric && n.position == twin.position);
                manager.StartUndoGroup();
                manager.ExecuteCmd(new ResizeNoteCommand(part,note,10));
                manager.EndUndoGroup();
                var unsupported = Path.Combine(folder.FullName,"unsupported");
                Assert.Throws<NotSupportedException>(() => UtvProject.CreateCopy(unsupported,manager.Project));
                Assert.False(Directory.Exists(unsupported));
            } finally {
                if (previous != null) manager.ExecuteCmd(new LoadProjectNotification(previous));
                folder.Delete(true);
            }
        }

        [Fact]
        public void DesktopCopyReopensThroughTheProjectDispatcher() {
            if (!OperatingSystem.IsWindows()) return;
            using var dispatcher = OpenUtau.Test.TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
            var folder = Directory.CreateTempSubdirectory("utv-desktop-test-");
            try {
                var fixture = Path.Combine(AppContext.BaseDirectory, "Files", "Format", "upstream-v0.10.ustxp");
                var source = File.ReadAllBytes(fixture);
                var p = Formats.ReadProject(new[] { fixture })!;
                var path = Path.Combine(folder.FullName, "Song.utv");
                Assert.Throws<FileNotFoundException>(() => UtvProject.CreateCopy(path, p));
                p.parts.RemoveAll(part => part is UWavePart);
                var file = UtvProject.CreateCopy(path, p);
                var result = Formats.ReadProject(new[] { file })!;
                Assert.Equal(p.name, result.name);
                Assert.Equal(p.tracks.Select(t => t.TrackName), result.tracks.Select(t => t.TrackName));
                Assert.Equal(p.parts.OfType<UVoicePart>().SelectMany(part => part.notes).Select(n => (n.tone, n.position, n.duration, n.lyric)),
                    result.parts.OfType<UVoicePart>().SelectMany(part => part.notes).Select(n => (n.tone, n.position, n.duration, n.lyric)));
                Assert.Equal(p.tracks[0].Volume, result.tracks[0].Volume);
                Assert.Equal(file, result.FilePath);
                Assert.True(result.Saved);
                Assert.Equal(fixture, p.FilePath);
                Assert.Equal(source, File.ReadAllBytes(fixture));
                var original = File.ReadAllBytes(file);
                Assert.Throws<IOException>(() => UtvProject.CreateCopy(path, p));
                Assert.Equal(original, File.ReadAllBytes(file));
                p.parts.Add(new UWavePart());
                var other = Path.Combine(folder.FullName, "Audio");
                Assert.Throws<NotSupportedException>(() => UtvProject.CreateCopy(other, p));
                Assert.False(Directory.Exists(other));
            } finally {
                folder.Delete(true);
            }
        }
    }
}
