using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.App;

public sealed partial class StudioHomeTests {
    [AvaloniaFact]
    public async Task ChordEditorAppliesOnlyOnRequestAndTransfersTheSelectedRangeToMidi() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1366, Height = 768 };
        void Layout() {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
        T Tool<T>() where T : Control {
            Layout();
            return Assert.Single(window.GetVisualDescendants().OfType<T>());
        }
        async Task Until(Func<bool> done) {
            for (int i = 0; i < 300 && !done(); ++i) {
                await Task.Delay(8);
                Layout();
            }
            Assert.True(done());
        }
        try {
            window.Show();
            Layout();
            var project = Doc.Project;
            var button = window.FindControl<Button>("ChordButton")!;
            var bar = window.FindControl<ChordLane>("ChordBar")!;
            var scroll = window.FindControl<Avalonia.Controls.Primitives.ScrollBar>("VScrollBar")!;
            var heads = window.FindControl<TrackHeaderCanvas>("ArrangementHeaders")!;
            var canvas = window.FindControl<PartsCanvas>("partsCanvas")!;
            Assert.False(bar.IsVisible);
            var rev = Doc.Revision;
            Doc.ExecuteCmd(new SetRangeSelectionNotification(240, 2160));
            Click(button);
            var dialog = Tool<ChordDialog>();
            var input = dialog.FindControl<TextBox>("Entry")!;
            Assert.True(input.IsKeyboardFocusWithin);
            var apply = dialog.FindControl<Button>("Apply")!;
            var midi = dialog.FindControl<Button>("Midi")!;
            input.Text = "C????";
            Layout();
            Assert.False(apply.IsEnabled);
            Assert.False(midi.IsEnabled);
            Click(dialog.FindControl<Button>("CancelButton")!);
            await Until(() => !window.FindControl<WorkspaceDialogHost>("ToolDialogHost")!.IsBlocking);
            Assert.Equal(rev, Doc.Revision);
            var task = window.EditChordsAsync(777);
            dialog = Tool<ChordDialog>();
            input = dialog.FindControl<TextBox>("Entry")!;
            apply = dialog.FindControl<Button>("Apply")!;
            dialog.FindControl<ComboBox>("Tonic")!.SelectedIndex = 5;
            dialog.FindControl<ComboBox>("Scale")!.SelectedIndex = 1;
            Click(dialog.FindControl<Panel>("Sevenths")!.Children.OfType<Button>().First());
            Assert.Equal("Fm7", input.Text);
            input.Text = "Fm7/Ab   -  Fm7/Ab";
            Assert.True(apply.IsEnabled);
            Assert.True(project.Harmony.IsEmpty);
            foreach (var size in new[] { (800, 480), (1024, 640), (1366, 768) }) {
                (window.Width, window.Height) = size;
                Layout();
                var zoom = window.FindControl<StackPanel>("ArrangeZoomActions")!;
                var right = button.TranslatePoint(new Point(button.Bounds.Width, 0), window)!.Value.X;
                var left = zoom.TranslatePoint(default, window)!.Value.X;
                log.WriteLine($"{size} chord right {right}, zoom left {left}, input {input.Bounds}, apply {apply.TranslatePoint(default, window)}, dialog {dialog.Bounds}");
                Assert.True(left >= right);
                Assert.True(input.Bounds.Width > 240);
                Assert.True(apply.TranslatePoint(new Point(apply.Bounds.Width, apply.Bounds.Height), window) is { } edge &&
                    edge.X <= window.Bounds.Width && edge.Y <= window.Bounds.Height);
            }
            Click(apply);
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            Layout();
            Assert.Equal(5, project.key);
            Assert.Equal(UScaleMode.NaturalMinor, project.Harmony.Scale);
            Assert.Equal(2, project.Harmony.Events.Count);
            Assert.True(bar.IsEffectivelyVisible);
            Assert.Equal(74, scroll.Margin.Top);
            Assert.Equal(heads.TranslatePoint(default, window)!.Value.Y, canvas.TranslatePoint(default, window)!.Value.Y, 1);
            Assert.Equal(8, bar.At((250 - bar.TickOffset) * bar.TickWidth)!.Bass);
            Assert.Null(bar.At((900 - bar.TickOffset) * bar.TickWidth));
            Doc.Undo();
            Layout();
            Assert.True(project.Harmony.IsEmpty);
            Assert.False(bar.IsVisible);
            Assert.Equal(50, scroll.Margin.Top);
            Doc.Redo();
            History(new SetSectionsCommand(project, [USection.Create("Verse", 0, 3840)]));
            Layout();
            Assert.Equal(98, scroll.Margin.Top);
            Assert.Equal(heads.TranslatePoint(default, window)!.Value.Y, canvas.TranslatePoint(default, window)!.Value.Y, 1);
            var send = window.EditChordsAsync(777);
            dialog = Tool<ChordDialog>();
            Assert.Equal("", dialog.FindControl<TextBox>("Entry")!.Text ?? "");
            Assert.False(dialog.FindControl<Button>("Apply")!.IsEnabled);
            var current = Doc.Revision;
            Click(dialog.FindControl<Button>("Midi")!);
            await Until(() => window.GetVisualDescendants().OfType<TrackSoundDialog>().Any());
            var instrument = Tool<TrackSoundDialog>();
            Assert.Equal(current, Doc.Revision);
            Click(instrument.Confirm);
            await send.WaitAsync(TimeSpan.FromSeconds(10));
            Layout();
            var clip = Assert.IsType<UVoicePart>(Assert.Single(project.parts));
            Assert.True(project.tracks[clip.trackNo].IsInstrument);
            Assert.True(window.ViewModel.ViewSwitcher.ShowPianoRoll);
            Assert.Equal(240, clip.position);
            var notes = clip.notes;
            Assert.Equal(10, notes.Count);
            Assert.Equal(new[] { 0, 1280 }, notes.Select(n => n.position).Distinct());
            Assert.All(notes, n => Assert.Equal(640, n.duration));
            var remove = window.EditChordsAsync(250, useSelection: false);
            dialog = Tool<ChordDialog>();
            Click(dialog.FindControl<Button>("Erase")!);
            Click(dialog.FindControl<Button>("Apply")!);
            await remove.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Single(project.Harmony.Events);
            Assert.Equal(10, clip.notes.Count);
            var path = Path.Combine(folder.FullName, "chart.utv");
            Assert.True(window.ViewModel.SaveProject(path));
            var copy = UtvProject.OpenCopy(path);
            Assert.True(copy.Harmony.Same(project.Harmony));
            Assert.Equal(10, copy.parts.OfType<UVoicePart>().Single().notes.Count);
            Doc.Undo();
            Assert.Equal(2, project.Harmony.Events.Count);
        } finally {
            foreach (var dialog in window.GetVisualDescendants().OfType<WorkspaceToolView>().Where(
                         v => v is ChordDialog or TrackSoundDialog or InstrumentDialog or ClipDecisionDialog).ToArray()) dialog.Close();
            CloseTestShell(window);
        }
    }

    [AvaloniaFact]
    public async Task ChordTransferRespectsPendingMidiAndRejectsStaleCharts() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1152, Height = 736 };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        T Tool<T>() where T : Control {
            Layout();
            return Assert.Single(window.GetVisualDescendants().OfType<T>());
        }
        try {
            window.Show();
            Layout();
            var project = Doc.Project;
            var create = new InstrumentDialog(project, null, startTick: 480, destinationTrack: project.tracks[0]).ShowDialog(window);
            var instrument = Tool<InstrumentDialog>();
            Click(instrument.FindControl<Button>("ListView")!);
            Click(instrument.FindControl<Button>("Add")!);
            Layout();
            Assert.True(instrument.HasPendingEdits);
            var open = window.EditChordsAsync(40, false);
            var editor = Tool<ChordDialog>();
            var text = editor.FindControl<TextBox>("Entry")!;
            text.Text = "Cm - Cm";
            text.SelectionStart = 3;
            text.SelectionEnd = 4;
            Click(editor.FindControl<Panel>("Triads")!.Children.OfType<Button>().First());
            Assert.Equal("Cm C Cm", text.Text);
            Click(editor.FindControl<Button>("Midi")!);
            for (int i = 0; i < 200 && !window.GetVisualDescendants().OfType<ClipDecisionDialog>().Any(); i++) {
                await Task.Delay(8);
                Layout();
            }
            var prompt = Tool<ClipDecisionDialog>();
            Assert.Equal(3, project.Harmony.Events.Count);
            Click(prompt.Back);
            await open.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(instrument, Tool<InstrumentDialog>());
            Assert.Single(instrument.NewClip().Notes);
            Assert.Empty(project.parts);

            open = window.EditChordsAsync(20, false);
            editor = Tool<ChordDialog>();
            editor.FindControl<TextBox>("Entry")!.Text = "D";
            var current = Doc.Revision;
            History(new SetHarmonyCommand(project, 2, UChordChart.Empty));
            Assert.Equal(current, Doc.Revision); // guidance edits do not restart synthesis
            Click(editor.FindControl<Button>("Apply")!);
            Layout();
            Assert.False(editor.IsClosed);
            Assert.False(editor.FindControl<Button>("Apply")!.IsEnabled);
            Assert.True(project.Harmony.IsEmpty);
            Click(editor.FindControl<Button>("CancelButton")!);
            await open.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(await instrument.ApplyDraft());
            await create.WaitAsync(TimeSpan.FromSeconds(8));
            var result = Assert.IsType<UWavePart>(Assert.Single(project.parts));
            Assert.Equal(480, result.position);
            Assert.Single(result.instrument!.Notes);
        } finally {
            foreach (var dialog in window.GetVisualDescendants().OfType<WorkspaceToolView>().Where(
                         v => v is ChordDialog or TrackSoundDialog or InstrumentDialog or ClipDecisionDialog).ToArray()) dialog.Close();
            CloseTestShell(window);
        }
    }
}
