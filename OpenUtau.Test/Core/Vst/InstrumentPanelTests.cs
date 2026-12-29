using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Threading;
using OpenUtau.App.Controls;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Test.TestSupport;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

[Collection("WorkspaceSession")]
public class InstrumentPanelTests {
    sealed class Shell : Window, IWorkspaceToolHost {
        public readonly WorkspaceDialogHost Host = new();
        public void PresentTool(WorkspaceToolView tool) => Host.Push(tool);
    }

    static void Click(InstrumentDialog editor, string name) {
        var button = editor.FindControl<Button>(name)!;
        Assert.True(button.IsEffectivelyEnabled, name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    static VstPluginEntry Synth(string name) => new() {
        Uid = "test:" + name, Name = name, Vendor = "Test Vendor",
        Type = VstPluginType.VST3, Role = VstPluginRole.Instrument,
    };

    [AvaloniaFact]
    public void RefreshOffersOnlyAvailableSoundsAndRequiresOptInForAMissingPreset() {
        var shell = new Shell { Width = 800, Height = 480 };
        shell.Content = shell.Host;
        shell.Show();
        try {
            var project = OpenUtau.Core.Format.Ustx.Create();
            UWavePart Clip(string name, bool state) => new() {
                name = name, instrument = new UInstrumentClip {
                    PluginUid = "test:" + name, PluginName = name, StateBase64 = state ? "AA==" : null,
                },
            };
            var dialog = new InstrumentRefreshDialog(project,
                new[] { Clip("A", true), Clip("B", false), Clip("C", true) },
                new[] { Synth("A"), Synth("B") });
            dialog.Show(shell);
            Dispatcher.UIThread.RunJobs();
            shell.UpdateLayout();
            var choices = dialog.FindControl<StackPanel>("Clips")!.Children.Cast<CheckBox>().ToArray();
            Assert.Equal(new bool?[] { true, false, false }, choices.Select(c => c.IsChecked));
            Assert.Equal(new[] { true, true, false }, choices.Select(c => c.IsEnabled));
            var apply = dialog.FindControl<Button>("UpdateButton")!;
            Assert.True(apply.IsEnabled);
            choices[0].IsChecked = false;
            Assert.False(apply.IsEnabled);
            choices[1].IsChecked = true;
            Assert.True(apply.IsEnabled);
            Assert.True(apply.Bounds.Height > 0);
            dialog.Close();
            Assert.False(shell.Host.IsBlocking);
        } finally { shell.Host.Shutdown(); shell.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(800, 560)]
    [InlineData(1440, 900)]
    public void InlineEditorFitsAndAllowsCancellingADiscardThenUndoing(int width, int height) {
        var shell = new Shell { Width = width, Height = height };
        shell.Content = shell.Host;
        var synth = Synth("Poly");
        var project = new UProject();
        try {
            shell.Show();
            var editor = new InstrumentDialog(project, null, synth.Uid, 1920, new[] { Synth("A"), synth });
            var session = editor.ShowDialog(shell);
            Dispatcher.UIThread.RunJobs();
            shell.UpdateLayout();
            Assert.Same(shell, TopLevel.GetTopLevel(editor));
            Assert.Same(synth, editor.FindControl<ComboBox>("Plugins")!.SelectedItem);
            var piano = editor.FindControl<InstrumentPianoRoll>("Piano")!;
            Assert.True(piano.Bounds.Width > 500 && piano.Bounds.Height > 120, piano.Bounds.ToString());
            foreach (string name in new[] { "EditPlugin", "PreviewStop", "MixPreview", "ApplyLive", "Freeze", "ListView", "Import" }) {
                var button = editor.FindControl<Button>(name)!;
                var pos = button.TranslatePoint(default, shell)!.Value;
                Assert.InRange(pos.X, 0, width - button.Bounds.Width);
                Assert.InRange(pos.Y, 0, height - button.Bounds.Height);
            }
            Assert.False(editor.FindControl<Button>("ApplyLive")!.IsEnabled);
            Assert.False(editor.FindControl<Button>("Freeze")!.IsEnabled);
            Assert.False(editor.FindControl<Button>("MixPreview")!.IsEnabled);
            Click(editor, "ListView");
            Click(editor, "Add");
            Assert.True(editor.FindControl<Button>("ApplyLive")!.IsEnabled);
            Assert.True(editor.FindControl<Button>("Freeze")!.IsEnabled);
            Assert.True(editor.FindControl<Button>("MixPreview")!.IsEnabled);
            var table = editor.FindControl<DataGrid>("Notes")!;
            Assert.Single(table.ItemsSource.Cast<UInstrumentNote>());
            Click(editor, "RollView");
            shell.Host.CloseTop();
            Assert.False(session.IsCompleted);
            Assert.True(editor.FindControl<Grid>("Confirmation")!.IsVisible);
            Click(editor, "KeepButton");
            Click(editor, "UndoEdit");
            Assert.Empty(table.ItemsSource.Cast<UInstrumentNote>());
            shell.Host.CloseTop();
            Assert.True(session.IsCompleted);
            Assert.Empty(project.parts);
        } finally { shell.Host.Shutdown(); shell.Close(); }
    }

    [AvaloniaFact]
    public async Task RecordIntoAnEmptyInstrumentDiscardAndApplyWithoutAPlugin() {
        using var ui = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var shell = new Shell { Width = 960, Height = 610 };
        shell.Content = shell.Host;
        shell.Show();
        var doc = DocManager.Inst;
        var player = PlaybackManager.Inst;
        var before = (doc.Project, doc.Recovered, doc.EnableUtvRecovery, doc.playPosTick, player.AudioOutput);
        var device = new LiveInstrumentPlaybackTests.Device();
        var project = OpenUtau.Core.Format.Ustx.Create();
        try {
            doc.EnableUtvRecovery = false;
            player.AudioOutput = device;
            doc.ExecuteCmd(new LoadProjectNotification(project));
            var editor = new InstrumentDialog(project, null, null, 480, [], destinationTrack: project.tracks[0]);
            var dialog = editor.ShowDialog(shell);
            Dispatcher.UIThread.RunJobs();
            var piano = editor.FindControl<InstrumentPianoRoll>("Piano")!;
            Click(editor, "RecordView");
            Assert.True(editor.FindControl<Grid>("RecordBar")!.IsVisible);
            Assert.False(editor.FindControl<Grid>("FileBar")!.IsVisible);
            editor.FindControl<CheckBox>("CountIn")!.IsChecked = false;
            editor.FindControl<CheckBox>("RecordClick")!.IsChecked = false;
            var samples = new float[1024];
            async Task Record(bool discard) {
                device.Position = 0;
                Click(editor, "RecordStart");
                Assert.False(editor.FindControl<Button>("ApplyLive")!.IsEnabled);
                Assert.True(await device.Started.WaitAsync(TimeSpan.FromSeconds(10)),
                    editor.FindControl<TextBlock>("Status")!.Text);
                async Task Pump(int blocks) {
                    for (int i = 0; i < blocks; ++i) {
                        Assert.Equal(samples.Length, device.Output.Read(samples, 0, samples.Length));
                        device.Position += 512 * sizeof(float);
                        await Task.Delay(5);
                    }
                }
                await Pump(6);
                piano.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.S });
                await Pump(15);
                Assert.Single(piano.Recording!.Active);
                Assert.Empty(project.parts);
                piano.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = Key.S });
                Assert.Single(piano.Recording!.Completed);
                Click(editor, discard ? "DiscardTake" : "RecordStart");
                for (int i = 0; i < 200 && piano.Recording != null; ++i) await Task.Delay(10);
                Assert.Null(piano.Recording);
            }
            await Record(false);
            var note = Assert.Single(editor.NewClip().Notes);
            Assert.Equal(62, note.Key);
            Assert.Equal(98, note.Velocity);
            Assert.True(note.Length > 1);
            Click(editor, "UndoEdit");
            Assert.Empty(editor.NewClip().Notes);
            Click(editor, "RedoEdit");
            await Record(true);
            Assert.Single(editor.NewClip().Notes);
            Click(editor, "ApplyLive");
            await dialog.WaitAsync(TimeSpan.FromSeconds(10));
            var part = Assert.IsType<UWavePart>(Assert.Single(project.parts));
            Assert.Equal(480, part.position);
            Assert.Equal(BuiltinInstruments.Piano, part.instrument.PluginUid);
            Assert.Equal(note.Tick, Assert.Single(part.instrument.Notes).Tick);
            doc.Undo();
            Assert.Empty(project.parts);
        } finally {
            shell.Host.Shutdown();
            shell.Close();
            player.StopPlayback();
            await player.ReleaseInstrumentsAsync();
            player.AudioOutput = before.AudioOutput;
            doc.ExecuteCmd(new LoadProjectNotification(before.Project));
            doc.ExecuteCmd(new SetPlayPosTickNotification(before.playPosTick));
            doc.Recovered = before.Recovered;
            doc.EnableUtvRecovery = before.EnableUtvRecovery;
        }
    }

    [AvaloniaFact]
    public async Task RealDraftPlaysThroughTheMasterAndCanApplyWithoutRenderingAFile() {
        using var synth = new LocalSynth();
        using var ui = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var shell = new Shell { Width = 960, Height = 610 };
        shell.Content = shell.Host;
        shell.Show();
        var doc = DocManager.Inst;
        var player = PlaybackManager.Inst;
        var before = (doc.Project, doc.Recovered, doc.EnableUtvRecovery, doc.playPosTick, player.AudioOutput);
        var device = new LiveInstrumentPlaybackTests.Device();
        var project = OpenUtau.Core.Format.Ustx.Create();
        try {
            doc.EnableUtvRecovery = false;
            player.AudioOutput = device;
            doc.ExecuteCmd(new LoadProjectNotification(project));
            var editor = new InstrumentDialog(project, null, synth.Entry.Uid, 0, [synth.Entry],
                destinationTrack: project.tracks[0], initialNotes: [new UInstrumentNote { Length = 1920 }]);
            var dialog = editor.ShowDialog(shell);
            Dispatcher.UIThread.RunJobs();
            var repeat = editor.FindControl<CheckBox>("LoopMix")!;
            repeat.IsChecked = true;
            Click(editor, "MixPreview");
            Assert.False(repeat.IsEnabled);
            Assert.True(await device.Started.WaitAsync(TimeSpan.FromSeconds(45)));
            var samples = new float[1024];
            Assert.Equal(1024, device.Output.Read(samples, 0, samples.Length));
            Assert.True(samples.Any(x => Math.Abs(x) > .00001f));
            Assert.Empty(project.parts);
            Assert.True(editor.FindControl<Button>("EditPlugin")!.IsEffectivelyEnabled);
            Click(editor, "ListView");
            Click(editor, "Add");
            await Task.Delay(120);
            Assert.Empty(project.parts);
            Assert.Equal(0, device.Started.CurrentCount);
            Click(editor, "ApplyLive");
            await dialog.WaitAsync(TimeSpan.FromSeconds(20));
            var part = Assert.IsType<UWavePart>(Assert.Single(project.parts));
            Assert.Same(editor.CommittedPart, part);
            Assert.True(part.IsLiveInstrument);
            Assert.Empty(part.FilePath);
            Assert.Null(part.Samples);
            Assert.NotEmpty(part.instrument.StateBase64);
            Assert.Equal(2, part.instrument.Notes.Count);
            int pid = player.LiveInstruments.Status(LiveSound.For(project, part)).Pid;
            Assert.True(pid > 0);
            player.Play(project, 0);
            Assert.True(await device.Started.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Equal(pid, player.LiveInstruments.Status(LiveSound.For(project, part)).Pid);
            player.StopPlayback();
            doc.Undo();
            Assert.Empty(project.parts);
            Assert.Equal(0, player.LiveInstruments.Count);
            doc.Redo();
            Assert.True(Assert.IsType<UWavePart>(Assert.Single(project.parts)).IsLiveInstrument);
        } finally {
            shell.Host.Shutdown();
            shell.Close();
            player.StopPlayback();
            await player.ReleaseInstrumentsAsync();
            player.AudioOutput = before.AudioOutput;
            doc.ExecuteCmd(new LoadProjectNotification(before.Project));
            doc.ExecuteCmd(new SetPlayPosTickNotification(before.playPosTick));
            doc.Recovered = before.Recovered;
            doc.EnableUtvRecovery = before.EnableUtvRecovery;
        }
    }

    [AvaloniaFact]
    public void NewClipOnTrackInheritsASnapshotWithoutItsScoreAndRequiresExplicitBulkConfirmation() {
        var project = OpenUtau.Core.Format.Ustx.Create();
        var track = Assert.Single(project.tracks);
        var other = Synth("Other");
        var current = Synth("Poly");
        var source = new UInstrumentClip {
            PluginUid = current.Uid, PluginName = current.Name, StateBase64 = "AQID",
            Notes = { new UInstrumentNote { Key = 74, Tick = 300 } },
        };
        project.parts.Add(new UWavePart { instrument = source, trackNo = 0, position = 800 });
        var editor = new InstrumentDialog(project, null, null, 1500, new[] { other, current }, destinationTrack: track);
        try {
            Assert.Same(current, editor.FindControl<ComboBox>("Plugins")!.SelectedItem);
            Assert.Empty(editor.NewClip().Notes);
            Assert.Equal("AQID", editor.NewClip().StateBase64);
            Assert.NotEqual(source.InstanceId, editor.NewClip().InstanceId);
            Assert.True(editor.FindControl<Grid>("TargetScope")!.IsVisible);
            var scope = editor.FindControl<ComboBox>("ApplyScope")!;
            Assert.Equal(0, scope.SelectedIndex);
            Click(editor, "ListView");
            Click(editor, "Add");
            scope.SelectedIndex = (int)InstrumentScope.MatchingSound;
            Click(editor, "Freeze");
            Assert.True(editor.FindControl<Grid>("Confirmation")!.IsVisible);
            Click(editor, "KeepButton");
            Assert.False(editor.FindControl<Grid>("Confirmation")!.IsVisible);
            editor.FindControl<ComboBox>("Plugins")!.SelectedItem = other;
            Dispatcher.UIThread.RunJobs();
            Assert.False(editor.FindControl<Grid>("TargetScope")!.IsVisible);
            Assert.Equal(0, scope.SelectedIndex);
            Assert.Same(source, ((UWavePart)Assert.Single(project.parts)).instrument);
            Assert.Equal(74, Assert.Single(source.Notes).Key);
        } finally { editor.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOpenKeyboardPicksUpNewSoundsWithoutReplacingDraftNotesOrACachedSelection(bool cached) {
        var current = Synth("Last");
        var fresh = Synth("First");
        var editor = new InstrumentDialog(new UProject(), null, cached ? current.Uid : fresh.Uid, 0, cached ? [current] : []);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try {
            var scan = editor.FollowScanAsync(ready.Task, () => [fresh, Synth("Last")]);
            Click(editor, "ListView");
            Click(editor, "Add");
            var choices = editor.FindControl<ComboBox>("Plugins")!;
            Assert.False(scan.IsCompleted);
            ready.SetResult();
            await scan;
            Assert.Equal(BuiltinInstruments.Sounds.Count() + 2, choices.ItemCount);
            Assert.Same(cached ? current : fresh, choices.SelectedItem);
            Assert.Single(editor.NewClip().Notes);
            Assert.False(editor.FindControl<Button>("ScanInstruments")!.IsVisible);
        } finally {
            ready.TrySetResult();
            editor.Close();
        }
    }

    [AvaloniaFact]
    public void DrumGridAndTableEditTheSameNotesAndSwingCanBeUndone() {
        var editor = new InstrumentDialog(new UProject(), null, BuiltinInstruments.Drums, 0, []);
        try {
            var grid = editor.FindControl<DrumGrid>("Beats")!;
            Assert.True(grid.IsVisible);
            void Press(Key key) => grid.RaiseEvent(new KeyEventArgs {
                RoutedEvent = InputElement.KeyDownEvent, Key = key,
            });
            Press(Key.Right);
            Press(Key.Enter);
            var first = Assert.Single(editor.NewClip().Notes);
            Assert.Equal((120, 36, 10), (first.Tick, first.Key, first.Channel));
            var swing = editor.FindControl<ComboBox>("SwingAmount")!;
            swing.SelectedIndex = 4;
            Assert.Equal(161, Assert.Single(editor.NewClip().Notes).Tick);
            Click(editor, "UndoEdit");
            Assert.Equal(120, Assert.Single(editor.NewClip().Notes).Tick);
            Assert.Equal(0, swing.SelectedIndex);
            Click(editor, "RedoEdit");
            Click(editor, "StepCopy");
            Assert.Equal(new[] { 161, 2081 }, editor.NewClip().Notes.Select(n => n.Tick));
            Click(editor, "StepBack");
            Assert.False(editor.FindControl<Button>("StepCopy")!.IsEnabled);
            Click(editor, "ListView");
            Assert.False(grid.IsVisible);
            Assert.Equal(2, editor.FindControl<DataGrid>("Notes")!.ItemsSource.Cast<UInstrumentNote>().Count());
            Click(editor, "RollView");
            Assert.True(editor.FindControl<InstrumentPianoRoll>("Piano")!.IsVisible);
            Assert.Equal(2, editor.NewClip().Notes.Count);
        } finally { editor.Close(); }
    }

    [AvaloniaFact]
    public async Task EmptyRegistryStartsOnPianoAndRescanPreservesKitAndNotes() {
        var editor = new InstrumentDialog(new UProject(), null, null, 0, []);
        try {
            var choices = editor.FindControl<ComboBox>("Plugins")!;
            Assert.Equal(BuiltinInstruments.Piano, editor.NewClip().PluginUid);
            Assert.Equal(5, choices.ItemCount);
            Assert.False(editor.FindControl<Button>("EditPlugin")!.IsVisible);
            Assert.False(editor.FindControl<Button>("ResetSound")!.IsVisible);
            Assert.True(editor.FindControl<Button>("ScanInstruments")!.IsVisible);
            var kit = choices.Items.Cast<VstPluginEntry>().Single(p => p.Uid == BuiltinInstruments.Drums);
            choices.SelectedItem = kit;
            Click(editor, "ListView");
            Click(editor, "Add");
            var synth = Synth("Another");
            await editor.FollowScanAsync(Task.CompletedTask, () => [synth, synth]);
            Assert.Same(kit, choices.SelectedItem);
            Assert.Equal(6, choices.ItemCount);
            Assert.Equal(BuiltinInstruments.Drums, editor.NewClip().PluginUid);
            Assert.Single(editor.NewClip().Notes);
            Assert.True(editor.FindControl<Button>("ApplyLive")!.IsEnabled);
            choices.SelectedItem = synth;
            Assert.True(editor.FindControl<Button>("EditPlugin")!.IsVisible);
            Assert.True(editor.FindControl<Button>("ResetSound")!.IsVisible);
            Assert.Equal(synth.Uid, editor.NewClip().PluginUid);
        } finally { editor.Close(); }
    }

    [AvaloniaFact]
    public void RescanRestoresOnlyTheRequestedInstrumentAndKeepsUncommittedNotes() {
        var target = Synth("Target");
        var previous = new UWavePart {
            instrument = new UInstrumentClip {
                PluginUid = target.Uid, PluginName = target.Name, StateBase64 = "AQID",
                Notes = { new UInstrumentNote { Key = 42 } },
            },
        };
        var editor = new InstrumentDialog(new UProject(), previous, null, null, Array.Empty<VstPluginEntry>());
        try {
            Assert.True(editor.FindControl<Button>("ScanInstruments")!.IsVisible);
            Click(editor, "ListView");
            Click(editor, "Add");
            var other = Synth("Other");
            editor.RefreshMissingSound([other]);
            Assert.Null(editor.FindControl<ComboBox>("Plugins")!.SelectedItem);
            Assert.False(editor.FindControl<Button>("ApplyLive")!.IsEnabled);
            Assert.False(editor.FindControl<Button>("Freeze")!.IsEnabled);
            Assert.False(editor.FindControl<Button>("MixPreview")!.IsEnabled);
            editor.RefreshMissingSound([other, target]);
            Assert.Same(target, editor.FindControl<ComboBox>("Plugins")!.SelectedItem);
            Assert.False(editor.FindControl<Button>("ScanInstruments")!.IsVisible);
            Assert.True(editor.FindControl<Button>("ApplyLive")!.IsEnabled);
            Assert.True(editor.FindControl<Button>("Freeze")!.IsEnabled);
            Assert.True(editor.FindControl<Button>("MixPreview")!.IsEnabled);
            Assert.Equal("AQID", editor.NewClip().StateBase64);
            Assert.Equal(2, editor.NewClip().Notes.Count);
            Assert.Single(previous.instrument.Notes);
            Assert.Equal(previous.instrument.InstanceId, editor.NewClip().InstanceId);
        } finally { editor.Close(); }
    }

    [AvaloniaFact]
    public void MissingPlugInKeepsTheFrozenPartAndMidiAvailableUntilExplicitReplacement() {
        var previous = new UWavePart {
            position = 120, skip = 60,
            instrument = new UInstrumentClip {
                PluginUid = "missing", PluginName = "Old", StateBase64 = "AQID",
                Notes = { new UInstrumentNote { Tick = 240, Key = 42 } },
            },
        };
        var other = Synth("Other");
        var editor = new InstrumentDialog(new UProject(), previous, other.Uid, 1000, new[] { other });
        try {
            Assert.Null(editor.FindControl<ComboBox>("Plugins")!.SelectedItem);
            Assert.True(editor.FindControl<Button>("Export")!.IsEnabled);
            Assert.False(editor.FindControl<Button>("EditPlugin")!.IsEnabled);
            Assert.False(editor.FindControl<Button>("ApplyLive")!.IsEnabled);
            Assert.False(editor.FindControl<Button>("Freeze")!.IsEnabled);
            Assert.False(editor.FindControl<Button>("MixPreview")!.IsEnabled);
            editor.FindControl<ComboBox>("Plugins")!.SelectedItem = other;
            Dispatcher.UIThread.RunJobs();
            Assert.True(editor.FindControl<Button>("ApplyLive")!.IsEnabled);
            Assert.True(editor.FindControl<Button>("Freeze")!.IsEnabled);
            Assert.True(editor.FindControl<Button>("MixPreview")!.IsEnabled);
            editor.RequestClose();
            Assert.False(editor.IsClosed);
            Click(editor, "ConfirmButton");
            Assert.True(editor.IsClosed);
            Assert.Equal("missing", previous.instrument.PluginUid);
            Assert.Equal("AQID", previous.instrument.StateBase64);
            Assert.Equal(42, previous.instrument.Notes[0].Key);
        } finally { editor.Close(); }
    }
}
