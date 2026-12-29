using System;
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
using OpenUtau.Core.Editing;
using Xunit;

namespace OpenUtau.Test.App;

public sealed partial class StudioHomeTests {
    [AvaloniaFact]
    public async Task VocalPitchReviewUsesTheSameSelectionForMenuAndInspectorAndRejectsAStaleWrite() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1366, Height = 768 };
        void Layout() {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
        async Task<VocalPitchDialog> Tool() {
            Layout();
            var dialog = Assert.Single(window.GetVisualDescendants().OfType<VocalPitchDialog>());
            await dialog.Review.WaitAsync(TimeSpan.FromSeconds(5));
            Layout();
            return dialog;
        }
        try {
            window.ShowStudioHome(initial: true);
            window.Show();
            await window.WriteFromResourceAsync(null);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Layout();
            Doc.EnableUtvRecovery = false;
            var project = Doc.Project;
            var (part, notes) = UTVocalTests.PitchGroup(project, folder.FullName);
            await window.OpenPartFromLyrics(part);
            Layout();
            var editor = Assert.Single(window.GetVisualDescendants().OfType<PianoRoll>());
            var model = editor.ViewModel.NotesViewModel;
            model.SelectNote(notes[2]);
            Layout();

            // The menu previously used a separate, destructive masked-curve operation.
            var menu = Assert.Single(editor.ViewModel.NoteBatchEdits.Where(item =>
                item.CommandParameter is LoadRenderedPitch));
            menu.Command.Execute(menu.CommandParameter);
            var dialog = await Tool();
            Button Action(string name) => dialog.FindControl<Button>(name)!;
            CheckBox Entire() => dialog.FindControl<CheckBox>("Whole")!;
            Assert.True(Entire().IsVisible);
            Assert.False(Entire().IsChecked);
            Assert.Contains("2", Entire().Content?.ToString());
            var list = dialog.FindControl<ListBox>("Phrases")!;
            var row = Assert.IsType<PitchPhraseRow>(Assert.Single(list.Items.Cast<object>()));
            Assert.Equal(("1 / 3", "あ + あ"), (row.Count, row.Lyrics));
            Assert.Equal("1.2.120 – 1.3.360", row.Position);
            var previewCount = dialog.FindControl<TextBlock>("ProgressLabel")!;
            Assert.Contains("1", previewCount.Text);
            Entire().IsChecked = true;
            Assert.Contains("3", previewCount.Text);
            Assert.True(Action("Generate").IsEnabled);
            Click(Action("Dismiss"));
            Layout();
            Assert.True(dialog.IsClosed);
            Assert.Empty(part.curves);

            var pending = editor.ReviewVocalPitchAsync(part, false);
            dialog = await Tool();
            model.SelectNote(notes[4]);
            Click(Action("Generate"));
            await dialog.Writing;
            Assert.False(Action("Generate").IsEnabled);
            Assert.False(dialog.IsClosed);
            Assert.Empty(part.curves);
            Click(Action("Dismiss"));
            await pending;

            model.SelectNote(notes[2]);
            Layout();
            var inspector = editor.FindControl<NotePropertiesControl>("InspectorContent")!;
            Click(inspector.FindControl<Button>("GeneratePitchButton")!);
            dialog = await Tool();
            window.Width = 800;
            window.Height = 480;
            Layout();
            var apply = Action("Generate");
            var bottom = apply.TranslatePoint(new Point(apply.Bounds.Width, apply.Bounds.Height), window)!.Value;
            var table = dialog.FindControl<ListBox>("Phrases")!;
            log.WriteLine($"Pitch review 800x480, ranges={table.Bounds}, apply={bottom}");
            Assert.True(table.Bounds.Height >= 24);
            Assert.InRange(bottom.X, 0, window.Bounds.Width);
            Assert.InRange(bottom.Y, 0, window.Bounds.Height);
            int undo = Doc.GetUtvCopyCounts().Undo;
            Click(apply);
            await dialog.Writing.WaitAsync(TimeSpan.FromSeconds(5));
            Layout();
            Assert.True(dialog.IsClosed, dialog.FindControl<TextBlock>("Status")!.Text);
            Assert.Equal(undo + 1, Doc.GetUtvCopyCounts().Undo);
            var curve = Assert.Single(part.curves);
            Assert.Equal(50, curve.Sample(490));
            Assert.Equal(0, curve.Sample(660));
            Assert.Empty(part.maskedCurves);
            Doc.Undo();
            Assert.True(curve.IsEmpty);
        } finally {
            window.FindControl<WorkspaceDialogHost>("ToolDialogHost")!.Shutdown();
            CloseTestShell(window);
        }
    }
}
