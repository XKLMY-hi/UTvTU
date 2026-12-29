using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App;
using OpenUtau.App.Controls;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.App;

public sealed partial class StudioHomeTests {
    [AvaloniaFact]
    public async Task OfflineAudioCanBeRepairedInsideTheEditorWithoutLosingTheUndoCursor() {
        if (!OperatingSystem.IsWindows()) return;
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 800, Height = 480 };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        try {
            window.Show();
            Doc.EnableUtvRecovery = false;
            string source = AudioFile("take.wav");
            window.ViewModel.ImportAudioFiles([source], destination: Doc.Project.tracks[0], tick: 0);
            var original = Assert.IsType<UWavePart>(Assert.Single(Doc.Project.parts));
            await original.Peaks;
            original.name = new string('声', 200);
            string file = Path.Combine(folder.FullName, "song.utv");
            Doc.ExecuteCmd(new SaveProjectNotification(file));
            Assert.True(Doc.ChangesSaved);
            Assert.NotEqual(source, original.FilePath);
            File.Delete(original.FilePath);
            Formats.LoadProject([file]);
            Layout();
            var clip = Assert.IsType<UWavePart>(Assert.Single(Doc.Project.parts));
            Assert.True(clip.Missing);
            var before = Doc.GetUtvCopyCounts();
            var badge = window.FindControl<Button>("MissingMediaButton")!;
            Assert.True(badge.IsVisible);
            Assert.NotNull(window.FindControl<MenuItem>("FindMediaItem"));
            PartControl Control() => Assert.Single(window.GetVisualDescendants().OfType<PartControl>(), p => p.part == clip);
            Assert.Contains(ThemeManager.GetString("media.part"), Control().Text);
            var editing = window.FindMediaAsync();
            Layout();
            var dialog = Assert.Single(window.GetVisualDescendants().OfType<UtvMediaDialog>());
            var items = dialog.FindControl<ItemsControl>("MissingList")!;
            Assert.Equal(1, items.ItemCount);
            var rows = items.GetVisualDescendants().OfType<TextBlock>().ToList();
            Assert.Contains(rows, t => t.Text == clip.name);
            var list = items.FindAncestorOfType<ScrollViewer>()!;
            Assert.True(list.Bounds.Height > 40, list.Bounds.ToString());
            double right = 0;
            foreach (string name in new[] { "FileButton", "FolderButton", "RescanButton", "Dismiss" }) {
                var button = dialog.FindControl<Button>(name)!;
                var location = button.TranslatePoint(default, window)!.Value;
                Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled);
                Assert.True(location.X >= right && location.Y >= 0, name);
                right = location.X + button.Bounds.Width;
                Assert.True(right <= window.Bounds.Width && location.Y + button.Bounds.Height <= window.Bounds.Height, name);
            }
            log.WriteLine($"Audio repair {window.Bounds.Size}, list {list.Bounds.Size}, controls end at {right}.");
            await dialog.RestoreAsync([file]);
            Assert.Equal(1, items.ItemCount);
            Assert.True(clip.Missing);
            await dialog.RestoreAsync([source]);
            await clip.Peaks;
            Layout();
            Assert.Equal(0, items.ItemCount);
            Assert.True(dialog.FindControl<TextBlock>("Complete")!.IsVisible);
            Assert.False(dialog.FindControl<StackPanel>("Actions")!.IsVisible);
            Assert.False(clip.Missing);
            Assert.NotEmpty(clip.Peaks.Result);
            Assert.DoesNotContain(ThemeManager.GetString("media.part"), Control().Text);
            Click(dialog.FindControl<Button>("Dismiss")!);
            await editing;
            Layout();
            Assert.False(badge.IsVisible);
            Assert.True(Doc.ChangesSaved);
            Assert.Equal(before, Doc.GetUtvCopyCounts());
            Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(clip.FilePath));
            Assert.Same(clip, Assert.Single(Doc.Project.parts));
        } finally {
            window.FindControl<WorkspaceDialogHost>("ToolDialogHost")!.Shutdown();
            CloseTestShell(window);
        }
    }
}
