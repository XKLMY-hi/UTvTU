using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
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
    static void SendKey(Control source, Key key, KeyModifiers modifiers = KeyModifiers.None) {
        source.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers });
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void TrackNameClickSelectsDoubleClickRenamesAndSelectionModifiersStillWork() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1280, Height = 800 };
        var tracks = window.ViewModel.TracksViewModel;
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        try {
            window.Show();
            var project = new UProject { Saved = true };
            while (project.tracks.Count < 3)
                project.tracks.Add(new UTrack("Vocal") { TrackNo = project.tracks.Count });
            Doc.ExecuteCmd(new LoadProjectNotification(project));
            Layout();
            var rows = window.GetVisualDescendants().OfType<TrackHeader>().OrderBy(h => h.ViewModel!.TrackNo).ToList();
            void Pick(int index, RawInputModifiers modifiers = RawInputModifiers.None) {
                var button = rows[index].TrackNameButton;
                var p = button.TranslatePoint(new Point(button.Bounds.Width / 2, 12), window)!.Value;
                window.MouseMove(p);
                window.MouseDown(p, MouseButton.Left, modifiers);
                window.MouseUp(p, MouseButton.Left, modifiers);
                Layout();
            }
            var revision = Doc.Revision;
            Pick(0);
            Assert.Same(project.tracks[0], Assert.Single(tracks.SelectedTracks));
            Assert.False(rows[0].TrackNameEditor.IsVisible);
            Pick(2, RawInputModifiers.Shift);
            Assert.Equal(3, tracks.SelectedTracks.Count);
            Pick(1, RawInputModifiers.Control);
            Assert.Equal(new[] { project.tracks[0], project.tracks[2] }, tracks.SelectedTracks);
            SendKey(rows[1].TrackNameButton, Key.F2);
            Assert.DoesNotContain(rows, row => row.TrackNameEditor.IsVisible);
            Pick(2);
            Pick(2);
            var editor = rows[2].TrackNameEditor;
            Assert.True(editor.IsFocused);
            Assert.False(rows[2].CanChangeTrack);
            var old = project.tracks[2].TrackName;
            Assert.Equal(old, editor.SelectedText);
            editor.Text = "discard";
            SendKey(editor, Key.Escape);
            Assert.False(editor.IsVisible);
            Assert.Equal(old, project.tracks[2].TrackName);
            Assert.Equal(revision, Doc.Revision);
            SendKey(rows[2].TrackNameButton, Key.F2);
            Assert.True(editor.IsFocused);
            editor.Text = "   和声 01  ";
            SendKey(editor, Key.Enter);
            Assert.Equal("和声 01", project.tracks[2].TrackName);
            Assert.Equal("和声 01", rows[2].TrackNameButton.Content);
            Doc.Undo();
            Assert.Equal(old, project.tracks[2].TrackName);
            Doc.Redo();
            Assert.Equal("和声 01", project.tracks[2].TrackName);
            SendKey(rows[2].TrackNameButton, Key.F2);
            editor.Text = "   ";
            Pick(0);
            Assert.False(editor.IsVisible);
            Assert.Equal("和声 01", project.tracks[2].TrackName);
        } finally {
            CloseTestShell(window);
        }
    }

    [AvaloniaFact]
    public void TrackNameF2RealizesOffscreenTrackAndSaveIncludesFocusedNameAfterScroll() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1280, Height = 800 };
        var tracks = window.ViewModel.TracksViewModel;
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        try {
            window.Show();
            var project = new UProject { Saved = true };
            while (project.tracks.Count < 80)
                project.tracks.Add(new UTrack("Vocal") { TrackNo = project.tracks.Count });
            Doc.ExecuteCmd(new LoadProjectNotification(project));
            var path = Path.Combine(folder.FullName, "names.utv");
            Doc.ExecuteCmd(new SaveProjectNotification(path));
            Layout();
            var selected = project.tracks[56];
            var old = selected.TrackName;
            tracks.SelectTrack(selected);
            SendKey(window, Key.F2);
            Layout();
            var row = window.GetVisualDescendants().OfType<TrackHeader>().Single(h => h.TrackNameEditor.IsVisible);
            Assert.True(row.TrackNameEditor.IsFocused);
            Assert.Equal(57, row.ViewModel!.TrackNo);
            row.TrackNameEditor.Text = "  副歌  ";
            tracks.TrackOffset = 0;
            Layout();
            Assert.Equal(57, row.ViewModel.TrackNo);
            Assert.True(row.TrackNameEditor.IsFocused);
            SendKey(row.TrackNameEditor, Key.S, KeyModifiers.Control);
            Layout();
            Assert.False(row.TrackNameEditor.IsVisible);
            Assert.True(Doc.ChangesSaved);
            Assert.Equal("副歌", UtvProject.OpenCopy(path).tracks[56].TrackName);
            Assert.Single(project.tracks.Where(t => t.TrackName == "副歌"));
            Doc.Undo();
            Assert.Equal(old, selected.TrackName);
        } finally {
            CloseTestShell(window);
        }
    }
}
