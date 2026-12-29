using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using OpenUtau.App.Editing;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Theming;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.Test.TestSupport;
using OpenUtau.Theming;
using Xunit;

namespace OpenUtau.Test.App {
    [CollectionDefinition("TrackMixEditing", DisableParallelization = true)]
    public class TrackMixEditingCollection { }

    [Collection("TrackMixEditing")]
    public class TrackMixEditingTests : IDisposable {
        readonly DocManagerTestSetup.ScopedDispatcher dispatcher;
        readonly string directory = Path.Combine(Path.GetTempPath(), "utvtu-mix-" + Guid.NewGuid().ToString("N"));
        readonly string previousDataPath;
        readonly string previousRecoveryPath;
        readonly UProject previousProject;
        readonly PropertyInfo dataPath = typeof(PathManager).GetProperty(nameof(PathManager.DataPath))!;
        DocManager Doc => DocManager.Inst;

        public TrackMixEditingTests() {
            dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
            previousProject = Doc.Project;
            previousDataPath = PathManager.Inst.DataPath;
            previousRecoveryPath = Preferences.Default.RecoveryPath;
            Directory.CreateDirectory(directory);
            dataPath.SetValue(PathManager.Inst, directory);
            ColorPool.Initialize(ColorPool.DefaultSeed, Md3SchemeVariant.TonalSpot, true);
        }

        UProject Load() {
            var project = new UProject { Saved = true };
            project.tracks.Add(new UTrack("Harmony") { TrackNo = 1 });
            Doc.ExecuteCmd(new LoadProjectNotification(project));
            Assert.True(Doc.ChangesSaved);
            return project;
        }

        string Save(string name = "song") {
            string path = Path.Combine(directory, name + ".utv");
            Doc.ExecuteCmd(new SaveProjectNotification(path));
            Assert.True(Doc.ChangesSaved);
            Assert.True(File.Exists(path));
            return path;
        }

        [AvaloniaFact]
        public void EmptyAndMixedTracksKeepPencilEntryForVocals() {
            var project = Load();
            var track = project.tracks[0];
            Assert.False(TrackSourceInfo.Read(project, track).RedirectPencil);
            var audio = new UWavePart();
            project.parts.Add(audio);
            Assert.True(TrackSourceInfo.Read(project, track).RedirectPencil);
            audio.instrument = new UInstrumentClip();
            Assert.True(TrackSourceInfo.Read(project, track).RedirectPencil);
            project.parts.Add(new UVoicePart());
            Assert.False(TrackSourceInfo.Read(project, track).RedirectPencil);
            audio.instrument = null;
            Assert.False(TrackSourceInfo.Read(project, track).RedirectPencil);
        }

        [AvaloniaFact]
        public void SoundCountUsesSavedStateAndPluginNotInstanceOrFrozenAudio() {
            var project = Load();
            var track = project.tracks[0];
            void Append(string plugin, string? state, bool live) => project.parts.Add(new UWavePart {
                instrument = new() { PluginUid = plugin, PluginName = plugin, StateBase64 = state, Live = live },
            });
            Append("Vital", "AQ==", false);
            Append("Vital", "AQ==", true);
            var single = TrackSourceInfo.Read(project, track);
            Assert.Equal(1, single.Sounds);
            Assert.Equal(2, single.Count);
            Append("Vital", "Ag==", true);
            var pair = TrackSourceInfo.Read(project, track);
            Assert.Equal("Vital", pair.Label);
            Assert.Equal(2, pair.Sounds);
            Append("Piano", null, false);
            var different = TrackSourceInfo.Read(project, track);
            Assert.Equal(3, different.Sounds);
            Assert.Null(different.Label);
            Assert.Equal(TrackSourceKind.Instrument, different.Kind);
            using var vm = new TrackHeaderViewModel(track);
            Assert.True(vm.IsInstrumentTrack);
            Assert.Contains("3", vm.SourceLabel);
            Assert.Equal(4, vm.ClipCount);
        }

        [AvaloniaTheory]
        [InlineData(true)]
        [InlineData(false)]
        public void HeaderReadoutsSupportOneDragOneUndoTypedInputAndReset(bool volume) {
            var track = Load().tracks[0];
            var (window, _, header, items) = TrackHeaderLayoutTests.Setup(105, 264, track);
            var value = volume ? header.VolumeReadout : header.PanReadout;
            var field = volume ? header.VolumeTextBox : header.PanTextBox;
            double Read() => volume ? track.Volume : track.Pan * 100;
            void KeyDown(Key key) => field.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });
            void Settle() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
            try {
                Settle();
                var start = value.TranslatePoint(new Point(value.Bounds.Width / 2, value.Bounds.Height / 2), window)!.Value;
                window.MouseMove(start);
                window.MouseDown(start, MouseButton.Left);
                for (int i = 1; i <= 25; i++) window.MouseMove(start - new Vector(i, 0));
                window.MouseUp(start - new Vector(25, 0), MouseButton.Left);
                Settle();
                Assert.False(field.IsVisible);
                Assert.Null(Doc.ActiveUndoGroup);
                Assert.Equal(volume ? -2.5 : -25, Read(), 4);
                Doc.Undo();
                Settle();
                Assert.Equal(0, Read(), 4);
                Assert.True(Doc.ChangesSaved);
                void Click(MouseButton button) {
                    window.MouseMove(start);
                    window.MouseDown(start, button);
                    window.MouseUp(start, button);
                    Settle();
                }
                Click(MouseButton.Left);
                Assert.True(field.IsVisible && field.IsFocused);
                field.Text = "6";
                KeyDown(Key.Escape);
                Assert.Equal(0, Read(), 4);
                Click(MouseButton.Left);
                field.Text = "NaN";
                KeyDown(Key.Enter);
                Assert.Equal(0, Read(), 4);
                Click(MouseButton.Left);
                field.Text = "6";
                KeyDown(Key.Enter);
                Settle();
                Assert.Equal(6, Read(), 4);
                Click(MouseButton.Right);
                Assert.Equal(0, Read(), 4);
                Doc.Undo();
                Assert.Equal(6, Read(), 4);
            } finally {
                items.Clear();
                window.Close();
            }
        }

        [AvaloniaTheory]
        [InlineData(true)]
        [InlineData(false)]
        public void CopyTrackKeepsUniqueInstancesRoutingAndOptionalLanesAfterUndoAndReopen(bool includeParts) {
            var project = Load();
            var track = project.tracks[0];
            var bus = UMixBus.Create("Backing", MixBusKind.Group);
            var aux = UMixBus.Create("Hall", MixBusKind.Reverb);
            project.MixBuses = new([bus, aux]);
            track.Routing = TrackRouting.Direct.Output(bus.Id).Send(aux.Id, -11);
            track.Automation = new([new(0, -2), new(180, 1)], [new(200, 10)]);
            track.VstSlots.Add(new(0) { PluginUid = "vst3:unavailable", StateData = [1, 2, 3], ParameterValues = new() { [7] = .125f } });
            track.MixFx = new UMixFx { Enabled = true, EqLowDb = 2 };
            track.EffectRack = [new() { Kind = TrackEffectKind.Vst, VstSlot = 0 },
                new() { Kind = TrackEffectKind.Eq, Settings = new UMixFx { Enabled = true, EqLowDb = 5 } }];
            project.parts.Add(new UVoicePart { name = "Lead", trackNo = 0, Duration = 1920 });
            using var header = new TrackHeaderViewModel(track);
            if (includeParts) header.Duplicate();
            else header.DuplicateSettings();
            var copy = project.tracks[1];
            Assert.Equal(3, project.tracks.Count);
            Assert.Equal(2, project.tracks[2].TrackNo);
            Assert.Same(project, Doc.Project);
            Assert.NotSame(track.MixFx, copy.MixFx);
            Assert.NotSame(track.Phonemizer, copy.Phonemizer);
            Assert.NotSame(track.EffectRack[1].Settings, copy.EffectRack![1].Settings);
            Assert.NotEqual(track.EffectRack[1].Id, copy.EffectRack[1].Id);
            Assert.NotSame(track.VstSlots[0].StateData, copy.VstSlots[0].StateData);
            Assert.NotSame(track.VstSlots[0].ParameterValues, copy.VstSlots[0].ParameterValues);
            var slot = copy.VstSlots[0].InstanceId;
            void Check(UProject p) {
                Assert.Equal(includeParts ? 2 : 1, p.parts.Count);
                var added = p.tracks[1];
                Assert.True(added.Routing.Same(track.Routing));
                Assert.Equal(includeParts, added.Automation.Same(track.Automation));
                Assert.Equal(!includeParts, added.Automation.IsEmpty);
                Assert.Equal(slot, added.VstSlots[0].InstanceId);
                Assert.NotEqual(track.VstSlots[0].InstanceId, slot);
                Assert.Equal(new byte[] { 1, 2, 3 }, added.VstSlots[0].StateData);
                Assert.Equal(.125f, added.VstSlots[0].ParameterValues![7]);
                Assert.Equal(5, added.EffectRack![1].Settings!.EqLowDb);
            }
            Check(project);
            string path = Save();
            Formats.LoadProject([path]);
            Check(Doc.Project);
            Doc.Undo();
            Assert.Equal(2, Doc.Project.tracks.Count);
            Assert.Single(Doc.Project.parts);
            Doc.Redo();
            Check(Doc.Project);
        }

        [AvaloniaFact]
        public void RejectedHeaderAndRackEdits_RestoreTheDisplayedModelValues() {
            var track = Load().tracks[0];
            track.MixFx = new UMixFx { Enabled = true, EqLowDb = 2 };
            using var header = new TrackHeaderViewModel(track);
            using var rack = new MixFxViewModel(track);
            Doc.StartUndoGroup();
            var foreign = Doc.ActiveUndoGroup;
            header.Volume = -8;
            header.Pan = 40;
            rack.EqLowDb = 6;
            Assert.Equal(0, header.Volume);
            Assert.Equal(0, header.Pan);
            Assert.Equal(2, rack.EqLowDb);
            Assert.Equal(2, track.MixFx.EqLowDb);
            Assert.Same(foreign, Doc.ActiveUndoGroup);
            Assert.Empty(foreign!.Commands);
            Doc.EndUndoGroup();
        }

        [AvaloniaFact]
        public void MixGesture_RejectsAndPreservesAnotherControlsTransaction() {
            var track = Load().tracks[0];
            using var edits = new TrackMixEditSession(track);
            Doc.StartUndoGroup();
            var foreign = Doc.ActiveUndoGroup;
            edits.BeginGesture();
            Assert.False(edits.SetVolume(-6));
            edits.EndGesture();
            Assert.Same(foreign, Doc.ActiveUndoGroup);
            Assert.Empty(foreign!.Commands);
            Assert.Equal(0, track.Volume);
            Doc.EndUndoGroup();
            Assert.True(edits.SetVolume(-3));
            Assert.Null(Doc.ActiveUndoGroup);
            Doc.Undo();
            Assert.Equal(0, track.Volume);
        }

        [AvaloniaFact]
        public void MixGesture_AfterSaveSeal_CannotCloseAnInterveningTransaction() {
            var track = Load().tracks[0];
            using var edits = new TrackMixEditSession(track);
            edits.BeginGesture();
            Assert.True(edits.SetVolume(-3));
            Save();
            Doc.StartUndoGroup();
            var foreign = Doc.ActiveUndoGroup;
            Assert.False(edits.SetVolume(-8));
            edits.Dispose();
            Assert.Same(foreign, Doc.ActiveUndoGroup);
            Assert.Equal(-3, track.Volume);
            Assert.Empty(foreign!.Commands);
            Doc.EndUndoGroup();
        }

        [AvaloniaFact]
        public void FaderGesture_IsOneUndo_AndDoesNotRegenerateSinging() {
            var project = Load();
            var track = project.tracks[0];
            using var recorder = new Recorder();
            using var edits = new TrackMixEditSession(track);
            edits.BeginGesture();
            edits.SetVolume(-2);
            edits.SetVolume(-5);
            edits.SetVolume(-9);
            Assert.False(Doc.ChangesSaved); // even before pointer release
            Assert.True(Doc.GetUndoState(out _)); // Ctrl+Z must be enabled on the first drag
            edits.EndGesture();
            Doc.Undo();
            Assert.Equal(0, track.Volume);
            Assert.True(Doc.ChangesSaved);
            Assert.False(Doc.GetUndoState(out _));
            Doc.Redo();
            Assert.Equal(-9, track.Volume);
            Assert.False(Doc.ChangesSaved);
            Assert.DoesNotContain(recorder.Commands, cmd => cmd is PreRenderNotification);
            Assert.Contains(recorder.Commands, cmd => cmd is VolumeChangeNotification);
        }

        [AvaloniaFact]
        public void SaveDuringGesture_SplitsUndoAtTheSavedValue() {
            var track = Load().tracks[0];
            using var edits = new TrackMixEditSession(track);
            edits.BeginGesture();
            edits.SetVolume(-3);
            string path = Save();
            edits.SetVolume(-7);
            edits.EndGesture();
            Assert.False(Doc.ChangesSaved);
            Doc.Undo();
            Assert.Equal(-3, track.Volume);
            Assert.True(Doc.ChangesSaved);
            Assert.Equal(-3, UtvProject.OpenCopy(path).tracks[0].Volume);
        }

        [AvaloniaFact]
        public void UndoDuringGesture_RevertsTheCurrentDrag() {
            var track = Load().tracks[0];
            using var edits = new TrackMixEditSession(track);
            edits.SetPan(20);
            edits.BeginGesture();
            edits.SetVolume(-8);
            Doc.Undo();
            Assert.Equal(0, track.Volume);
            Assert.Equal(.2, track.Pan);
            edits.EndGesture();
            Doc.Redo();
            Assert.Equal(-8, track.Volume);
        }

        [AvaloniaFact]
        public void SoloAndMute_UndoRestoresPeers_WithoutMountedHeaders() {
            var project = Load();
            var lead = project.tracks[0];
            var harmony = project.tracks[1];
            using var leadEdits = new TrackMixEditSession(lead);
            using var harmonyEdits = new TrackMixEditSession(harmony);
            harmonyEdits.SetSolo(true);
            Save();
            leadEdits.SetSolo(true);
            Assert.True(lead.Solo);
            Assert.False(harmony.Solo);
            Assert.True(harmony.Muted);
            Doc.Undo();
            Assert.False(lead.Solo);
            Assert.True(harmony.Solo);
            Assert.True(lead.Muted);
            Assert.True(Doc.ChangesSaved);
            harmonyEdits.SetMute(true);
            Assert.True(harmony.Mute);
            Assert.False(harmony.Muted); // solo overrides explicit mute
            Doc.Undo();
            Assert.False(harmony.Mute);
        }

        [AvaloniaFact]
        public void MountedHeaders_ReadUndoState_WithoutAddingHistory() {
            var track = Load().tracks[0];
            using var header = new TrackHeaderViewModel(track);
            var strip = new MixerTrackStripViewModel(track);
            using var edits = strip.Edits;
            Assert.True(Doc.ChangesSaved);
            Assert.False(Doc.GetUndoState(out _));
            strip.ApplyVolume(-6);
            Assert.Equal(-6, header.Volume);
            Doc.Undo();
            Assert.Equal(0, header.Volume);
            Assert.True(Doc.ChangesSaved);
            Assert.False(Doc.GetUndoState(out _));
            header.Pan = 35;
            Assert.Equal(.35, track.Pan);
            Doc.Undo();
            Assert.Equal(0, header.Pan);
            Assert.True(Doc.ChangesSaved);
        }

        [AvaloniaFact]
        public void HeaderSliderGesture_IsOneUndo_AndDisposedSessionCannotWrite() {
            var track = Load().tracks[0];
            using var header = new TrackHeaderViewModel(track);
            header.BeginMixGesture();
            header.Volume = -1;
            header.Volume = -4;
            header.Volume = -9;
            header.EndMixGesture();
            Doc.Undo();
            Assert.Equal(0, track.Volume);
            Assert.True(Doc.ChangesSaved);
            Assert.False(Doc.GetUndoState(out _));
            header.Dispose();
            header.Volume = -15;
            Assert.Equal(0, track.Volume);
            Assert.True(Doc.ChangesSaved);
        }

        [AvaloniaFact]
        public void Effects_SaveThenCancel_RemainsDirty_AndUndoRecoversSavedPreview() {
            var track = Load().tracks[0];
            track.MixFx = new UMixFx { Enabled = true, EqLowDb = 0 };
            using var rack = new MixFxViewModel(track);
            rack.EqLowDb = 4;
            string path = Save();
            rack.Revert();
            Assert.Equal(0, track.MixFx!.EqLowDb);
            Assert.False(Doc.ChangesSaved);
            Assert.Equal(4, UtvProject.OpenCopy(path).tracks[0].MixFx!.EqLowDb);
            Doc.Undo();
            Assert.Equal(4, track.MixFx.EqLowDb);
            Assert.Equal(4, rack.EqLowDb);
            Assert.True(Doc.ChangesSaved);
            Doc.Redo();
            Assert.Equal(0, rack.EqLowDb);
            Save();
            Assert.Equal(0, UtvProject.OpenCopy(path).tracks[0].MixFx!.EqLowDb);
        }

        [AvaloniaFact]
        public void OldRack_CloseAfterProjectSwitch_CannotDirtyTheNewDocument() {
            var track = Load().tracks[0];
            MixFxDialog.Open(null, track);
            var windows = (Dictionary<UTrack, OpenUtau.App.Views.TrackEffectRack>)typeof(OpenUtau.App.Views.TrackEffectRack)
                .GetField("open", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            var window = windows[track];
            var panel = Assert.IsType<OpenUtau.App.Controls.FxChainPanel>(window.Content);
            panel.ViewModel.AddBuiltIn(MixFxModule.Eq);
            using var rack = new MixFxViewModel(track, panel.ViewModel.Rows[0].EffectId);
            rack.Edits!.BeginGesture();
            rack.EqLowDb = 5;
            var newProject = Load();
            rack.EqLowDb = 8; // a late binding update from the old view
            rack.Revert();
            Doc.StartUndoGroup("new document gesture");
            var newGroup = Doc.ActiveUndoGroup;
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.IsClosed);
            Assert.Same(newGroup, Doc.ActiveUndoGroup);
            Assert.Same(newProject, Doc.Project);
            Assert.True(Doc.ChangesSaved);
            Assert.Null(newProject.tracks[0].MixFx);
            Doc.EndUndoGroup();
        }

        [AvaloniaFact]
        public void FailedSave_PreservesDirtyState_PreviousPath_AndDiskContents() {
            var track = Load().tracks[0];
            string path = Save();
            var originalFile = File.ReadAllBytes(path);
            using var edits = new TrackMixEditSession(track);
            edits.SetVolume(-12);
            string blockedPath = Path.Combine(directory, "blocked.utv");
            Directory.CreateDirectory(blockedPath);
            using var recorder = new Recorder();
            Doc.ExecuteCmd(new SaveProjectNotification(blockedPath));
            Assert.False(Doc.ChangesSaved);
            Assert.Equal(path, Doc.Project.FilePath);
            Assert.Equal(originalFile, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
            Assert.Contains(recorder.Commands, cmd => cmd is ErrorMessageNotification);
            Doc.Undo();
            Assert.True(Doc.ChangesSaved);
        }

        [AvaloniaFact]
        public void MixFxModuleToggle_DoesNotMutateTheSavedSnapshot() {
            var track = Load().tracks[0];
            var original = new UMixFx { Enabled = true, EqEnabled = true };
            track.MixFx = original;
            Doc.StartUndoGroup();
            Doc.ExecuteCmd(TrackMixCommands.SetMixFxModule(track, MixFxModule.Eq, false));
            Doc.EndUndoGroup();
            Assert.True(original.EqEnabled);
            Assert.False(track.MixFx!.EqEnabled);
            Doc.Undo();
            Assert.Same(original, track.MixFx);
            Assert.True(Doc.ChangesSaved);
        }

        [AvaloniaFact]
        public void TrackChange_CanRebuildSubscribedViewsDuringDispatch() {
            var project = Load();
            TrackHeaderViewModel? header = new(project.tracks[0]);
            using var subscriber = new ViewRebuilder(() => {
                header.Dispose();
                header = new TrackHeaderViewModel(project.tracks[0]);
            });
            try {
                Doc.StartUndoGroup();
                Doc.ExecuteCmd(new AddTrackCommand(project, new UTrack("New")));
                Doc.EndUndoGroup();
                Assert.Equal(3, project.tracks.Count);
                Doc.Undo();
                Assert.Equal(2, project.tracks.Count);
            } finally {
                header.Dispose();
            }
        }

        public void Dispose() {
            if (Doc.ActiveUndoGroup != null) Doc.EndUndoGroup();
            Doc.ExecuteCmd(new LoadProjectNotification(previousProject));
            Preferences.Default.RecoveryPath = previousRecoveryPath;
            dataPath.SetValue(PathManager.Inst, previousDataPath);
            dispatcher.Dispose();
            Directory.Delete(directory, recursive: true);
        }

        sealed class Recorder : ICmdSubscriber, IDisposable {
            public readonly List<UCommand> Commands = new();
            public Recorder() => DocManager.Inst.AddSubscriber(this);
            public void OnNext(UCommand cmd, bool isUndo) => Commands.Add(cmd);
            public void Dispose() => DocManager.Inst.RemoveSubscriber(this);
        }

        sealed class ViewRebuilder : ICmdSubscriber, IDisposable {
            readonly Action rebuild;
            public ViewRebuilder(Action rebuild) {
                this.rebuild = rebuild;
                DocManager.Inst.AddSubscriber(this);
            }
            public void OnNext(UCommand cmd, bool isUndo) {
                if (cmd is TrackCommand) rebuild();
            }
            public void Dispose() => DocManager.Inst.RemoveSubscriber(this);
        }
    }
}
