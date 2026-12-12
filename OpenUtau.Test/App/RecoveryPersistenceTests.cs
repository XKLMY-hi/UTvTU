using System;
using System.IO;
using System.Linq;
using System.Reflection;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.App {
    [Collection("WorkspaceSession")]
    public class RecoveryPersistenceTests : IDisposable {
        readonly DocManagerTestSetup.ScopedDispatcher dispatcher =
            DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        readonly string directory = Path.Combine(Path.GetTempPath(), "utvtu-recovery-" + Guid.NewGuid().ToString("N"));
        readonly PropertyInfo dataPath = typeof(PathManager).GetProperty(nameof(PathManager.DataPath))!;
        readonly string previousDataPath = PathManager.Inst.DataPath;
        readonly Preferences.SerializablePreferences previousPreferences = Preferences.Default;
        readonly UProject previousProject = DocManager.Inst.Project;

        public RecoveryPersistenceTests() {
            Directory.CreateDirectory(directory);
            dataPath.SetValue(PathManager.Inst, directory);
            Preferences.Default = new Preferences.SerializablePreferences { RecoveryPath = "previous.ustxp" };
        }

        UProject Project() => new UProject {
            name = "Recovery", FilePath = Path.Combine(directory, "song.ustxp"), Saved = false,
        };

        [Fact]
        public void PitchCurvesAndRackReplayFromDeltasAndAcrossSaveCursors() {
            if (!OperatingSystem.IsWindows()) return;
            var manager = DocManager.Inst;
            var source = Formats.ReadProject(new[] { Path.Combine(AppContext.BaseDirectory,"Files","Format","upstream-v0.10.ustxp") })!;
            source.parts.RemoveAll(p => p is UWavePart);
            UVoicePart Part(UProject p) => p.parts.OfType<UVoicePart>().First();
            Part(source).curves.Clear();
            source.tracks[0].EffectRack = null;
            var path = UtvProject.CreateCopy(Path.Combine(directory,"curves"),source);
            Formats.LoadProject(new[] { path });
            var p = manager.Project;
            var part = Part(p);
            var track = p.tracks[0];
            var point = part.notes.First().pitch.data.Last();
            float oldY = point.Y;
            void Edit(params UCommand[] commands) {
                manager.StartUndoGroup();
                foreach (var cmd in commands) manager.ExecuteCmd(cmd);
                manager.EndUndoGroup();
            }
            bool prior = manager.EnableUtvRecovery;
            manager.EnableUtvRecovery = true;
            try {
                Edit(TrackMixCommands.Volume(track,-5));
                Edit(new MovePitchPointCommand(part,point,0,3),new MovePitchPointCommand(part,point,0,4));
                Edit(new SetCurveCommand(p,part,"pitd",120,75,0,0),new SetCurveCommand(p,part,"pitd",240,100,120,75));
                Edit(new SetCurveCommand(p,part,"dyn",120,20,0,0));
                Edit(new SetMaskedCurveCommand(part,"custom",0,0.25f,25,0.75f));
                Edit(TrackRackCommands.Add(track,TrackEffectKind.Eq));
                var id = track.EffectRack!.Last().Id;
                Edit(TrackRackCommands.Settings(track,id,new UMixFx { Enabled=true, EqLowDb=4.5 }));
                Edit(TrackRackCommands.Power(track,id,false));
                void Check(UProject project) {
                    var voice = Part(project);
                    Assert.Equal(oldY+7,voice.notes.First().pitch.data.Last().Y);
                    Assert.Equal(100,voice.curves.Single(c => c.abbr=="pitd").Sample(240));
                    Assert.Equal(20,voice.curves.Single(c => c.abbr=="dyn").Sample(120));
                    Assert.True(voice.maskedCurves.Single().TrySample(25,out var value));
                    Assert.Equal(0.75f,value);
                    var eq = project.tracks[0].EffectRack!.Single(e => e.Id == id);
                    Assert.Equal(id,eq.Id);
                    Assert.False(eq.Settings!.Enabled);
                    Assert.Equal(4.5,eq.Settings.EqLowDb);
                    Assert.All(UtvHistory.For(project)!.Groups,g => Assert.Single(g.Commands));
                }
                Assert.True(UtvProject.HasCurrentRecovery(p));
                Check(UtvProject.OpenCopy(Preferences.Default.RecoveryPath));
                UtvProject.SaveExisting(path,p);
                Formats.LoadProject(new[] { path });
                Check(manager.Project);
                manager.Undo();
                Assert.True(manager.Project.tracks[0].EffectRack!.Single(e => e.Id == id).Settings!.Enabled);
                for (int i=0;i<6;i++) manager.Undo();
                Assert.Null(manager.Project.tracks[0].EffectRack);
                Assert.Empty(Part(manager.Project).maskedCurves);
                Assert.All(Part(manager.Project).curves,c => Assert.Empty(c.xs));
                Assert.Equal(oldY,Part(manager.Project).notes.First().pitch.data.Last().Y);
                UtvProject.SaveExisting(path,manager.Project);
                Formats.LoadProject(new[] { path });
                for (int i=0;i<7;i++) manager.Redo();
                Check(manager.Project);
                Edit(TrackRackCommands.Remove(manager.Project.tracks[0],id));
                Assert.DoesNotContain(UtvProject.OpenCopy(Preferences.Default.RecoveryPath).tracks[0].EffectRack!,e => e.Id == id);
                Edit(TrackMixCommands.SetMixFx(manager.Project.tracks[0],null));
                UtvProject.SaveExisting(path,manager.Project);
                Formats.LoadProject(new[] { path });
                Assert.Null(manager.Project.tracks[0].MixFx);
                manager.Undo();
                Assert.Equal(3.5,manager.Project.tracks[0].MixFx.EqLowDb);
            } finally {
                UtvProject.CloseRecovery(manager.Project);
                manager.EnableUtvRecovery = prior;
            }
        }

        [Fact]
        public void UtvLogTrimsUndoHistoryAndRetriesAfterLockedFile() {
            if (!OperatingSystem.IsWindows()) return;
            var manager = DocManager.Inst;
            var source = Formats.ReadProject(new[] { Path.Combine(AppContext.BaseDirectory,"Files","Format","upstream-v0.10.ustxp") })!;
            source.parts.RemoveAll(p => p is UWavePart);
            var path = UtvProject.CreateCopy(Path.Combine(directory,"limited"),source);
            Formats.LoadProject(new[] { path });
            Preferences.Default.UndoLimit = 2;
            bool prior = manager.EnableUtvRecovery;
            manager.EnableUtvRecovery = true;
            void Volume(double value) {
                manager.StartUndoGroup();
                manager.ExecuteCmd(TrackMixCommands.Volume(manager.Project.tracks[0],value));
                manager.EndUndoGroup();
            }
            try {
                Volume(-1);
                var log = Preferences.Default.RecoveryPath;
                Volume(-2);
                Volume(-3);
                manager.Undo();
                using (var db = new UtvProject.Database(log,1)) {
                    Assert.Equal("4",db.Read("SELECT count(*) FROM recovery"));
                }
                var recovered = UtvProject.OpenCopy(log);
                Assert.Equal(-2,recovered.tracks[0].Volume);
                Assert.Equal(2,UtvHistory.For(recovered)!.Groups.Length);
                Assert.Equal(1,UtvHistory.For(recovered)!.Cursor);
                using (var locked = File.Open(log,FileMode.Open,FileAccess.Read,FileShare.None)) {
                    Volume(-5);
                    Assert.False(UtvProject.HasCurrentRecovery(manager.Project));
                    manager.AutoSave();
                    Assert.EndsWith(".ustxp",Preferences.Default.RecoveryPath);
                    Assert.Equal(-5,Ustxp.Load(Preferences.Default.RecoveryPath).tracks[0].Volume);
                }
                Assert.Equal(-2,UtvProject.OpenCopy(log).tracks[0].Volume);
                Volume(-6);
                Assert.True(UtvProject.HasCurrentRecovery(manager.Project));
                Assert.Equal(-6,UtvProject.OpenCopy(log).tracks[0].Volume);
                Assert.Equal(2,UtvHistory.For(UtvProject.OpenCopy(log))!.Cursor);
                manager.ExecuteCmd(new LoadProjectNotification(recovered));
                manager.Redo();
                Assert.Equal(-3,manager.Project.tracks[0].Volume);
                var copy = UtvProject.CreateCopy(Path.Combine(directory,"saved-copy"),manager.Project);
                Assert.Equal(-3,UtvProject.OpenCopy(copy).tracks[0].Volume);
            } finally {
                manager.EnableUtvRecovery = prior;
            }
        }

        [Fact]
        public void UtvLogRecoversBranchesWithoutOverwritingTheSavedProject() {
            if (!OperatingSystem.IsWindows()) return;
            var manager = DocManager.Inst;
            var source = Formats.ReadProject(new[] { Path.Combine(AppContext.BaseDirectory,"Files","Format","upstream-v0.10.ustxp") })!;
            source.parts.RemoveAll(p => p is UWavePart);
            var path = UtvProject.CreateCopy(Path.Combine(directory,"journal"),source);
            var original = File.ReadAllBytes(path);
            Formats.LoadProject(new[] { path });
            var p = manager.Project;
            var part = p.parts.OfType<UVoicePart>().First();
            var note = part.notes.First();
            void Edit(UCommand cmd) {
                manager.StartUndoGroup();
                manager.ExecuteCmd(cmd);
                manager.EndUndoGroup();
            }
            string Lyric(UProject project) => project.parts.OfType<UVoicePart>().First().notes.First().lyric;
            bool prior = manager.EnableUtvRecovery;
            manager.EnableUtvRecovery = true;
            try {
                Edit(new ChangeNoteLyricCommand(part,note,"base"));
                var log = Preferences.Default.RecoveryPath;
                Assert.True(File.Exists(log));
                Edit(new ChangeNoteLyricCommand(part,note,"delta"));
                Edit(TrackMixCommands.Volume(p.tracks[0],-7));
                manager.Undo();
                var recovered = Formats.ReadProject(new[] { log })!;
                Assert.Equal("delta",Lyric(recovered));
                Assert.False(recovered.Saved);
                Assert.Empty(recovered.FilePath);
                Assert.Equal(2,UtvHistory.For(recovered)!.Cursor);
                manager.Redo();
                Assert.Equal(-7,UtvProject.OpenCopy(log).tracks[0].Volume);
                manager.Undo();
                manager.Undo();
                Edit(new ChangeNoteLyricCommand(part,note,"branch"));
                manager.AutoSave();
                Assert.Equal(log,Preferences.Default.RecoveryPath);
                using (var db = new UtvProject.Database(log,1)) {
                    Assert.Equal("8",db.Read("SELECT count(*) FROM recovery"));
                    Assert.Equal("undo",db.Read("SELECT payload FROM recovery WHERE seq=3"));
                }
                Assert.Equal(original,File.ReadAllBytes(path));
                Assert.Throws<IOException>(() => UtvProject.SaveExisting(path,p,() => throw new IOException()));
                recovered = UtvProject.OpenCopy(log);
                Assert.Equal("branch",Lyric(recovered));
                Assert.Equal(2,UtvHistory.For(recovered)!.Groups.Length);
                Edit(new AddNoteCommand(part,p.CreateNote(66,part.Duration+120,120)));
                Assert.Equal(part.notes.Count,UtvProject.OpenCopy(log).parts.OfType<UVoicePart>().First().notes.Count);
                manager.ExecuteCmd(new SaveProjectNotification(""));
                Assert.False(File.Exists(log));
                Assert.Empty(Preferences.Default.RecoveryPath);
                Assert.Equal("branch",Lyric(UtvProject.OpenCopy(path)));
            } finally {
                manager.EnableUtvRecovery = prior;
            }
        }

        [Fact]
        public void CompletedDragsPersistAsSingleTransitionsAndRollbackNeverReachesBackup() {
            if (!OperatingSystem.IsWindows()) return;
            var manager = DocManager.Inst;
            var source = Formats.ReadProject(new[] { Path.Combine(AppContext.BaseDirectory,"Files","Format","upstream-v0.10.ustxp") })!;
            source.parts.RemoveAll(p => p is UWavePart);
            var path = UtvProject.CreateCopy(Path.Combine(directory,"song"),source);
            Formats.LoadProject(new[] { path });
            var backup = Path.Combine(Path.GetDirectoryName(path)!,Path.GetFileNameWithoutExtension(path)+"-autosave.ustxp");
            var part = manager.Project.parts.OfType<UVoicePart>().First();
            var note = part.notes.First();
            int tick = note.position;
            var track = manager.Project.tracks[0];
            double volume = track.Volume;
            manager.StartUndoGroup();
            manager.ExecuteCmd(TrackMixCommands.Volume(track,-15));
            manager.AutoSave();
            Assert.False(File.Exists(backup));
            manager.RollBackUndoGroup();
            manager.EndUndoGroup();
            Assert.Equal(volume,track.Volume);
            manager.StartUndoGroup("move");
            for (int i = 0; i < 20; i++) manager.ExecuteCmd(new MoveNoteCommand(part,note,1,0));
            manager.EndUndoGroup();
            manager.StartUndoGroup("mix");
            for (int i = 1; i <= 10; i++) manager.ExecuteCmd(TrackMixCommands.Volume(track,-i));
            manager.EndUndoGroup();
            manager.AutoSave();
            Assert.True(File.Exists(backup));
            manager.Undo();
            Assert.Equal(volume,track.Volume);
            UtvProject.SaveExisting(path,manager.Project);
            Formats.LoadProject(new[] { path });
            var history = UtvHistory.For(manager.Project)!;
            Assert.Equal(1,history.Cursor);
            Assert.Equal(new[] { "move","mix" },history.Groups.Select(g => g.NameKey));
            Assert.All(history.Groups,g => Assert.Single(g.Commands));
            var reopened = manager.Project.parts.OfType<UVoicePart>().First().notes.First();
            Assert.Equal(tick+20,reopened.position);
            manager.Undo();
            Assert.Equal(tick,reopened.position);
            manager.Redo();
            manager.Redo();
            Assert.Equal(tick+20,reopened.position);
            Assert.Equal(-10,manager.Project.tracks[0].Volume);
        }

        [Fact]
        public void RecoverySave_PublishesCompleteFileWithoutChangingDocumentIdentity() {
            var project = Project();
            project.tracks[0].Volume = -7;
            string path = Path.Combine(directory, "recovery.ustxp");
            Assert.True(Ustxp.TryAutoSave(path, project));
            Assert.Equal(project.FilePath, Path.Combine(directory, "song.ustxp"));
            Assert.False(project.Saved);
            Assert.Equal(path, Preferences.Default.RecoveryPath);
            var loaded = Ustxp.Load(path);
            Assert.Equal("Recovery", loaded.name);
            Assert.Equal(-7, loaded.tracks[0].Volume);
            Assert.Null(project.voiceParts);
            Assert.Null(project.waveParts);
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }

        [Fact]
        public void FailedReplacement_PreservesLastRecoveryAndCleansSerializationState() {
            var project = Project();
            string path = Path.Combine(directory, "recovery.ustxp");
            File.WriteAllText(path, "last valid recovery");
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)) {
                Assert.False(Ustxp.TryAutoSave(path, project));
            }
            Assert.Equal("last valid recovery", File.ReadAllText(path));
            Assert.Equal("previous.ustxp", Preferences.Default.RecoveryPath);
            Assert.Null(project.voiceParts);
            Assert.Null(project.waveParts);
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }

        [Fact]
        public void BackupDoesNotCreateAnotherAutosave() {
            var project = Project();
            project.FilePath = Path.Combine(directory, "song-AUTOSAVE.ustxp");
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            DocManager.Inst.MarkProjectModified();
            bool warned = false;
            DocManager.Inst.AutoSave(() => warned = true);
            Assert.True(warned);
            Assert.Empty(Directory.GetFiles(directory, "*-autosave.ustxp"));
        }

        [Fact]
        public void FailedRecoveryLocator_IsReportedAndRemainsEligibleForRetry() {
            var project = Project();
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            DocManager.Inst.MarkProjectModified();
            Directory.CreateDirectory(PathManager.Inst.PrefsFilePath); // Block preferences publication.
            DocManager.Inst.AutoSave();
            Assert.Equal("previous.ustxp", Preferences.Default.RecoveryPath);
            project.name = "Latest edit";
            Directory.Delete(PathManager.Inst.PrefsFilePath); // This owned directory is empty.
            DocManager.Inst.AutoSave();
            string path = Path.Combine(directory, "song-autosave.ustxp");
            Assert.Equal(path, Preferences.Default.RecoveryPath);
            Assert.Equal("Latest edit", Ustxp.Load(path).name); // Failed checkpoint did not suppress retry.
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }

        [Fact]
        public void FailedPreferencesWrite_PreservesPreviouslyPersistedSettings() {
            Assert.True(Preferences.TrySave());
            string path = PathManager.Inst.PrefsFilePath;
            string previous = File.ReadAllText(path);
            Preferences.Default.RecoveryPath = "new.ustxp";
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)) {
                Assert.False(Preferences.TrySave());
            }
            Assert.Equal(previous, File.ReadAllText(path));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }

        public void Dispose() {
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(previousProject));
            Preferences.Default = previousPreferences;
            dataPath.SetValue(PathManager.Inst, previousDataPath);
            dispatcher.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }
}
