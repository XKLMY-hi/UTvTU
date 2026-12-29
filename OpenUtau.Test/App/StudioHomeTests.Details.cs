using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using OpenUtau.App;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using SkiaSharp;
using Xunit;

namespace OpenUtau.Test.App;

public sealed partial class StudioHomeTests {
    static CreateProjectDialog CurrentDetails(MainWindow window) {
        window.UpdateLayout();
        return Assert.Single(window.GetVisualDescendants().OfType<CreateProjectDialog>());
    }

    [AvaloniaFact]
    public async Task AlbumDetailsUpdateTheEditorAndHomeButKeepTheFileAndOriginalCover() {
        using var bitmap = new SKBitmap(512, 512);
        bitmap.Erase(SKColors.Green);
        using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 88);
        string art = Convert.ToBase64String(data.ToArray());
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 800, Height = 480 };
        try {
            window.Show();
            Doc.EnableUtvRecovery = false;
            var album = new ProjectAlbum { template = 3, author = "A", composer = "B", mixing = "C", coverJpeg = art };
            window.ViewModel.NewProject(("Draft", album), false);
            string path = Path.Combine(folder.FullName, "fixed.utv");
            Doc.ExecuteCmd(new SaveProjectNotification(path));
            Assert.Equal("Draft", window.ViewModel.ProjectTitle);
            Assert.NotNull(window.FindControl<MenuItem>("ProjectDetailsItem"));
            var project = Doc.Project;
            var editing = window.EditProjectDetailsAsync();
            var dialog = CurrentDetails(window);
            Assert.NotNull(dialog.FindControl<Image>("Photo")!.Source);
            Assert.Equal("Draft", dialog.FindControl<TextBox>("ProjectName")!.Text);
            Assert.Equal("B", dialog.FindControl<TextBox>("Composer")!.Text);
            Assert.True(dialog.FindControl<CheckBox>("ByRole")!.IsChecked);
            var confirm = dialog.FindControl<Button>("Confirm")!;
            var bottom = confirm.TranslatePoint(new Point(confirm.Bounds.Width, confirm.Bounds.Height), window);
            Assert.True(bottom.HasValue && bottom.Value.Y <= window.Bounds.Height && bottom.Value.X <= window.Bounds.Width);
            dialog.FindControl<TextBox>("ProjectName")!.Text = " Vocal A ";
            dialog.FindControl<TextBox>("Mixing")!.Text = "Mix";
            Click(confirm);
            await editing;
            Assert.Same(project, Doc.Project);
            Assert.Equal("Vocal A", project.name);
            Assert.Equal("Mix", project.album!.mixing);
            Assert.Equal("C", album.mixing);
            Assert.Equal(art, project.album.coverJpeg);
            Assert.Equal("* Vocal A", window.ViewModel.ProjectTitle);
            Assert.Equal((1, 0, 0), Doc.GetUtvCopyCounts());
            Doc.Undo();
            Assert.Equal("Draft", window.ViewModel.ProjectTitle);
            Doc.Redo();
            Doc.ExecuteCmd(new SaveProjectNotification(""));
            Assert.Equal("Vocal A", window.ViewModel.ProjectTitle);
            Assert.Equal(path, project.FilePath);
            var recent = Assert.Single(await NextStartup.ReadRecentAsync([path]));
            Assert.Equal(("Vocal A", 3, art), recent.Album!.Value);
            var unchanged = window.EditProjectDetailsAsync();
            dialog = CurrentDetails(window);
            Click(dialog.FindControl<Button>("Confirm")!);
            await unchanged;
            Assert.True(Doc.ChangesSaved);
            var cancelled = window.EditProjectDetailsAsync();
            dialog = CurrentDetails(window);
            Click(dialog.FindControl<Button>("BuiltIn")!);
            Click(dialog.FindControl<Button>("Cancel")!);
            await cancelled;
            Assert.Equal(art, project.album.coverJpeg);
            Assert.True(Doc.ChangesSaved);
            var remove = window.EditProjectDetailsAsync();
            dialog = CurrentDetails(window);
            Click(dialog.FindControl<Button>("BuiltIn")!);
            Click(dialog.FindControl<Button>("Confirm")!);
            await remove;
            Assert.Empty(project.album.coverJpeg);
            Doc.Undo();
            Assert.Equal(art, project.album.coverJpeg);
        } finally {
            window.FindControl<WorkspaceDialogHost>("ToolDialogHost")!.Shutdown();
            CloseTestShell(window);
        }
    }

    [AvaloniaFact]
    public async Task AlbumDetailsKeepUnreadableArtAndCannotApplyToAnotherProject() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false);
        try {
            window.Show();
            Doc.EnableUtvRecovery = false;
            window.ViewModel.NewProject(("Draft", new ProjectAlbum { coverJpeg = "broken?" }), false);
            var apply = window.EditProjectDetailsAsync();
            var dialog = CurrentDetails(window);
            Assert.True(dialog.FindControl<TextBlock>("ErrorHint")!.IsVisible);
            dialog.FindControl<TextBox>("Author")!.Text = "A";
            Click(dialog.FindControl<Button>("Confirm")!);
            await apply;
            Assert.Equal("broken?", Doc.Project.album!.coverJpeg);
            Assert.Equal("A", Doc.Project.album.author);
            var pending = window.EditProjectDetailsAsync();
            dialog = CurrentDetails(window);
            dialog.FindControl<TextBox>("ProjectName")!.Text = "Late";
            window.ViewModel.NewProject(("New", new ProjectAlbum()), false);
            if (!pending.IsCompleted) Click(dialog.FindControl<Button>("Confirm")!);
            await pending;
            Assert.Equal("New", Doc.Project.name);
            Assert.Equal((0, 0, 0), Doc.GetUtvCopyCounts());
        } finally {
            window.FindControl<WorkspaceDialogHost>("ToolDialogHost")!.Shutdown();
            CloseTestShell(window);
        }
    }
}
