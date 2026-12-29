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
using OpenUtau.Test.Format;
using Xunit;

namespace OpenUtau.Test.App;

public sealed partial class StudioHomeTests {
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OlderUtvOffersACreateOnlySiblingOrExplicitUpgradeOnce(bool keepOriginal) {
        if (!OperatingSystem.IsWindows()) return;
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 800, Height = 480 };
        try {
            window.Show();
            Doc.EnableUtvRecovery = false;
            var source = OpenUtau.Core.Format.Ustx.Create();
            var part = new UVoicePart { trackNo = 0, Duration = 480 };
            var note = source.CreateNote(62, 0, 240);
            note.lyric = "before";
            part.notes.Add(note);
            source.parts.Add(part);
            string file = UtvProject.CreateCopy(Path.Combine(folder.FullName, "old"), source);
            UtvDesktopPayloadTests.WritePreviousFormat(file);
            var bytes = File.ReadAllBytes(file);
            string first = Path.Combine(folder.FullName, "old", "project-NEXT.utv");
            File.WriteAllText(first, "reserved");
            Formats.LoadProject([file]);
            var project = Doc.Project;
            part = Assert.IsType<UVoicePart>(Assert.Single(project.parts));
            Doc.StartUndoGroup();
            Doc.ExecuteCmd(new ChangeNoteLyricCommand(part, part.notes.First(), "after"));
            Doc.EndUndoGroup();
            string copy = UtvProject.SuggestUpgradeCopy(project, file)!;
            Assert.Equal("project-NEXT (2).utv", Path.GetFileName(copy));
            async Task Choose(string action) {
                var save = window.Save();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var dialog = Assert.Single(window.GetVisualDescendants().OfType<UtvUpgradeDialog>());
                var buttons = dialog.GetVisualDescendants().OfType<Button>().ToList();
                var button = Assert.Single(buttons, b => b.Name == action);
                var corner = button.TranslatePoint(new Point(button.Bounds.Width, button.Bounds.Height), window);
                Assert.True(corner is { X: > 0 and <= 800, Y: > 0 and <= 480 }, corner.ToString());
                Click(button);
                await save.WaitAsync(TimeSpan.FromSeconds(10));
            }
            await Choose("Cancel");
            Assert.False(Doc.ChangesSaved);
            Assert.Equal(bytes, File.ReadAllBytes(file));
            Assert.False(File.Exists(copy));
            await Choose(keepOriginal ? "SaveNew" : "Upgrade");
            string target = keepOriginal ? copy : file;
            Assert.Equal(target, Doc.Project.FilePath);
            Assert.True(Doc.ChangesSaved);
            Assert.Equal("reserved", File.ReadAllText(first));
            if (keepOriginal) Assert.Equal(bytes, File.ReadAllBytes(file));
            else Assert.False(File.Exists(copy));
            Assert.Null(UtvProject.SuggestUpgradeCopy(project, target));
            Assert.Null(UtvProject.SuggestUpgradeCopy(project, file));
            await window.Save().WaitAsync(TimeSpan.FromSeconds(10));
            Formats.LoadProject([target]);
            part = Assert.IsType<UVoicePart>(Assert.Single(Doc.Project.parts));
            Assert.Equal("after", part.notes.First().lyric);
            Doc.Undo();
            Assert.Equal("before", part.notes.First().lyric);
        } finally {
            window.FindControl<WorkspaceDialogHost>("ToolDialogHost")!.Shutdown();
            CloseTestShell(window);
        }
    }
}
