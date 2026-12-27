using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.App.Controls;
using OpenUtau.App.Views;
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
            foreach (string name in new[] { "EditPlugin", "PreviewStop", "MixPreview", "Freeze", "ListView", "Import" }) {
                var button = editor.FindControl<Button>(name)!;
                var pos = button.TranslatePoint(default, shell)!.Value;
                Assert.InRange(pos.X, 0, width - button.Bounds.Width);
                Assert.InRange(pos.Y, 0, height - button.Bounds.Height);
            }
            Assert.False(editor.FindControl<Button>("Freeze")!.IsEnabled);
            Assert.False(editor.FindControl<Button>("MixPreview")!.IsEnabled);
            Click(editor, "ListView");
            Click(editor, "Add");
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
        var editor = new InstrumentDialog(new UProject(), null, null, 0, cached ? [current] : []);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try {
            var scan = editor.FollowScanAsync(ready.Task, () => [fresh, Synth("Last")]);
            Click(editor, "ListView");
            Click(editor, "Add");
            var choices = editor.FindControl<ComboBox>("Plugins")!;
            Assert.False(scan.IsCompleted);
            ready.SetResult();
            await scan;
            Assert.Equal(2, choices.ItemCount);
            Assert.Same(cached ? current : fresh, choices.SelectedItem);
            Assert.Single(editor.NewClip().Notes);
            Assert.False(editor.FindControl<Button>("ScanInstruments")!.IsVisible);
        } finally {
            ready.TrySetResult();
            editor.Close();
        }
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
            Assert.False(editor.FindControl<Button>("Freeze")!.IsEnabled);
            Assert.False(editor.FindControl<Button>("MixPreview")!.IsEnabled);
            editor.RefreshMissingSound([other, target]);
            Assert.Same(target, editor.FindControl<ComboBox>("Plugins")!.SelectedItem);
            Assert.False(editor.FindControl<Button>("ScanInstruments")!.IsVisible);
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
            Assert.False(editor.FindControl<Button>("Freeze")!.IsEnabled);
            Assert.False(editor.FindControl<Button>("MixPreview")!.IsEnabled);
            editor.FindControl<ComboBox>("Plugins")!.SelectedItem = other;
            Dispatcher.UIThread.RunJobs();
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
