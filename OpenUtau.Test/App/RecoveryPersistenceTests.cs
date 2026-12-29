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
    public partial class RecoveryPersistenceTests : IDisposable {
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

        UProject Project() {
            var project = OpenUtau.Core.Format.Ustx.Create();
            project.name = "Recovery";
            project.FilePath = Path.Combine(directory, "song.ustx");
            project.Saved = false;
            return project;
        }

        [Fact]
        public void GroupAndSendSurviveRecoveryDeltasAndRollback() {
            var manager = DocManager.Inst;
            var p = Project();
            manager.ExecuteCmd(new LoadProjectNotification(p));
            bool prior = manager.EnableUtvRecovery;
            manager.EnableUtvRecovery = true;
            try {
                var track = p.tracks[0];
                var bus = UMixBus.Create("Room", MixBusKind.Reverb);
                var group = UMixBus.Create("Lead", MixBusKind.Group);
                var bank = new MixBusBank([group, bus]);
                var route = TrackRouting.Direct.Output(group.Id).Send(bus.Id, -9);
                manager.StartUndoGroup();
                manager.ExecuteCmd(new SetMixRoutingCommand(p, bank));
                manager.EndUndoGroup();
                string log = Preferences.Default.RecoveryPath;
                manager.StartUndoGroup();
                manager.ExecuteCmd(new SetMixRoutingCommand(p, bank,
                    new System.Collections.Generic.Dictionary<UTrack, TrackRouting> { [track] = route }));
                manager.EndUndoGroup();
                Assert.True(UtvProject.OpenCopy(log).tracks[0].Routing.Same(route));
                manager.Undo();
                Assert.True(UtvProject.OpenCopy(log).tracks[0].Routing.IsDirect);
                manager.Redo();
                Assert.True(UtvProject.OpenCopy(log).tracks[0].Routing.Same(route));
            } finally {
                UtvProject.CloseRecovery(p);
                manager.EnableUtvRecovery = prior;
            }
        }

        [Fact]
        public void AutomationChangesAndBothCursorDirectionsRecoverOnTopOfAnEmptyLane() {
            var manager = DocManager.Inst;
            var p = Project();
            manager.ExecuteCmd(new LoadProjectNotification(p));
            bool prior = manager.EnableUtvRecovery;
            manager.EnableUtvRecovery = true;
            try {
                var track = p.tracks[0];
                var line = new UTrackAutomation([new(120, -9), new(720, 6)], [new(240, 60)]);
                manager.StartUndoGroup();
                manager.ExecuteCmd(TrackMixCommands.Volume(track, -3));
                manager.EndUndoGroup();
                string log = Preferences.Default.RecoveryPath;
                manager.StartUndoGroup();
                manager.ExecuteCmd(new SetTrackAutomationCommand(track, line));
                manager.EndUndoGroup();
                Assert.True(UtvProject.OpenCopy(log).tracks[0].Automation.Same(line));
                manager.Undo();
                Assert.True(UtvProject.OpenCopy(log).tracks[0].Automation.IsEmpty);
                manager.Redo();
                Assert.True(UtvProject.OpenCopy(log).tracks[0].Automation.Same(line));
            } finally {
                UtvProject.CloseRecovery(p);
                manager.EnableUtvRecovery = prior;
            }
        }

        [Fact]
        public void NamedUtvSaveRejectsRetiredFormatsWithoutSwitchingTheSession() {
            var manager = DocManager.Inst;
            var p = OpenUtau.Core.Format.Ustx.Create();
            manager.ExecuteCmd(new LoadProjectNotification(p));
            bool prior = manager.EnableUtvRecovery;
            manager.EnableUtvRecovery = true;
            string path = Path.Combine(directory,"mix.utv");
            string classic = Path.Combine(directory,"legacy.ustxp");
            void Edit(UCommand cmd) {
                manager.StartUndoGroup();
                manager.ExecuteCmd(cmd);
                manager.EndUndoGroup();
            }
            try {
                Assert.Equal("mix.utv",OpenUtau.App.FilePicker.ProjectPath("mix"));
                Assert.Equal("mix.utv",OpenUtau.App.FilePicker.ProjectPath("mix.USTXP"));
                Assert.Equal("mix.UTV",OpenUtau.App.FilePicker.ProjectPath("mix.UTV"));
                Assert.Equal("mix.v3.utv",OpenUtau.App.FilePicker.ProjectPath("mix.v3"));
                Assert.DoesNotContain("*.ustxp", OpenUtau.App.FilePicker.ProjectFiles.Patterns!);
                Edit(TrackMixCommands.Volume(p.tracks[0],-3));
                var firstLog = Preferences.Default.RecoveryPath;
                Assert.True(UtvProject.HasCurrentRecovery(p));
                Assert.Equal(-3,UtvProject.OpenCopy(firstLog).tracks[0].Volume);
                var save = new SaveProjectNotification(path);
                manager.ExecuteCmd(save);
                Assert.True(save.Succeeded);
                Assert.Same(p,manager.Project);
                Assert.Equal(path,p.FilePath);
                Assert.True(manager.ChangesSaved);
                Assert.False(File.Exists(firstLog));
                Assert.Same(manager.CopyHistory,UtvHistory.For(p));
                Preferences.AddRecentFileIfEnabled(path);
                Assert.Equal(path,Preferences.Default.RecentFiles.First());
                manager.Undo();
                manager.ExecuteCmd(new SaveProjectNotification(""));
                Assert.Equal(0,UtvProject.OpenCopy(path).tracks[0].Volume);
                manager.Redo();
                Edit(new UnrecordedTimingEdit(p,143));
                Edit(TrackMixCommands.Volume(p.tracks[0],-7));
                Assert.Equal((1,0,2),manager.GetUtvCopyCounts());
                var log = Preferences.Default.RecoveryPath;
                var recovered = UtvProject.OpenCopy(log);
                Assert.Equal(143,recovered.tempos[0].bpm);
                Assert.Equal(-7,recovered.tracks[0].Volume);
                Assert.Single(UtvHistory.For(recovered)!.Groups);
                using (var db = new UtvProject.Database(log,1))
                    Assert.Equal("2",db.Read("SELECT count(*) FROM recovery"));
                var original = File.ReadAllBytes(path);
                Assert.Throws<NotSupportedException>(() => UtvProject.SaveExisting(path,p));
                Assert.Equal(original,File.ReadAllBytes(path));
                var confirmed = new SaveProjectNotification("") { AllowPartialHistory=true };
                manager.ExecuteCmd(confirmed);
                Assert.True(confirmed.Succeeded);
                Assert.False(File.Exists(log));
                Assert.Equal((1,0,2),manager.GetUtvCopyCounts());
                var opened = UtvProject.OpenCopy(path);
                Assert.Equal(143,opened.tempos[0].bpm);
                Assert.Single(UtvHistory.For(opened)!.Groups);
                var savedUtv = File.ReadAllBytes(path);
                Edit(TrackMixCommands.Volume(p.tracks[0],-9));
                var checkpoint = Preferences.Default.RecoveryPath;
                foreach (var ext in new[] { ".ustxp", ".ust", ".ustx" }) {
                    var file = Path.ChangeExtension(classic, ext);
                    File.WriteAllText(file, "original");
                    var attempt = new SaveProjectNotification(file) { Overwrite = true };
                    manager.ExecuteCmd(attempt);
                    Assert.False(attempt.Succeeded);
                    Assert.Equal("original", File.ReadAllText(file));
                    Assert.Equal(path, p.FilePath);
                    Assert.Same(manager.CopyHistory, UtvHistory.For(p));
                    Assert.False(manager.ChangesSaved);
                    Assert.Equal(checkpoint, Preferences.Default.RecoveryPath);
                }
                Assert.Equal(savedUtv,File.ReadAllBytes(path));
                manager.ExecuteCmd(new SaveProjectNotification("") { AllowPartialHistory = true });
                Assert.Equal(-9,UtvProject.OpenCopy(path).tracks[0].Volume);
                Assert.False(UtvProject.HasCurrentRecovery(p));
            } finally {
                UtvProject.CloseRecovery(p);
                manager.EnableUtvRecovery = prior;
            }
        }

        [Fact]
        public void NamedUtvReopensAfterInterruptedSqliteWrite() {
            var manager = DocManager.Inst;
            var p = OpenUtau.Core.Format.Ustx.Create();
            manager.ExecuteCmd(new LoadProjectNotification(p));
            string path = Path.Combine(directory,"song.utv");
            string interrupted = Path.Combine(directory,"interrupted.utv");
            manager.ExecuteCmd(new SaveProjectNotification(path));
            // Capture the on-disk state after dirty pages spill, before COMMIT.
            // The working database itself rolls back on disposal.
            using (var db = new UtvProject.Database(path,2)) {
                db.Run("PRAGMA cache_size=1");
                db.Run("BEGIN IMMEDIATE");
                db.Run("UPDATE revision SET body=zeroblob(1048576)");
                File.Copy(path,interrupted);
                File.Copy(path+"-journal",interrupted+"-journal");
            }
            Assert.True(new FileInfo(interrupted).Length > new FileInfo(path).Length);
            Assert.Throws<IOException>(() => UtvProject.SaveAs(interrupted,p,false,true));
            var restored = UtvProject.OpenCopy(interrupted);
            Assert.Equal(interrupted,restored.FilePath);
            Assert.Single(restored.tracks);
            Assert.False(File.Exists(interrupted+"-journal"));
            Assert.Equal(new FileInfo(path).Length,new FileInfo(interrupted).Length);
        }

        [Fact]
        public void NamedUtvPublishesMediaBeforeManifestAndPreservesOldFilesOnFailure() {
            var manager = DocManager.Inst;
            var p = OpenUtau.Core.Format.Ustx.Create();
            manager.ExecuteCmd(new LoadProjectNotification(p));
            string wave = Path.Combine(directory,"input.wav");
            using (var writer = new NAudio.Wave.WaveFileWriter(wave,new NAudio.Wave.WaveFormat(44100,16,1)))
                writer.Write(new byte[88200],0,88200);
            OpenUtau.App.ViewModels.MainWindowViewModel.ImportAudioOnNewTrack(p,wave);
            var part = p.parts.OfType<UWavePart>().Single();
            part.Peaks?.GetAwaiter().GetResult();
            string path = Path.Combine(directory,"song.utv");
            var request = new SaveProjectNotification(path);
            manager.ExecuteCmd(request);
            Assert.True(request.Succeeded);
            Assert.StartsWith(Path.Combine(directory,"media"),part.FilePath);
            Assert.Equal(File.ReadAllBytes(wave),File.ReadAllBytes(part.FilePath));
            var destination = Path.Combine(directory,"other.utv");
            File.WriteAllText(destination,"original");
            Assert.Throws<IOException>(() => UtvProject.SaveAs(destination,p,false,false));
            Assert.Throws<IOException>(() => UtvProject.SaveAs(destination,p,false,true,
                () => throw new IOException("disk full",unchecked((int)0x80070070))));
            Assert.Equal("original",File.ReadAllText(destination));
            Assert.Empty(Directory.GetFiles(directory,"*.tmp"));
            Assert.Equal(path,p.FilePath);
            var branch = Path.Combine(Directory.CreateDirectory(Path.Combine(directory,"branch")).FullName,"song.utv");
            manager.ExecuteCmd(new SaveProjectNotification(branch));
            Assert.Equal(branch,p.FilePath);
            Assert.StartsWith(Path.Combine(directory,"branch","media"),part.FilePath);
            // Opening the original starts another decoder. Verify the media is still
            // readable after Save As and let the decoder release it before teardown.
            var original = Assert.Single(UtvProject.OpenCopy(path).parts.OfType<UWavePart>());
            Assert.True(File.Exists(original.FilePath));
            using var stop = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));
            Assert.Null(original.WaitForSamples(stop.Token));
            Assert.NotNull(original.Samples);
            Assert.Equal(part.Samples.Length, original.Samples.Length);
            part.FilePath = Path.Combine(directory,"absent.wav");
            var missing = Path.Combine(directory,"missing.utv");
            Assert.Throws<FileNotFoundException>(() => UtvProject.SaveAs(missing,p,false,false));
            Assert.False(File.Exists(missing));
            Assert.Equal(branch,p.FilePath);
        }

        [Fact]
        public void PitchCurvesAndRackReplayFromDeltasAndAcrossSaveCursors() {
            if (!OperatingSystem.IsWindows()) return;
            var manager = DocManager.Inst;
            var source = LegacyProjectFixture.Read(Path.Combine(AppContext.BaseDirectory,"Files","Format","upstream-v0.10.ustxp"));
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

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void UtvLogTrimsUndoHistoryAndRetriesAfterLockedFile(bool background) {
            if (!OperatingSystem.IsWindows()) return;
            var manager = DocManager.Inst;
            var source = LegacyProjectFixture.Read(Path.Combine(AppContext.BaseDirectory,"Files","Format","upstream-v0.10.ustxp"));
            source.parts.RemoveAll(p => p is UWavePart);
            var path = UtvProject.CreateCopy(Path.Combine(directory,"limited"),source);
            Formats.LoadProject(new[] { path });
            Preferences.Default.UndoLimit = 2;
            var prior = (manager.EnableUtvRecovery, manager.BackgroundUtvRecovery);
            manager.BackgroundUtvRecovery = background;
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
                if (background) Assert.True(UtvProject.HasCurrentRecovery(manager.Project));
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
                    string fallback = Preferences.Default.RecoveryPath;
                    Assert.EndsWith(".utv",fallback);
                    Assert.NotEqual(log, fallback);
                    Assert.True(UtvProject.HasCurrentRecovery(manager.Project));
                    var check = UtvProject.OpenCopy(fallback);
                    Assert.Equal(-5,check.tracks[0].Volume);
                    Assert.Equal(2, UtvHistory.For(check)!.Cursor);
                    Assert.Empty(check.FilePath);
                    Assert.False(check.Saved);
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
                (manager.EnableUtvRecovery, manager.BackgroundUtvRecovery) = prior;
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void UtvLogRecoversBranchesWithoutOverwritingTheSavedProject(bool background) {
            if (!OperatingSystem.IsWindows()) return;
            var manager = DocManager.Inst;
            var source = LegacyProjectFixture.Read(Path.Combine(AppContext.BaseDirectory,"Files","Format","upstream-v0.10.ustxp"));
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
            var prior = (manager.EnableUtvRecovery, manager.BackgroundUtvRecovery);
            manager.BackgroundUtvRecovery = background;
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
                (manager.EnableUtvRecovery, manager.BackgroundUtvRecovery) = prior;
            }
        }

        [Fact]
        public void CompletedDragsPersistAsSingleTransitionsAndRollbackNeverReachesBackup() {
            if (!OperatingSystem.IsWindows()) return;
            var manager = DocManager.Inst;
            var source = LegacyProjectFixture.Read(Path.Combine(AppContext.BaseDirectory,"Files","Format","upstream-v0.10.ustxp"));
            source.parts.RemoveAll(p => p is UWavePart);
            var path = UtvProject.CreateCopy(Path.Combine(directory,"song"),source);
            Formats.LoadProject(new[] { path });
            var previous = Preferences.Default.RecoveryPath;
            var part = manager.Project.parts.OfType<UVoicePart>().First();
            var note = part.notes.First();
            int tick = note.position;
            var track = manager.Project.tracks[0];
            double volume = track.Volume;
            manager.StartUndoGroup();
            manager.ExecuteCmd(TrackMixCommands.Volume(track,-15));
            manager.AutoSave();
            Assert.Equal(previous, Preferences.Default.RecoveryPath);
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
            string backup = Preferences.Default.RecoveryPath;
            Assert.NotEqual(previous, backup);
            Assert.EndsWith(".utv", backup);
            var checkpoint = UtvProject.OpenCopy(backup);
            Assert.Equal(-10, checkpoint.tracks[0].Volume);
            Assert.Equal(2, UtvHistory.For(checkpoint)!.Cursor);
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
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            Assert.True(UtvProject.TryCheckpoint(project));
            Assert.Equal(Path.Combine(directory, "song.ustx"), project.FilePath);
            Assert.False(project.Saved);
            var path = Preferences.Default.RecoveryPath;
            Assert.EndsWith(".utv", path);
            var loaded = UtvProject.OpenCopy(path);
            Assert.Equal("Recovery", loaded.name);
            Assert.Equal(-7, loaded.tracks[0].Volume);
            Assert.Empty(loaded.FilePath);
            Assert.False(loaded.Saved);
            Assert.Null(project.voiceParts);
            Assert.Null(project.waveParts);
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }

        [Fact]
        public void FailedReplacement_PreservesLastRecoveryAndCleansSerializationState() {
            var project = Project();
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            Assert.True(UtvProject.TryCheckpoint(project));
            string path = Preferences.Default.RecoveryPath;
            project.name = "Newer";
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)) {
                Assert.False(UtvProject.TryCheckpoint(project));
            }
            Assert.Equal("Recovery", UtvProject.OpenCopy(path).name);
            Assert.Equal(path, Preferences.Default.RecoveryPath);
            Assert.Null(project.voiceParts);
            Assert.Null(project.waveParts);
            Assert.True(UtvProject.TryCheckpoint(project));
            Assert.Equal("Newer", UtvProject.OpenCopy(path).name);
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }

        [Fact]
        public void RecoveredEditsUseANewUtvCheckpointWithoutRewritingTheSource() {
            var project = Project();
            File.WriteAllText(project.FilePath, "do not touch");
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project) { FromRecovery = true });
            DocManager.Inst.MarkProjectModified();
            bool warned = false;
            DocManager.Inst.AutoSave(() => warned = true);
            Assert.True(warned);
            Assert.EndsWith(".utv", Preferences.Default.RecoveryPath);
            Assert.Equal("do not touch", File.ReadAllText(project.FilePath));
            Assert.Empty(Directory.GetFiles(directory, "*.ustxp", SearchOption.AllDirectories));
        }

        [Fact]
        public void CrashRecoveryKeepsUndoForAnImportedProjectAndNeverWritesToItsFolder() {
            var manager = DocManager.Inst;
            var project = Project();
            manager.ExecuteCmd(new LoadProjectNotification(project));
            bool prior = manager.EnableUtvRecovery;
            try {
                manager.EnableUtvRecovery = false;
                manager.StartUndoGroup();
                manager.ExecuteCmd(TrackMixCommands.Volume(project.tracks[0], -8));
                manager.EndUndoGroup();
                typeof(DocManager).GetMethod("CrashSave", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(manager, null);
                string path = Preferences.Default.RecoveryPath;
                Assert.EndsWith(".utv", path);
                Assert.Equal(PathManager.Inst.BackupsPath, Path.GetDirectoryName(path));
                var loaded = UtvProject.OpenCopy(path);
                Assert.Equal(-8, loaded.tracks[0].Volume);
                Assert.Equal(1, UtvHistory.For(loaded)!.Cursor);
                Assert.False(File.Exists(project.FilePath));
            } finally { manager.EnableUtvRecovery = prior; }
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
            string path = Preferences.Default.RecoveryPath;
            Assert.EndsWith(".utv", path);
            Assert.Equal("Latest edit", UtvProject.OpenCopy(path).name); // Failed checkpoint did not suppress retry.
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
