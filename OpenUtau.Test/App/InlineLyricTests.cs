using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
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
    public async Task InlineLyricsPersistAcrossMixerAndSaveOnlyWhenApplied() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1366, Height = 768 };
        void Layout() {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
        ClipDecisionDialog Prompt() {
            Layout();
            return Assert.Single(window.GetVisualDescendants().OfType<ClipDecisionDialog>());
        }
        try {
            window.ShowStudioHome(initial: true);
            window.Show();
            await window.WriteFromResourceAsync(null);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var piano = Assert.Single(window.GetVisualDescendants().OfType<PianoRoll>());
            var model = piano.ViewModel.NotesViewModel;
            var part = model.Part!;
            var ns = new[] { Doc.Project.CreateNote(61, 30, 240), Doc.Project.CreateNote(62, 270, 240), Doc.Project.CreateNote(61, 610, 210) };
            foreach (var note in ns) note.lyric = "old";
            History(new AddNoteCommand(part, ns.ToList()));
            model.DeselectNotes();
            string path = Path.Combine(folder.FullName, "words.utv");
            Assert.True(window.ViewModel.SaveProject(path));
            string[] Stored() => UtvProject.OpenCopy(path).parts.OfType<UVoicePart>().Single().notes.Select(n => n.lyric).ToArray();
            Layout();
            var entry = piano.FindControl<Button>("LyricEditButton")!;
            Assert.True(entry.IsEffectivelyVisible);
            Click(entry);
            Layout();
            var input = piano.FindControl<TextBox>("LyricInput")!;
            var apply = piano.FindControl<Button>("LyricApply")!;
            var preview = piano.FindControl<TextBlock>("LyricPreview")!;
            var batch = piano.FindControl<Border>("LyricBatch")!;
            Assert.True(input.IsEffectivelyVisible && input.IsKeyboardFocusWithin);
            Assert.False(piano.FindControl<Grid>("LyricRibbon")!.IsEffectivelyVisible);
            Assert.Empty(window.GetVisualDescendants().OfType<LyricsDialog>());
            var revision = Doc.Revision;
            input.Text = "いろ";
            var save = window.Save();
            Assert.False(Prompt().Apply.IsEnabled);
            Click(Prompt().Proceed);
            await save.WaitAsync(TimeSpan.FromSeconds(10));
            Layout();
            Assert.Equal("いろ", input.Text);
            Assert.Contains("□", preview.Text);
            Assert.False(apply.IsEnabled);
            Assert.True(piano.HasLyricChanges);
            Assert.All(Stored(), word => Assert.Equal("old", word));
            input.Text = "ひかりえ";
            Layout();
            Assert.Contains("⟨え⟩", preview.Text);
            Assert.False(apply.IsEnabled);
            window.OnMenuMixer(window, new RoutedEventArgs());
            Layout();
            Assert.False(input.IsEffectivelyVisible);
            var render = window.ResolveDraft(DraftPurpose.Render);
            Click(Prompt().Back);
            Assert.False(await render.WaitAsync(TimeSpan.FromSeconds(5)));
            Layout();
            Assert.True(input.IsEffectivelyVisible);
            Assert.Equal("ひかりえ", input.Text);
            Assert.Equal(revision, Doc.Revision);
            model.SelectNote(ns[1]);
            input.Text = "ひかり";
            Layout();
            Assert.True(apply.IsEnabled);
            Assert.Equal(3, piano.Draft!.Required);
            History(new RenameTrackCommand(Doc.Project, Doc.Project.tracks[0], "Harmony"));
            Layout();
            Assert.True(apply.IsEnabled);
            Assert.Contains("Harmony", piano.FindControl<TextBlock>("LyricTarget")!.Text);
            Assert.Equal(0, Doc.GetUtvCopyCounts().Item3);
            foreach (var size in new[] { (800, 480), (910, 760), (1366, 768) }) {
                (window.Width, window.Height) = size;
                Layout();
                log.WriteLine($"{size}: draft={batch.Bounds}, input={input.Bounds}, apply={apply.Bounds}, notes={model.Bounds}");
                Assert.True(input.Bounds.Width >= 130 && model.Bounds.Height >= 80);
                Assert.True(apply.TranslatePoint(new Point(apply.Bounds.Width, 0), piano)!.Value.X <= piano.Bounds.Width);
            }
            var close = window.ResolveDraft(DraftPurpose.Exit);
            var stale = Prompt();
            input.Text = "かえる";
            Click(stale.Apply);
            Assert.False(await close.WaitAsync(TimeSpan.FromSeconds(5)));
            Layout();
            Assert.True(piano.HasLyricChanges);
            Assert.All(ns, n => Assert.Equal("old", n.lyric));
            save = window.Save();
            Click(Prompt().Apply);
            await save.WaitAsync(TimeSpan.FromSeconds(12));
            Layout();
            Assert.False(batch.IsVisible);
            Assert.Null(piano.Draft);
            Assert.Equal(new[] { "か", "え", "る" }, Stored());
            Doc.Undo();
            Layout();
            Assert.All(ns, n => Assert.Equal("old", n.lyric));
            Doc.Redo();
            Layout();
            Assert.Equal(new[] { "か", "え", "る" }, part.notes.Select(n => n.lyric));
            model.SelectNote(ns[1]);
            piano.EditLyrics();
            Layout();
            Assert.Equal("え", input.Text);
            Assert.False(input.CanUndo);
            input.Undo();
            Assert.Equal("え", input.Text);
            Click(piano.FindControl<Button>("LyricCancel")!);
        } finally {
            CloseTestShell(window);
        }
    }

    [AvaloniaFact]
    public async Task InlineLyricsFollowTheOriginalClipAndProtectLocalTextFromTrackCommands() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1280, Height = 780 };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        try {
            window.ShowStudioHome(initial: true);
            window.Show();
            await window.WriteFromResourceAsync(null);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var piano = Assert.Single(window.GetVisualDescendants().OfType<PianoRoll>());
            var model = piano.ViewModel.NotesViewModel;
            var part = model.Part!;
            var other = new UVoicePart { position = part.End, Duration = 1920, trackNo = part.trackNo };
            History(new AddPartCommand(Doc.Project, other));
            var n = Doc.Project.CreateNote(60, 100, 240);
            History(new AddNoteCommand(part, n));
            model.SelectNote(n);
            piano.EditLyrics();
            Layout();
            var input = piano.FindControl<TextBox>("LyricInput")!;
            input.Text = "new";
            Layout();
            var revision = Doc.Revision;
            input.RaiseEvent(new KeyEventArgs { Key = Key.Delete, RoutedEvent = InputElement.KeyDownEvent });
            input.RaiseEvent(new KeyEventArgs { Key = Key.Z, KeyModifiers = KeyModifiers.Control, RoutedEvent = InputElement.KeyDownEvent });
            Assert.Equal(revision, Doc.Revision);
            Assert.Contains(n, part.notes);
            input.Text = "new";
            var open = window.OpenPartFromLyrics(other);
            Layout();
            Click(Assert.Single(window.GetVisualDescendants().OfType<ClipDecisionDialog>()).Back);
            await open.WaitAsync(TimeSpan.FromSeconds(5));
            Layout();
            Assert.Same(part, model.Part);
            Assert.Equal("new", input.Text);
            History(new ChangeNoteLyricCommand(part, n, "outside"));
            Layout();
            Assert.False(piano.FindControl<Button>("LyricApply")!.IsEnabled);
            open = window.OpenPartFromLyrics(other);
            Layout();
            var prompt = Assert.Single(window.GetVisualDescendants().OfType<ClipDecisionDialog>());
            Assert.False(prompt.Apply.IsEnabled);
            Click(prompt.Proceed);
            await open.WaitAsync(TimeSpan.FromSeconds(5));
            Layout();
            Assert.Same(other, model.Part);
            Assert.Null(piano.Draft);
            Assert.Equal("outside", n.lyric);
        } finally { CloseTestShell(window); }
    }
}
