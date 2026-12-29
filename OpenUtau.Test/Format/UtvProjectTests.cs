using System;
using System.IO;
using System.Linq;
using OpenUtau.Core.Format;
using OpenUtau.Test.TestSupport;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.Format {
    [CollectionDefinition("UtvDesktop", DisableParallelization = true)]
    public class UtvDesktopCollection { }

    [Collection("UtvDesktop")]
    public class UtvProjectTests {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void FirstUtvCopyPreservesEditingBeforeTheCopyAndTheRedoCursor(bool fromUstxp) {
            using var dispatcher = OpenUtau.Test.TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true,installScheduler:false);
            var manager = DocManager.Inst;
            var previous = manager.Project;
            var folder = Directory.CreateTempSubdirectory("utv-first-copy-");
            try {
                var blank = OpenUtau.Core.Format.Ustx.Create();
                blank.tracks.Add(new UTrack(blank) { TrackNo = 1 });
                if (fromUstxp) {
                    string original = Path.Combine(folder.FullName,"original.ustxp");
                    File.WriteAllText(original,ProjectYaml.Encode(blank));
                    var migrated = UtvProject.ConvertUstxpFile(original, Path.Combine(folder.FullName, "original.utv"), out _);
                    Formats.LoadProject([migrated]);
                } else manager.ExecuteCmd(new LoadProjectNotification(blank));
                var p = manager.Project;
                var part = new UVoicePart { trackNo=0, position=0, Duration=7680 };
                void Gesture(string key, params UCommand[] commands) {
                    manager.StartUndoGroup(key);
                    foreach (var cmd in commands) manager.ExecuteCmd(cmd);
                    manager.EndUndoGroup();
                }
                Gesture("command.part.add",new AddPartCommand(p,part));
                manager.StartUndoGroup("command.part.move");
                for (int i=1;i<=32;i++) manager.ExecuteCmd(new MovePartCommand(p,part,15*i,0));
                manager.EndUndoGroup();
                var note = p.CreateNote(60,120,120);
                manager.StartUndoGroup("command.note.add");
                manager.ExecuteCmd(new AddNoteCommand(part,note));
                for (int i=1;i<=24;i++) {
                    manager.ExecuteCmd(new ResizeNoteCommand(part,note,15));
                    manager.ExecuteCmd(new VibratoLengthCommand(part,note,i<20 ? 0 : 65));
                }
                manager.EndUndoGroup();
                Gesture("command.part.move",new MovePartCommand(p,part,960,1));
                Gesture("command.track.volume",TrackMixCommands.Volume(p.tracks[0],-8));
                Gesture("command.track.volume",TrackMixCommands.Volume(p.tracks[0],-3));
                manager.Undo();
                string manifest = UtvProject.CreateCopy(Path.Combine(folder.FullName,"first"),p);
                Assert.Same(p,manager.Project);
                Formats.LoadProject(new[]{manifest});
                Assert.True(manager.GetUndoState(out var undo));
                Assert.Equal("command.track.volume",undo);
                Assert.True(manager.GetRedoState(out _));
                var reopened = manager.Project;
                var voice = Assert.Single(reopened.parts.OfType<UVoicePart>());
                Assert.Equal((960,1),(voice.position,voice.trackNo));
                Assert.Equal(-8,reopened.tracks[0].Volume);
                manager.Redo();
                Assert.Equal(-3,reopened.tracks[0].Volume);
                manager.Undo();
                manager.Undo();
                manager.Undo();
                Assert.Equal((480,0),(voice.position,voice.trackNo));
                manager.ExecuteCmd(new SaveProjectNotification(""));
                Formats.LoadProject(new[]{manifest});
                voice = Assert.Single(manager.Project.parts.OfType<UVoicePart>());
                Assert.Equal((480,0),(voice.position,voice.trackNo));
                manager.Undo();
                Assert.Empty(voice.notes);
                manager.Undo();
                Assert.Equal(0,voice.position);
                manager.Undo();
                Assert.Empty(manager.Project.parts);
                Assert.False(manager.GetUndoState(out _));
                manager.ExecuteCmd(new SaveProjectNotification(""));
                Formats.LoadProject(new[]{manifest});
                Assert.Empty(manager.Project.parts);
                for (int i=0;i<6;i++) manager.Redo();
                voice = Assert.Single(manager.Project.parts.OfType<UVoicePart>());
                Assert.Equal((960,1),(voice.position,voice.trackNo));
                var restored = Assert.Single(voice.notes);
                Assert.Equal(480,restored.duration);
                Assert.Equal(65,restored.vibrato.length);
                Assert.Equal(-3,manager.Project.tracks[0].Volume);
                Gesture("command.part.delete",new RemovePartCommand(manager.Project,voice));
                UtvProject.SaveExisting(manifest,manager.Project);
                Formats.LoadProject(new[]{manifest});
                Assert.Empty(manager.Project.parts);
                manager.Undo();
                Assert.Equal(1,Assert.Single(manager.Project.parts).trackNo);
                manager.Undo();
                manager.Undo();
                manager.Undo();
                Assert.Equal(0,Assert.Single(manager.Project.parts).trackNo);
            } finally {
                manager.ExecuteCmd(new LoadProjectNotification(previous));
                folder.Delete(true);
            }
        }

        [Fact]
        public void FirstUtvCopyNeverSilentlyDropsUnsupportedHistory() {
            using var dispatcher = OpenUtau.Test.TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true,installScheduler:false);
            var manager = DocManager.Inst;
            var previous = manager.Project;
            var folder = Directory.CreateTempSubdirectory("utv-copy-range-");
            try {
                var p = OpenUtau.Core.Format.Ustx.Create();
                manager.ExecuteCmd(new LoadProjectNotification(p));
                void Edit(UCommand cmd) {
                    manager.StartUndoGroup();
                    manager.ExecuteCmd(cmd);
                    manager.EndUndoGroup();
                }
                var track = p.tracks[0];
                Edit(TrackMixCommands.Volume(track,-1));
                Edit(new UnrecordedTimingEdit(p,135));
                Edit(TrackMixCommands.Volume(track,-2));
                Edit(TrackMixCommands.Volume(track,-3));
                Edit(new UnrecordedTimingEdit(p,145));
                manager.Undo();
                manager.Undo();
                Assert.Equal((1,1,3),manager.GetUtvCopyCounts());
                var destination = Path.Combine(folder.FullName,"first");
                Assert.Throws<NotSupportedException>(() => UtvProject.CreateCopy(destination,p));
                Assert.False(Directory.Exists(destination));
                string path = UtvProject.CreateCopy(destination,p,allowPartialHistory:true);
                Assert.Equal((1,1,3),manager.GetUtvCopyCounts());
                Formats.LoadProject(new[]{path});
                Assert.Equal((1,1,0),manager.GetUtvCopyCounts());
                Assert.Equal(135,manager.Project.tempos[0].bpm);
                manager.Undo();
                Assert.Equal(-1,manager.Project.tracks[0].Volume);
                Assert.False(manager.GetUndoState(out _));
                manager.Redo();
                manager.Redo();
                Assert.Equal(-3,manager.Project.tracks[0].Volume);
                Assert.False(manager.GetRedoState(out _));
            } finally {
                manager.ExecuteCmd(new LoadProjectNotification(previous));
                folder.Delete(true);
            }
        }

        [Fact]
        public void CombinedOpenIsUntitledAndInvalidImportLeavesProjectAlone() {
            using var dispatcher = OpenUtau.Test.TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true,installScheduler:false);
            var manager = DocManager.Inst;
            var previous = manager.Project;
            var folder = Directory.CreateTempSubdirectory("utv-combined-");
            var waves = new System.Collections.Generic.List<UWavePart>();
            try {
                var fixture = Path.Combine(AppContext.BaseDirectory,"Files","Format","upstream-v0.10.ustxp");
                var source = LegacyProjectFixture.Read(fixture);
                var wave = source.parts.OfType<UWavePart>().Single();
                var input = Path.Combine(folder.FullName, "original.wav");
                using (var writer = new NAudio.Wave.WaveFileWriter(input,new NAudio.Wave.WaveFormat(44100,16,1)))
                    writer.Write(new byte[88200],0,88200);
                wave.FilePath = input;
                var file = UtvProject.CreateCopy(Path.Combine(folder.FullName, "song"), source);
                Formats.OpenCombined(new[]{file,file});
                waves.AddRange(manager.Project.parts.OfType<UWavePart>());
                var combined = manager.Project;
                Assert.Equal(2*source.tracks.Count,combined.tracks.Count);
                Assert.Equal(2*source.parts.Count,combined.parts.Count);
                Assert.Empty(combined.FilePath);
                Assert.False(manager.ChangesSaved);
                Assert.Equal(2, waves.Count);
                Assert.All(waves, clip => {
                    Assert.StartsWith(Path.Combine(folder.FullName, "song", "media"), clip.FilePath);
                    Assert.Equal(File.ReadAllBytes(input), File.ReadAllBytes(clip.FilePath));
                });
                source.parts[0].trackNo = -1;
                Assert.Throws<InvalidDataException>(() => Formats.ImportTracks(combined,new[]{source},false));
                Assert.Equal(2*source.tracks.Count,combined.tracks.Count);
                Assert.False(manager.HasOpenUndoGroup);
            } finally {
                manager.ExecuteCmd(new LoadProjectNotification(previous));
                using var stop = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));
                foreach (var wave in waves) wave.WaitForSamples(stop.Token);
                folder.Delete(true);
            }
        }

        [Fact]
        public void MultiProjectImportIsOneReversibleStepAcrossReopen() {
            using var dispatcher = OpenUtau.Test.TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true,installScheduler:false);
            var manager = DocManager.Inst;
            var previous = manager.Project;
            var folder = Directory.CreateTempSubdirectory("utv-import-");
            try {
                var file = Path.Combine(AppContext.BaseDirectory,"Files","Format","upstream-v0.10.ustxp");
                UProject Source() {
                    var source = LegacyProjectFixture.Read(file);
                    source.parts.RemoveAll(p => p is UWavePart);
                    return source;
                }
                var target = Source();
                target.parts.Clear();
                string path = UtvProject.CreateCopy(Path.Combine(folder.FullName,"project"),target);
                Formats.LoadProject(new[]{path});
                var project = manager.Project;
                var first = Source();
                first.tempos[0].bpm = 143;
                first.RegisterExpression(new UExpressionDescriptor("imported", "imp", 0, 10, 1));
                var second = Source();
                var tracks = project.tracks.Count;
                double bpm = project.tempos[0].bpm;
                var count = first.parts.Count + second.parts.Count;
                Assert.True(count > 0);
                manager.StartUndoGroup();
                manager.ExecuteCmd(TrackMixCommands.Volume(project.tracks[0],-9));
                manager.EndUndoGroup();
                Formats.ImportTracks(project,new[]{first,second},true);
                Assert.Equal(tracks+first.tracks.Count+second.tracks.Count,project.tracks.Count);
                Assert.Equal(count,project.parts.Count);
                Assert.Equal(143,project.tempos[0].bpm);
                Assert.True(project.expressions.ContainsKey("imp"));
                UtvProject.SaveExisting(path,project);
                Formats.LoadProject(new[]{path});
                manager.Undo();
                Assert.Equal(tracks,manager.Project.tracks.Count);
                Assert.Empty(manager.Project.parts);
                Assert.False(manager.Project.expressions.ContainsKey("imp"));
                Assert.Equal(bpm,manager.Project.tempos[0].bpm);
                Assert.Equal(-9,manager.Project.tracks[0].Volume);
                UtvProject.SaveExisting(path,manager.Project);
                Formats.LoadProject(new[]{path});
                manager.Redo();
                Assert.Equal(count,manager.Project.parts.Count);
                Assert.Equal(143,manager.Project.tempos[0].bpm);
                Assert.True(manager.Project.expressions.ContainsKey("imp"));
                manager.Undo();
                manager.Undo();
                Assert.NotEqual(-9,manager.Project.tracks[0].Volume);
            } finally {
                manager.ExecuteCmd(new LoadProjectNotification(previous));
                folder.Delete(true);
            }
        }

        [Fact]
        public void NativeVstEditWaitsForOpenGestureAndReplaysOnlyOnItsOwnInstance() {
            using var dispatcher = OpenUtau.Test.TestSupport.DocManagerTestSetup.EnterScopedDispatcher(installScheduler:false);
            var manager = DocManager.Inst;
            var previous = manager.Project;
            var host = VstPluginManager.Inst;
            var originalBridge = host.Bridge;
            const string uid = "test:editor-undo";
            VstTestSetup.Register(VstTestSetup.MakeEntry(uid));
            var values = new System.Collections.Generic.List<float>();
            try {
                manager.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Format.Ustx.Create()));
                var track = manager.Project.tracks[0];
                host.Bridge = new FakeVstBridge { ParameterCallback = (id,value) => values.Add(value) };
                var slot = VstTestSetup.CreateSlot(uid);
                track.VstSlots.Add(slot);
                var effect = host.LoadEffect(track,slot)!;
                var controller = new[] { new VstExportParameter(51,0.1f), new VstExportParameter(52,0.2f) };
                using var history = new VstEditorHistory(effect,() => controller);
                manager.StartUndoGroup();
                history.Callback(0,0,0);
                history.Callback(1,51,0.4f);
                history.Callback(1,51,0.9f);
                history.Callback(2,0,0);
                dispatcher.PumpAll();
                Assert.Null(slot.ParameterValues);
                manager.EndUndoGroup();
                Assert.Empty(values);
                Assert.Equal(0.9f,slot.ParameterValues![51]);
                manager.Undo();
                manager.Redo();
                Assert.Equal(new[] { 0.1f,0.9f },values);

                void WaitForIdleEdit() {
                    Assert.True(System.Threading.SpinWait.SpinUntil(() => dispatcher.PendingCount > 0,5000));
                    dispatcher.PumpAll();
                }
                // No edit boundaries. Only the final value is published.
                history.Callback(1,51,0.5f);
                history.Callback(1,51,0.6f);
                WaitForIdleEdit();
                Assert.Equal(0.6f,slot.ParameterValues[51]);
                // A preset that reports only setDirty updates both controls in one step.
                controller = new[] { new VstExportParameter(51,0.7f), new VstExportParameter(52,0.8f) };
                history.Callback(3,0,0);
                WaitForIdleEdit();
                Assert.Equal(0.7f,slot.ParameterValues[51]);
                Assert.Equal(0.8f,slot.ParameterValues[52]);
                manager.Undo();
                Assert.Equal(0.6f,slot.ParameterValues[51]);
                Assert.Equal(0.2f,slot.ParameterValues[52]);
                manager.Undo();
                Assert.Equal(0.9f,slot.ParameterValues[51]);
                history.Callback(0,0,0);
                history.Callback(1,51,0.3f);
                history.Callback(2,0,0);
                host.UnloadEffect(track,0);
                dispatcher.PumpAll();
                Assert.Equal(0.9f,slot.ParameterValues[51]);
            } finally {
                host.Bridge = originalBridge;
                manager.ExecuteCmd(new LoadProjectNotification(previous));
            }
        }

        [Fact]
        public void VstGestureSurvivesReplacementAndReopenOnBothSidesOfCursor() {
            using var dispatcher = OpenUtau.Test.TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true,installScheduler:false);
            var manager = DocManager.Inst;
            var previous = manager.Project;
            var folder = Directory.CreateTempSubdirectory("utv-parameter-");
            try {
                string path = UtvProject.CreateCopy(Path.Combine(folder.FullName,"project"),OpenUtau.Core.Format.Ustx.Create());
                Formats.LoadProject(new[]{path});
                var track = manager.Project.tracks[0];
                void Edit(UCommand command) { manager.StartUndoGroup(); manager.ExecuteCmd(command); manager.EndUndoGroup(); }
                Edit(TrackRackCommands.AssignVst(track,0,"missing:first"));
                var gesture = new VstGesture();
                gesture.SetBaseline(new(-100,0.25f));
                gesture.SetBaseline(new(20480,0.5f));
                gesture.Begin();
                gesture.Begin();
                for (int i = 0; i < 1000; i++) gesture.Change(-100,i / 1000f);
                Assert.Empty(gesture.End());
                gesture.Change(20480,0.8f);
                var changes = gesture.End();
                Assert.Equal(2,changes.Length);
                gesture.Begin();
                gesture.Change(20480,0.4f);
                gesture.Change(20480,0.8f);
                Assert.Empty(gesture.End());
                Edit(TrackRackCommands.EditParameters(track,0,changes));
                Edit(TrackRackCommands.AssignVst(track,0,"missing:second"));
                Assert.Null(track.VstSlots[0].ParameterValues);
                VstPluginSlot Reopen() {
                    UtvProject.SaveExisting(path,manager.Project);
                    Formats.LoadProject(new[]{path});
                    return manager.Project.tracks[0].VstSlots[0];
                }
                var slot = Reopen();
                manager.Undo();
                Assert.Equal(0.999f,slot.ParameterValues![-100]);
                Assert.Equal(0.8f,slot.ParameterValues[20480]);
                manager.Undo();
                Assert.Equal(0.25f,slot.ParameterValues[-100]);
                Assert.Equal(0.5f,slot.ParameterValues[20480]);
                slot = Reopen();
                Assert.Equal(0.25f,slot.ParameterValues![-100]);
                manager.Redo();
                Assert.Equal(0.999f,slot.ParameterValues[-100]);
                manager.Redo();
                Assert.Null(slot.ParameterValues);
            } finally {
                manager.ExecuteCmd(new LoadProjectNotification(previous));
                folder.Delete(true);
            }
        }

        [Fact]
        public void MissingRackPluginSurvivesReplacementBypassRemovalAndReopen() {
            using var dispatcher = OpenUtau.Test.TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true,installScheduler:false);
            var manager = DocManager.Inst;
            var previous = manager.Project;
            var folder = Directory.CreateTempSubdirectory("utv-rack-");
            try {
                var source = LegacyProjectFixture.Read(Path.Combine(AppContext.BaseDirectory,"Files","Format","upstream-v0.10.ustxp"));
                source.parts.Clear();
                source.tracks[0].VstSlots.Clear();
                string path = UtvProject.CreateCopy(Path.Combine(folder.FullName,"project"),source);
                Formats.LoadProject(new[]{path});
                var track = manager.Project.tracks[0];
                void Edit(UCommand command) { manager.StartUndoGroup(); manager.ExecuteCmd(command); manager.EndUndoGroup(); }
                Edit(TrackRackCommands.AssignVst(track,0,"missing:first"));
                var original = track.VstSlots[0].InstanceId;
                track.VstSlots[0].StateData = new byte[] { 1,2,3 };
                Edit(TrackRackCommands.AssignVst(track,0,"missing:second"));
                var id = TrackEffectRack.Read(track).Single(e => e.Kind == TrackEffectKind.Vst).Id;
                Edit(TrackRackCommands.Power(track,id,false));
                Edit(TrackRackCommands.Remove(track,id));
                UtvProject.SaveExisting(path,manager.Project);
                Formats.LoadProject(new[]{path});
                var slot = manager.Project.tracks[0].VstSlots[0];
                Assert.False(slot.IsLoaded);
                manager.Undo();
                Assert.True(slot.Bypassed);
                Assert.Equal("missing:second",slot.PluginUid);
                manager.Undo();
                Assert.False(slot.Bypassed);
                manager.Undo();
                Assert.Equal(original,slot.InstanceId);
                Assert.Equal("AQID",slot.StateDataBase64);
                manager.Undo();
                Assert.False(slot.IsLoaded);
                UtvProject.SaveExisting(path,manager.Project);
                Formats.LoadProject(new[]{path});
                slot = manager.Project.tracks[0].VstSlots[0];
                manager.Redo();
                Assert.Equal("AQID",slot.StateDataBase64);
            } finally {
                manager.ExecuteCmd(new LoadProjectNotification(previous));
                folder.Delete(true);
            }
        }

        [Fact]
        public void InstrumentFreezeKeepsStateAndPolyphonyAfterReplacementAndUndo() {
            using var dispatcher = OpenUtau.Test.TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true,installScheduler:false);
            var manager = DocManager.Inst;
            var previous = manager.Project;
            var folder = Directory.CreateTempSubdirectory("utv-instrument-");
            try {
                var source = LegacyProjectFixture.Read(Path.Combine(AppContext.BaseDirectory,"Files","Format","upstream-v0.10.ustxp"));
                source.parts.Clear();
                string path = UtvProject.CreateCopy(Path.Combine(folder.FullName,"project"),source);
                Formats.LoadProject(new[]{path});
                string Wave(string name,byte value) {
                    var file = Path.Combine(folder.FullName,name+".wav");
                    using var writer = new NAudio.Wave.WaveFileWriter(file,new NAudio.Wave.WaveFormat(44100,16,1));
                    writer.Write(Enumerable.Repeat(value,88200).ToArray(),0,88200);
                    return file;
                }
                UWavePart Current() {
                    var wave = manager.Project.parts.OfType<UWavePart>().Single();
                    wave.Peaks?.GetAwaiter().GetResult();
                    return wave;
                }
                var clip = new UInstrumentClip {
                    PluginUid="missing",PluginName="Lead",StateBase64="AQID",
                    Notes={ new UInstrumentNote(),new UInstrumentNote { Key=67,Channel=2 } }
                };
                OpenUtau.App.Views.InstrumentDialog.Publish(manager.Project,null,clip,Wave("one",1));
                var original = Current();
                var changed = clip.Copy(false);
                changed.Notes[1].Key=72;
                changed.StateBase64="BAUG";
                OpenUtau.App.Views.InstrumentDialog.Publish(manager.Project,original,changed,Wave("two",2));
                Current();
                UtvProject.SaveExisting(path,manager.Project);
                Formats.LoadProject(new[]{path});
                Assert.Equal(72,Current().instrument.Notes[1].Key);
                Assert.Equal("BAUG",Current().instrument.StateBase64);
                manager.Undo();
                Assert.Equal("AQID",Current().instrument.StateBase64);
                Assert.Equal(clip.InstanceId,Current().instrument.InstanceId);
                Assert.Equal(67,Current().instrument.Notes[1].Key);
                Assert.Equal(2,Current().instrument.Notes[1].Channel);
                Assert.True(File.Exists(Current().FilePath));
                manager.Redo();
                Assert.Equal(72,Current().instrument.Notes[1].Key);
            } finally {
                manager.ExecuteCmd(new LoadProjectNotification(previous));
                folder.Delete(true);
            }
        }

        [Fact]
        public void VoiceClipMembershipAndUnsupportedBranchArePersistent() {
            if (!OperatingSystem.IsWindows()) return;
            using var dispatcher = OpenUtau.Test.TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true,installScheduler:false);
            var folder = Directory.CreateTempSubdirectory("utv-voice-membership-");
            var manager = DocManager.Inst;
            var previous = manager.Project;
            try {
                var source = LegacyProjectFixture.Read(Path.Combine(AppContext.BaseDirectory,"Files","Format","upstream-v0.10.ustxp"));
                source.parts.Clear();
                var path = UtvProject.CreateCopy(Path.Combine(folder.FullName,"song"),source);
                Formats.LoadProject(new[]{path});
                void Edit(UCommand command) { manager.StartUndoGroup(); manager.ExecuteCmd(command); manager.EndUndoGroup(); }
                void Reload() { UtvProject.SaveExisting(path,manager.Project); Formats.LoadProject(new[]{path}); }
                UVoicePart Part() => manager.Project.parts.OfType<UVoicePart>().Single();
                var part = new UVoicePart {trackNo=0,position=480,name="created",Duration=1920};
                Edit(new AddPartCommand(manager.Project,part));
                var note = manager.Project.CreateNote(62,0,240);
                note.lyric="entered";
                note.pitch.data.Last().Y=23;
                Edit(new AddNoteCommand(part,note));
                Reload();
                manager.Undo(); Assert.Empty(Part().notes);
                manager.Undo(); Assert.Empty(manager.Project.parts);
                Reload(); manager.Redo(); manager.Redo();
                Assert.Equal(23,Part().notes.Single().pitch.data.Last().Y);
                Edit(new ChangeNoteLyricCommand(Part(),Part().notes.Single(),"tuned"));
                Edit(new RemovePartCommand(manager.Project,Part()));
                Reload(); manager.Undo();
                Assert.Equal("tuned",Part().notes.Single().lyric);
                Assert.Equal(23,Part().notes.Single().pitch.data.Last().Y);
                manager.Undo(); Assert.Equal("entered",Part().notes.Single().lyric);
                manager.Redo(); manager.Redo(); Reload(); manager.Undo();
                var bytes=File.ReadAllBytes(path);
                Edit(new UnrecordedTimingEdit(manager.Project,133));
                Assert.Throws<NotSupportedException>(()=>UtvProject.SaveExisting(path,manager.Project));
                Assert.Equal(bytes,File.ReadAllBytes(path));
                manager.Undo();
                Assert.Throws<NotSupportedException>(()=>UtvProject.SaveExisting(path,manager.Project));
                Assert.Equal(bytes,File.ReadAllBytes(path));
                Edit(new ChangeNoteLyricCommand(Part(),Part().notes.Single(),"branch"));
                Assert.False(manager.GetRedoState(out _));
                Reload(); Assert.Equal("branch",Part().notes.Single().lyric);
                Edit(new AddPartCommand(manager.Project,new UVoicePart { trackNo=0,position=3840,Duration=960 }));
                Reload();
                manager.Undo();
                Edit(new ChangeNoteLyricCommand(Part(),Part().notes.Single(),"replacement"));
                Reload();
                Assert.Equal("replacement",Part().notes.Single().lyric);
                Assert.False(manager.GetRedoState(out _));
            } finally {
                manager.ExecuteCmd(new LoadProjectNotification(previous));
                folder.Delete(true);
            }
        }

        [Fact]
        public void NoteEntryResizeAndRemovalSurviveDifferentSaveCursors() {
            if (!OperatingSystem.IsWindows()) return;
            using var dispatcher = OpenUtau.Test.TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true,installScheduler:false);
            var folder = Directory.CreateTempSubdirectory("utv-note-entry-");
            var manager = DocManager.Inst;
            var previous = manager.Project;
            try {
                var fixture = Path.Combine(AppContext.BaseDirectory,"Files","Format","upstream-v0.10.ustxp");
                var originalBytes = File.ReadAllBytes(fixture);
                var source = LegacyProjectFixture.Read(fixture);
                source.parts.RemoveAll(part => part is UWavePart);
                var path = UtvProject.CreateCopy(Path.Combine(folder.FullName,"project"),source);
                Formats.LoadProject(new[]{path});
                UVoicePart Part() => manager.Project.parts.OfType<UVoicePart>().Single();
                void Reload() {
                    manager.ExecuteCmd(new SaveProjectNotification(""));
                    Assert.True(manager.ChangesSaved);
                    Formats.LoadProject(new[]{path});
                }
                var part = Part();
                var first = part.notes.First();
                var added = first.Clone();
                added.lyric = "entered";
                added.pitch.data.Last().Y = 19;
                added.phonemeOverrides.Add(new UPhonemeOverride {index=0,phoneme="kept"});
                added.phonemeExpressions.Add(new UExpression(manager.Project.expressions["vel"]){index=0,value=72});
                added.Unknown = new UnknownYaml();
                added.Unknown.Add("future_edit",new YamlDotNet.RepresentationModel.YamlScalarNode("kept"));
                var late = first.Clone();
                int initialLength = part.Duration, initialDuration = added.duration;
                late.position = initialLength + 480;
                late.lyric = "late";
                manager.StartUndoGroup();
                manager.ExecuteCmd(new AddNoteCommand(part,new System.Collections.Generic.List<UNote>{added,late}));
                manager.ExecuteCmd(new ResizeNoteCommand(part,added,60));
                manager.EndUndoGroup();
                int extended = part.Duration;
                Assert.True(extended > initialLength);
                manager.StartUndoGroup();
                manager.ExecuteCmd(new RemoveNoteCommand(part,new System.Collections.Generic.List<UNote>{added,late}));
                manager.EndUndoGroup();
                Reload();
                Assert.DoesNotContain(Part().notes,n => n.lyric=="entered");
                manager.Undo();
                part = Part();
                var restored = part.notes.Single(n => n.lyric=="entered");
                Assert.Equal(initialDuration+60,restored.duration);
                Assert.Equal(19,restored.pitch.data.Last().Y);
                Assert.Equal("kept",restored.Unknown!.Entries["future_edit"].ToString());
                Assert.Contains(restored.phonemeOverrides,o => o.phoneme=="kept");
                Assert.Contains(restored.phonemeExpressions,e => e.abbr=="vel" && e.value==72);
                Assert.Contains(part.notes,n => n.position==restored.position && n.tone==restored.tone && n.lyric==first.lyric && n.duration==initialDuration);
                Reload();
                manager.Redo();
                Assert.DoesNotContain(Part().notes,n => n.lyric=="late" || n.lyric=="entered");
                manager.Undo();
                manager.Undo();
                Assert.Equal(initialLength,Part().Duration);
                Reload();
                manager.Redo();
                Assert.Equal(extended,Part().Duration);
                restored = Part().notes.Single(n => n.lyric=="entered");
                manager.StartUndoGroup();
                manager.ExecuteCmd(new ResizeNoteCommand(Part(),restored,20));
                manager.EndUndoGroup();
                Assert.False(manager.GetRedoState(out _));
                Reload();
                Assert.False(manager.GetRedoState(out _));
                Assert.Equal(initialDuration+80,Part().notes.Single(n => n.lyric=="entered").duration);
                manager.Undo();
                Assert.Equal(initialDuration+60,Part().notes.Single(n => n.lyric=="entered").duration);
                // Same musical values, different identities and archived tuning.
                part = Part();
                var twin = part.notes.Single(n => n.lyric=="entered").Clone();
                twin.pitch.data.Last().Y = 31;
                manager.StartUndoGroup();
                manager.ExecuteCmd(new AddNoteCommand(part,twin));
                manager.EndUndoGroup();
                Reload();
                part = Part();
                var twins = part.notes.Where(n => n.lyric=="entered").ToArray();
                Assert.Equal(2,twins.Length);
                manager.Undo();
                Assert.Equal(19,part.notes.Single(n => n.lyric=="entered").pitch.data.Last().Y);
                manager.Redo();
                Assert.Contains(part.notes,n => n.lyric=="entered" && n.pitch.data.Last().Y==31);
                Assert.Equal(originalBytes,File.ReadAllBytes(fixture));
            } finally {
                if (previous != null) manager.ExecuteCmd(new LoadProjectNotification(previous));
                folder.Delete(true);
            }
        }

        [Fact]
        public void MiddleTracksRestoreTheirNeighborsAndMedia() {
            if (!OperatingSystem.IsWindows()) return;
            using var dispatcher = OpenUtau.Test.TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true,installScheduler:false);
            var folder = Directory.CreateTempSubdirectory("utv-middle-tracks-");
            var manager = DocManager.Inst;
            var previous = manager.Project;
            try {
                var fixture = Path.Combine(AppContext.BaseDirectory,"Files","Format","upstream-v0.10.ustxp");
                var source = LegacyProjectFixture.Read(fixture);
                source.parts.RemoveAll(part => part is UWavePart);
                var manifest = UtvProject.CreateCopy(Path.Combine(folder.FullName,"project"),source);
                Formats.LoadProject(new[]{manifest});
                var project = manager.Project;
                var path = Path.Combine(folder.FullName,"middle.wav");
                using (var writer = new NAudio.Wave.WaveFileWriter(path,new NAudio.Wave.WaveFormat(44100,16,1)))
                    writer.Write(new byte[88200],0,88200);
                var bytes = File.ReadAllBytes(path);
                OpenUtau.App.ViewModels.MainWindowViewModel.ImportAudioOnNewTrack(project,path);
                var audio = project.tracks.Last();
                project.parts.OfType<UWavePart>().Single().Peaks?.GetAwaiter().GetResult();
                void Edit(UCommand cmd) {
                    manager.StartUndoGroup();
                    manager.ExecuteCmd(cmd);
                    manager.EndUndoGroup();
                }
                var singing = project.parts.OfType<UVoicePart>().First();
                var initial = singing.trackNo;
                var first = project.tracks[0];
                var plugin = new OpenUtau.Core.Vst.VstPluginSlot(0) { PluginUid="missing-vst", StateData=new byte[] { 19 } };
                first.VstSlots.Add(plugin);
                Edit(new AddTrackCommand(project,new UTrack(project){TrackNo=0}));
                Assert.Equal(initial+1,singing.trackNo);
                Edit(new MoveTrackCommand(project,first,true));
                Assert.Equal(0,first.TrackNo);
                Edit(new MoveTrackCommand(project,audio,true));
                int middle = audio.TrackNo;
                Assert.InRange(middle,1,project.tracks.Count-2);
                Edit(TrackMixCommands.Volume(audio,-11));
                Edit(new RemoveTrackCommand(project,audio));
                manager.ExecuteCmd(new SaveProjectNotification(""));
                Assert.True(manager.ChangesSaved);
                File.Delete(path);
                Formats.LoadProject(new[]{manifest});
                project = manager.Project;
                Assert.Empty(project.parts.OfType<UWavePart>());
                var reopenedPlugin = project.tracks[0].VstSlots.Single(s => s.PluginUid=="missing-vst");
                Assert.Equal(plugin.InstanceId,reopenedPlugin.InstanceId);
                Assert.Equal(plugin.StateData,reopenedPlugin.StateData);
                manager.Undo();
                var restored = project.parts.OfType<UWavePart>().Single();
                restored.Peaks?.GetAwaiter().GetResult();
                Assert.Equal(middle,restored.trackNo);
                Assert.Equal(-11,project.tracks[middle].Volume);
                Assert.Equal(bytes,File.ReadAllBytes(restored.FilePath));
                manager.Redo();
                Assert.Empty(project.parts.OfType<UWavePart>());
                manager.Undo();
                manager.Undo();
                manager.Undo();
                Assert.Equal(project.tracks.Count-1,restored.trackNo);
                manager.Undo();
                manager.Undo();
                Assert.Equal(initial,project.parts.OfType<UVoicePart>().First().trackNo);
                var voice = project.parts.OfType<UVoicePart>().First();
                Edit(new RemoveTrackCommand(project,project.tracks[voice.trackNo]));
                UtvProject.SaveExisting(manifest,project);
                Formats.LoadProject(new[]{manifest});
                Assert.Empty(manager.Project.parts.OfType<UVoicePart>());
                manager.Undo();
                Assert.NotEmpty(manager.Project.parts.OfType<UVoicePart>());
                manager.Project.parts.OfType<UWavePart>().Single().Peaks?.GetAwaiter().GetResult();
            } finally {
                if (previous != null) manager.ExecuteCmd(new LoadProjectNotification(previous));
                folder.Delete(true);
            }
        }

        [Fact]
        public void ImportedTrackAndWaveShareOnePersistentGesture() {
            if (!OperatingSystem.IsWindows()) return;
            using var dispatcher = OpenUtau.Test.TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true,installScheduler:false);
            var folder = Directory.CreateTempSubdirectory("utv-import-track-");
            var manager = DocManager.Inst;
            var previous = manager.Project;
            try {
                var fixture = Path.Combine(AppContext.BaseDirectory,"Files","Format","upstream-v0.10.ustxp");
                var legacy = File.ReadAllBytes(fixture);
                var source = LegacyProjectFixture.Read(fixture);
                source.parts.RemoveAll(part => part is UWavePart);
                var manifest = UtvProject.CreateCopy(Path.Combine(folder.FullName,"project"),source);
                Formats.LoadProject(new[]{manifest});
                var path = Path.Combine(folder.FullName,"sample.wav");
                using (var writer = new NAudio.Wave.WaveFileWriter(path,new NAudio.Wave.WaveFormat(44100,16,1)))
                    writer.Write(new byte[88200],0,88200);
                var bytes = File.ReadAllBytes(path);
                var project = manager.Project;
                var count = project.tracks.Count;
                var name = project.tracks[0].TrackName;
                manager.StartUndoGroup();
                manager.ExecuteCmd(TrackMixCommands.Volume(project.tracks[0],-5));
                manager.EndUndoGroup();
                OpenUtau.App.ViewModels.MainWindowViewModel.ImportAudioOnNewTrack(project,path);
                var tail = project.tracks.Last();
                var wave = project.parts.OfType<UWavePart>().Single();
                Assert.Equal(count,tail.TrackNo);
                Assert.Equal(count,wave.trackNo);
                wave.Peaks?.GetAwaiter().GetResult();
                manager.Undo();
                Assert.Equal(count,project.tracks.Count);
                Assert.Empty(project.parts.OfType<UWavePart>());
                manager.ExecuteCmd(new SaveProjectNotification(""));
                Assert.True(manager.ChangesSaved);
                File.Delete(path);
                Formats.LoadProject(new[]{manifest});
                manager.Redo();
                project = manager.Project;
                tail = project.tracks.Last();
                wave = project.parts.OfType<UWavePart>().Single();
                Assert.Null(wave.WaitForSamples(System.Threading.CancellationToken.None));
                Assert.Equal(count,wave.trackNo);
                Assert.Equal(bytes,File.ReadAllBytes(wave.FilePath));
                Assert.Equal(-5,project.tracks[0].Volume);
                Assert.Equal(name,project.tracks[0].TrackName);
                tail.VstSlots.Add(new OpenUtau.Core.Vst.VstPluginSlot {
                    PluginUid="utv-test-unavailable", Bypassed=true, StateData=new byte[]{5,7,18}
                });
                manager.StartUndoGroup();
                manager.ExecuteCmd(TrackMixCommands.Volume(tail,-9));
                manager.EndUndoGroup();
                manager.ExecuteCmd(new SaveProjectNotification(""));
                Assert.True(manager.ChangesSaved);
                manager.StartUndoGroup();
                manager.ExecuteCmd(new RemoveTrackCommand(project,tail));
                manager.EndUndoGroup();
                Assert.Empty(project.parts.OfType<UWavePart>());
                manager.ExecuteCmd(new SaveProjectNotification(""));
                Assert.True(manager.ChangesSaved);
                Formats.LoadProject(new[]{manifest});
                project = manager.Project;
                Assert.Equal(count,project.tracks.Count);
                manager.Undo();
                tail = project.tracks.Last();
                Assert.Equal((count,-9d),(tail.TrackNo,tail.Volume));
                var slot = tail.VstSlots.Single(s => s.PluginUid == "utv-test-unavailable");
                Assert.True(slot.Bypassed);
                Assert.Equal(new byte[]{5,7,18},slot.StateData);
                wave = project.parts.OfType<UWavePart>().Single();
                Assert.Null(wave.WaitForSamples(System.Threading.CancellationToken.None));
                Assert.Equal(count,wave.trackNo);
                Assert.Equal(bytes,File.ReadAllBytes(wave.FilePath));
                manager.Undo();
                Assert.Equal(-5,project.tracks[0].Volume);
                Assert.NotEqual(-9,tail.Volume);
                manager.Undo();
                Assert.Empty(project.parts.OfType<UWavePart>());
                Assert.Equal(count,project.tracks.Count);
                Assert.Equal(Enumerable.Range(0,count),project.tracks.Select(t => t.TrackNo));
                Assert.Equal(legacy,File.ReadAllBytes(fixture));
            } finally {
                if (previous != null) manager.ExecuteCmd(new LoadProjectNotification(previous));
                folder.Delete(true);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void PriorHistoryShapeCanReopenEditAndSave(bool mixerGesture) {
            if (!OperatingSystem.IsWindows()) return;
            using var dispatcher = OpenUtau.Test.TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true,installScheduler:false);
            var folder = Directory.CreateTempSubdirectory("utv-prior-");
            var manager = DocManager.Inst;
            var previous = manager.Project;
            try {
                var fixture = Path.Combine(AppContext.BaseDirectory,"Files","Format","upstream-v0.10.ustxp");
                var source = LegacyProjectFixture.Read(fixture);
                source.parts.RemoveAll(p => p is UWavePart);
                var manifest = UtvProject.CreateCopy(Path.Combine(folder.FullName,"project"),source);
                Formats.LoadProject(new[]{manifest});
                if (mixerGesture) {
                    manager.StartUndoGroup();
                    manager.ExecuteCmd(TrackMixCommands.Volume(manager.Project.tracks[0],-11));
                    manager.EndUndoGroup();
                    manager.ExecuteCmd(new SaveProjectNotification(""));
                }
                using (var db = new UtvProject.Database(manifest,2)) {
                    var body = System.Text.Json.Nodes.JsonNode.Parse(db.Read("SELECT body FROM revision"))!;
                    var desktop = body["utvtu_desktop_v2"]!.AsObject();
                    desktop.Remove("retained_waves");
                    var history = desktop["history"]!;
                    Assert.Equal(mixerGesture ? 2 : 1,(int)history["Version"]!);
                    foreach (var group in history["Groups"]!.AsArray())
                        foreach (var step in group!["Steps"]!.AsArray()) step!.AsObject().Remove("Membership");
                    db.Run("UPDATE revision SET body=?1",body.ToJsonString());
                }
                Formats.LoadProject(new[]{manifest});
                if (mixerGesture) {
                    manager.Undo();
                    Assert.Equal(source.tracks[0].Volume,manager.Project.tracks[0].Volume);
                }
                manager.StartUndoGroup();
                manager.ExecuteCmd(TrackMixCommands.Volume(manager.Project.tracks[0],-9));
                manager.EndUndoGroup();
                manager.ExecuteCmd(new SaveProjectNotification(""));
                Assert.True(manager.ChangesSaved);
                Formats.LoadProject(new[]{manifest});
                Assert.Equal(-9,manager.Project.tracks[0].Volume);
            } finally {
                if (previous != null) manager.ExecuteCmd(new LoadProjectNotification(previous));
                folder.Delete(true);
            }
        }

        [Fact]
        public void RetainsSharedWaveMediaAcrossRemovalReplacementAndPortableCopy() {
            if (!OperatingSystem.IsWindows()) return;
            using var dispatcher = OpenUtau.Test.TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true,installScheduler:false);
            var folder = Directory.CreateTempSubdirectory("utv-membership-");
            var manager = DocManager.Inst;
            var previous = manager.Project;
            try {
                string MakeAudio(string name,byte sample) {
                    var path = Path.Combine(folder.FullName,name);
                    using var writer = new NAudio.Wave.WaveFileWriter(path,new NAudio.Wave.WaveFormat(44100,16,1));
                    writer.Write(Enumerable.Repeat(sample,88200).ToArray(),0,88200);
                    return path;
                }
                var audioA = MakeAudio("A.wav",1);
                var audioB = MakeAudio("B.wav",2);
                var bytesA = File.ReadAllBytes(audioA);
                var bytesB = File.ReadAllBytes(audioB);
                var fixture = Path.Combine(AppContext.BaseDirectory,"Files","Format","upstream-v0.10.ustxp");
                var original = LegacyProjectFixture.Read(fixture);
                original.parts.RemoveAll(p => p is UWavePart);
                var manifest = UtvProject.CreateCopy(Path.Combine(folder.FullName,"edited"),original);
                Formats.LoadProject(new[]{manifest});
                var project = manager.Project;
                UWavePart Clip(string path,int tick) {
                    var wave = new UWavePart {FilePath=path,position=tick,trackNo=1};
                    wave.Load(project);
                    return wave;
                }
                var first = Clip(audioA,0);
                var duplicate = Clip(audioA,0);
                var replacement = Clip(audioB,240);
                replacement.comment = "alternate take";
                replacement.Unknown = new UnknownYaml();
                replacement.Unknown.Add("future_audio_key",new YamlDotNet.RepresentationModel.YamlScalarNode("preserve me"));
                manager.StartUndoGroup();
                manager.ExecuteCmd(new AddPartCommand(project,first));
                manager.ExecuteCmd(new AddPartCommand(project,duplicate));
                manager.EndUndoGroup();
                manager.StartUndoGroup();
                manager.ExecuteCmd(new MovePartCommand(project,duplicate,240,1));
                manager.ExecuteCmd(new ReplacePartCommand(project,duplicate,replacement));
                manager.ExecuteCmd(new RemovePartCommand(project,first));
                manager.ExecuteCmd(TrackMixCommands.Volume(project.tracks[1],-8));
                manager.EndUndoGroup();
                manager.Undo();
                Assert.Contains(first,project.parts);
                Assert.Contains(duplicate,project.parts);
                Assert.DoesNotContain(replacement,project.parts);
                manager.ExecuteCmd(new SaveProjectNotification(""));
                Assert.True(manager.ChangesSaved);
                var copy = UtvProject.CreateCopy(Path.Combine(folder.FullName,"copy"),project);
                foreach (var wave in new[]{first,duplicate,replacement}) wave.Peaks?.GetAwaiter().GetResult();
                File.Delete(audioA);
                File.Delete(audioB);
                foreach (var file in new[]{manifest,copy}) {
                    Formats.LoadProject(new[]{file});
                    project = manager.Project;
                    Assert.Equal(2,project.parts.OfType<UWavePart>().Count());
                    var shared = project.parts.OfType<UWavePart>().Select(w => w.FilePath).Distinct().Single();
                    Assert.Equal(bytesA,File.ReadAllBytes(shared));
                    manager.Redo();
                    var b = project.parts.OfType<UWavePart>().Single();
                    Assert.Equal(bytesB,File.ReadAllBytes(b.FilePath));
                    Assert.Equal("alternate take",b.comment);
                    Assert.Equal("preserve me",b.Unknown!.Entries["future_audio_key"].ToString());
                    Assert.Equal((240,-8d),(b.position,project.tracks[1].Volume));
                    manager.ExecuteCmd(new SaveProjectNotification(""));
                    Assert.True(manager.ChangesSaved);
                    Formats.LoadProject(new[]{file});
                    manager.Undo();
                    Assert.Equal(2,manager.Project.parts.OfType<UWavePart>().Count(w => w.position == 0 && w.FilePath == shared));
                    manager.Undo();
                    Assert.Empty(manager.Project.parts.OfType<UWavePart>());
                    manager.ExecuteCmd(new SaveProjectNotification(""));
                    Assert.True(manager.ChangesSaved);
                    Assert.Equal(bytesA,File.ReadAllBytes(shared));
                    Assert.Equal(bytesB,File.ReadAllBytes(b.FilePath));
                    Formats.LoadProject(new[]{file});
                    manager.Redo();
                    Assert.Equal(2,manager.Project.parts.OfType<UWavePart>().Count());
                }
                manager.ExecuteCmd(new SaveProjectNotification(""));
                Assert.True(manager.ChangesSaved);
                var missingDir = Directory.CreateDirectory(Path.Combine(folder.FullName,"missing"));
                missingDir.CreateSubdirectory("media");
                var offline = Path.Combine(missingDir.FullName,"project.utv");
                File.Copy(copy,offline);
                Formats.LoadProject(new[]{offline});
                Assert.All(manager.Project.parts.OfType<UWavePart>(),w => Assert.StartsWith("[Missing]",w.DisplayName));
                manager.Redo();
                var missing = manager.Project.parts.OfType<UWavePart>().Single();
                Assert.StartsWith("[Missing]",missing.DisplayName);
                manager.ExecuteCmd(new SaveProjectNotification(""));
                Assert.True(manager.ChangesSaved);
                Formats.LoadProject(new[]{offline});
                Assert.Equal(missing.FilePath,manager.Project.parts.OfType<UWavePart>().Single().FilePath);
                Assert.False(File.Exists(missing.FilePath));
            } finally {
                if (previous != null) manager.ExecuteCmd(new LoadProjectNotification(previous));
                folder.Delete(true);
            }
        }

        [Fact]
        public void ReadOnlyMigrationEmbedsWaveAndSurvivesRelocation() {
            if (!OperatingSystem.IsWindows()) return;
            using var dispatcher = OpenUtau.Test.TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
            var folder = Directory.CreateTempSubdirectory("utv-audio-");
            // Each read starts its own decoder. The final rename must not race an
            // abandoned snapshot which still holds the same embedded file open.
            static UProject WithAudio(UProject project) {
                using var stop = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));
                var audio = Assert.Single(project.parts.OfType<UWavePart>());
                Assert.Null(audio.WaitForSamples(stop.Token));
                Assert.NotNull(audio.Samples);
                return project;
            }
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
                var reopened = WithAudio(Formats.ReadProject(new[]{manifest})!);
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
                    WithAudio(manager.Project);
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
                    WithAudio(manager.Project);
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
                    WithAudio(manager.Project);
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
                    var saved = WithAudio(Formats.ReadProject(new[]{manifest})!);
                    Assert.Contains(saved.parts.OfType<UVoicePart>().First().notes,n => n.lyric == "converted");
                    Assert.Contains("future_field",ProjectYaml.Encode(saved));
                    var stale = WithAudio(Formats.ReadProject(new[]{manifest})!);
                    manager.StartUndoGroup();
                    manager.ExecuteCmd(new ChangeNoteLyricCommand(singing,singing.notes.First(),"newer"));
                    manager.EndUndoGroup();
                    manager.ExecuteCmd(new SaveProjectNotification(""));
                    manager.ExecuteCmd(new LoadProjectNotification(stale));
                    Assert.Throws<IOException>(() => UtvProject.SaveExisting(manifest,stale));
                    Assert.Contains(WithAudio(Formats.ReadProject(new[]{manifest})!).parts.OfType<UVoicePart>().First().notes,n => n.lyric == "newer");
                    manager.StartUndoGroup();
                    manager.ExecuteCmd(TrackMixCommands.Volume(stale.tracks[0],-6));
                    manager.ExecuteCmd(new UnrecordedTimingEdit(stale,133));
                    manager.EndUndoGroup();
                    Assert.Throws<NotSupportedException>(() => UtvProject.SaveExisting(manifest,stale));
                    var legacy = new SaveProjectNotification(Path.Combine(folder.FullName,"fallback.ustxp"));
                    manager.ExecuteCmd(legacy);
                    Assert.False(legacy.Succeeded);
                    Assert.False(File.Exists(legacy.Path));
                    Assert.False(manager.ChangesSaved);
                    var fallback = new SaveProjectNotification(Path.Combine(folder.FullName,"fallback.utv")) {
                        AllowPartialHistory = true
                    };
                    manager.ExecuteCmd(fallback);
                    Assert.True(fallback.Succeeded);
                    var copy = WithAudio(UtvProject.OpenCopy(fallback.Path));
                    Assert.Equal(-6, copy.tracks[0].Volume);
                    Assert.Equal(133, copy.tempos[0].bpm);
                    Assert.Equal(original, File.ReadAllBytes(origin));
                    Assert.Contains(WithAudio(UtvProject.OpenCopy(manifest)).parts.OfType<UVoicePart>().First().notes,
                        n => n.lyric == "newer");
                } finally {
                    if (previous != null) manager.ExecuteCmd(new LoadProjectNotification(previous));
                }
                var wave = reopened.parts.OfType<UWavePart>().Single();
                Assert.Equal(File.ReadAllBytes(audio),File.ReadAllBytes(wave.FilePath));
                Assert.StartsWith(Path.Combine(moved,"media"),wave.FilePath);
                Assert.Equal(("track.wav",100,10,20),(wave.name,wave.trim,wave.fadein,wave.fadeout));
                var old = WithAudio(LegacyProjectFixture.Read(origin));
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
                var source = LegacyProjectFixture.Read(fixture);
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
                var track = manager.Project.tracks[part.trackNo];
                manager.StartUndoGroup();
                while (track.TrackNo + 1 < manager.Project.tracks.Count)
                    manager.ExecuteCmd(new MoveTrackCommand(manager.Project,track,false));
                manager.EndUndoGroup();
                manager.StartUndoGroup();
                manager.ExecuteCmd(new MoveNoteCommand(part,note,120,1));
                manager.ExecuteCmd(new ChangeNoteLyricCommand(part,note,"deleted-track-note"));
                manager.EndUndoGroup();
                track.Singer = USinger.CreateMissing("utv-archive-missing-bank");
                track.RendererSettings.renderer = "CLASSIC";
                track.VoiceColorNames = new[]{"","soft"};
                track.VstSlots.Add(new OpenUtau.Core.Vst.VstPluginSlot {
                    PluginUid="archive-slot", Bypassed=true, StateData=new byte[]{2,7}
                });
                var archiveVolume = track.Volume;
                var archivePan = track.Pan;
                part.curves.Add(new UCurve(manager.Project.expressions["pitd"]) { xs={0,10}, ys={0,17} });
                note.phonemeExpressions.Add(new UExpression(manager.Project.expressions["vel"]) { index=0,value=63 });
                note.pitch.data.Last().Y = 13;
                note.phonemeOverrides.Add(new UPhonemeOverride { index = 0, phoneme = "archive-test" });
                note.Unknown = new UnknownYaml();
                note.Unknown.Add("future_note",new YamlDotNet.RepresentationModel.YamlScalarNode("preserved"));
                manager.StartUndoGroup();
                manager.ExecuteCmd(new RemoveTrackCommand(manager.Project,track));
                manager.EndUndoGroup();
                UtvProject.SaveExisting(branch,manager.Project);
                string archivedCopy = UtvProject.CreateCopy(Path.Combine(folder.FullName,"archived-copy"),manager.Project);
                Formats.LoadProject(new[]{archivedCopy});
                manager.Undo();
                UtvProject.SaveExisting(archivedCopy,manager.Project);
                Formats.LoadProject(new[]{archivedCopy});
                Assert.Contains(manager.Project.parts.OfType<UVoicePart>().Single().notes,n => n.lyric == "deleted-track-note");
                Formats.LoadProject(new[]{branch});
                Assert.Empty(manager.Project.parts.OfType<UVoicePart>());
                manager.Undo();
                part = manager.Project.parts.OfType<UVoicePart>().Single();
                note = part.notes.Single(n => n.lyric == "deleted-track-note");
                var restoredTrack = manager.Project.tracks[part.trackNo];
                Assert.Equal("utv-archive-missing-bank",restoredTrack.Singer.Name);
                Assert.Equal("CLASSIC",restoredTrack.RendererSettings.renderer);
                Assert.Equal(new[]{"","soft"},restoredTrack.VoiceColorNames);
                Assert.Equal((archiveVolume,archivePan),(restoredTrack.Volume,restoredTrack.Pan));
                Assert.Equal(new byte[]{2,7},restoredTrack.VstSlots.Single(s => s.PluginUid=="archive-slot").StateData);
                Assert.Contains(part.curves,c => c.abbr=="pitd" && c.ys.SequenceEqual(new[]{0,17}));
                Assert.Contains(note.phonemeExpressions,e => e.abbr=="vel" && e.value==63);
                Assert.Equal(13,note.pitch.data.Last().Y);
                Assert.Contains(note.phonemeOverrides,o => o.phoneme == "archive-test");
                Assert.Equal("preserved",note.Unknown!.Entries["future_note"].ToString());
                manager.Undo();
                Assert.Equal((firstLyric,twin.position,pitch),(note.lyric,note.position,note.tone));
                Assert.Single(part.notes.Where(n => n.position == twin.position && n.lyric == "twin"));
                manager.Redo();
                Assert.Equal("deleted-track-note",note.lyric);
                manager.Redo();
                Assert.Empty(manager.Project.parts.OfType<UVoicePart>());
                manager.Undo();
                UtvProject.SaveExisting(branch,manager.Project);
                Formats.LoadProject(new[]{branch});
                part = manager.Project.parts.OfType<UVoicePart>().Single();
                note = part.notes.Single(n => n.lyric == "deleted-track-note");
                manager.StartUndoGroup();
                manager.ExecuteCmd(new UnrecordedTimingEdit(manager.Project,134));
                manager.EndUndoGroup();
                var unsupported = Path.Combine(folder.FullName,"unsupported");
                Assert.Throws<NotSupportedException>(() => UtvProject.CreateCopy(unsupported,manager.Project));
                Assert.False(Directory.Exists(unsupported));
                Formats.LoadProject(new[]{archivedCopy});
                part = manager.Project.parts.OfType<UVoicePart>().Single();
                const string unknown = "unresolved-archive-expression";
                part.curves.Add(new UCurve(unknown) { xs = { 0, 20 }, ys = { 12, -4 } });
                manager.StartUndoGroup();
                manager.ExecuteCmd(new RemoveTrackCommand(manager.Project,manager.Project.tracks[part.trackNo]));
                manager.EndUndoGroup();
                // An engine can be missing on this machine. Preserve its curve
                // even if the only copy of the voice lives on the undo stack.
                UtvProject.SaveExisting(archivedCopy,manager.Project);
                Formats.LoadProject([archivedCopy]);
                Assert.Empty(manager.Project.parts.OfType<UVoicePart>());
                manager.Undo();
                UVoicePart Current() => manager.Project.parts.OfType<UVoicePart>().Single();
                UCurve Recovered() => Current().curves.Single(c => c.abbr == unknown);
                Assert.Equal(new[] { 0, 20 }, Recovered().xs);
                Assert.Equal(new[] { 12, -4 }, Recovered().ys);
                Assert.Equal(4, Recovered().Sample(10));
                UtvProject.SaveExisting(archivedCopy,manager.Project);
                Formats.LoadProject([archivedCopy]);
                Assert.Equal(new[] { 12, -4 }, Recovered().ys);
                var intact = File.ReadAllBytes(archivedCopy);
                part = Current();
                Recovered().xs[1] = -1;
                Assert.Throws<InvalidDataException>(() => UtvProject.SaveExisting(archivedCopy,manager.Project));
                Recovered().xs[1] = 20;
                Recovered().ys.RemoveAt(1);
                Assert.Throws<InvalidDataException>(() => UtvProject.SaveExisting(archivedCopy,manager.Project));
                manager.StartUndoGroup();
                manager.ExecuteCmd(new RemoveTrackCommand(manager.Project,manager.Project.tracks[part.trackNo]));
                manager.EndUndoGroup();
                Assert.Throws<InvalidDataException>(() => UtvProject.SaveExisting(archivedCopy,manager.Project));
                Assert.Equal(intact, File.ReadAllBytes(archivedCopy));
                var previousVoice = UtvProject.OpenCopy(archivedCopy).parts.OfType<UVoicePart>().Single();
                Assert.Equal(new[] { 12, -4 }, previousVoice.curves.Single(c => c.abbr == unknown).ys);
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
                var p = LegacyProjectFixture.Read(fixture);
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
