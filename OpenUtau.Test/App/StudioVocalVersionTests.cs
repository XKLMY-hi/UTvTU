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
using Xunit;

namespace OpenUtau.Test.App;

public sealed partial class StudioHomeTests {
    [AvaloniaFact]
    public void VocalVersionsPreviewDoesNotBindToTheLiveDocument() {
        var preview = new VocalVersionsDialog();
        Assert.False(preview.IsEnabled);
        Assert.Empty(preview.FindControl<ComboBox>("Versions")!.Items);
        Assert.False(preview.FindControl<Button>("UseVersion")!.IsEnabled);
    }

    [AvaloniaFact]
    public async Task VocalVersionFlowSavesComparesRestoresAndUndoesAnUnvoicedPhrase() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1366, Height = 768 };
        void Layout() {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
        VocalVersionsDialog Tool() {
            Layout();
            return Assert.Single(window.GetVisualDescendants().OfType<VocalVersionsDialog>());
        }
        try {
            window.ShowStudioHome(initial: true);
            window.Show();
            await window.WriteFromResourceAsync(null);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Layout();
            Doc.EnableUtvRecovery = false;
            var project = Doc.Project;
            var editor = Assert.Single(window.GetVisualDescendants().OfType<PianoRoll>());
            var model = editor.ViewModel.NotesViewModel;
            var part = model.Part!;
            var one = project.CreateNote(60, 90, 180);
            var tail = project.CreateNote(60, 270, 210);
            var outside = project.CreateNote(60, 570, 160);
            one.lyric = "a";
            tail.lyric = "+";
            outside.lyric = "next";
            History(new AddNoteCommand(part, [one, tail, outside]));
            model.SelectNote(tail);
            Click(editor.FindControl<Button>("VersionsButton")!);
            var dialog = Tool();
            Button Action(string name) => dialog.FindControl<Button>(name)!;
            TextBox Title() => dialog.FindControl<TextBox>("VersionTitle")!;
            Assert.True(dialog.FindControl<TextBlock>("EmptyHint")!.IsVisible);
            Assert.False(Action("UseVersion").IsEnabled);
            Title().Text = "Airy";
            Click(Action("SaveVersion"));
            Layout();
            var take = Assert.Single(part.VocalTakes);
            Assert.Equal(("Airy", 90, 480, 2), (take.Name, take.Start, take.End, take.Count));
            Click(Action("RenameVersion"));
            Assert.Equal("Airy", Title().Text);
            Title().Text = "Soft";
            Click(Action("SaveVersion"));
            Assert.Equal("Soft", part.VocalTakes[0].Name);
            Assert.Equal("a +", dialog.FindControl<TextBlock>("SavedWords")!.Text);
            var before = Doc.GetUtvCopyCounts();
            await dialog.Listen(false);
            Assert.Equal(before, Doc.GetUtvCopyCounts());
            Assert.True(Action("UseVersion").IsEnabled);
            Click(Action("UseVersion"));
            Assert.Equal(before, Doc.GetUtvCopyCounts());
            Assert.Same(dialog, Tool());
            Click(Action("Dismiss"));
            Layout();
            History(new ChangeNoteLyricCommand(part, one, "b"));
            model.SelectNote(one);
            var showing = window.EditVocalVersionsAsync(editor);
            dialog = Tool();
            Assert.Equal("b +", dialog.FindControl<TextBlock>("CurrentWords")!.Text);
            Assert.Equal("a +", dialog.FindControl<TextBlock>("SavedWords")!.Text);
            window.Width = 800;
            window.Height = 480;
            Layout();
            var graph = dialog.FindControl<VocalVersionPreview>("Preview")!;
            var use = Action("UseVersion");
            var bottom = use.TranslatePoint(new Point(use.Bounds.Width, use.Bounds.Height), window)!.Value;
            log.WriteLine($"Vocal versions at 800x480, graph={graph.Bounds}, apply={bottom}");
            Assert.True(graph.Bounds.Width > 350 && graph.Bounds.Height >= 60);
            Assert.InRange(bottom.X, 0, window.Bounds.Width);
            Assert.InRange(bottom.Y, 0, window.Bounds.Height);
            int undo = Doc.GetUtvCopyCounts().Undo;
            Click(use);
            await showing.WaitAsync(TimeSpan.FromSeconds(5));
            Layout();
            Assert.Equal(undo + 1, Doc.GetUtvCopyCounts().Undo);
            Assert.Equal("a", part.notes.First().lyric);
            Assert.Equal(2, model.Selection.Count());
            Assert.Equal(2, part.VocalTakes.Length);
            Assert.Same(outside, part.notes.Last());
            Assert.Same(part, model.Part);
            Doc.Undo();
            Assert.Equal("b", part.notes.First().lyric);
            Assert.Single(part.VocalTakes);
            Doc.Redo();
            Assert.Equal(2, part.VocalTakes.Length);

            showing = window.EditVocalVersionsAsync(editor);
            dialog = Tool();
            dialog.FindControl<ComboBox>("Versions")!.SelectedIndex = 0;
            Click(Action("RemoveVersion"));
            Assert.Single(part.VocalTakes);
            Click(Action("Dismiss"));
            await showing.WaitAsync(TimeSpan.FromSeconds(5));
            Doc.Undo();
            Assert.Equal(2, part.VocalTakes.Length);
            string path = Path.Combine(folder.FullName, "versions.utv");
            Assert.True(window.ViewModel.SaveProject(path));
            Assert.Equal(2, Assert.IsType<OpenUtau.Core.Ustx.UVoicePart>(Assert.Single(UtvProject.OpenCopy(path).parts)).VocalTakes.Length);

            showing = window.EditVocalVersionsAsync(editor);
            dialog = Tool();
            History(new ChangeNoteLyricCommand(part, part.notes.First(), "late"));
            Click(Action("UseVersion"));
            Assert.Equal("late", part.notes.First().lyric);
            Assert.Same(dialog, Tool());
            Click(Action("Dismiss"));
            await showing.WaitAsync(TimeSpan.FromSeconds(5));
        } finally {
            window.FindControl<WorkspaceDialogHost>("ToolDialogHost")!.Shutdown();
            CloseTestShell(window);
        }
    }
}
