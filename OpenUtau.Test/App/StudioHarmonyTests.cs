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
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.App;

public sealed partial class StudioHomeTests {
    [AvaloniaFact]
    public async Task HarmonyFlowProtectsLyricsAndSelectsAnIndependentTakeBesideTheOriginal() {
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
            for (int i = 0; i < 240 && !done(); ++i) {
                await Task.Delay(8);
                Layout();
            }
            Assert.True(done());
        }
        try {
            window.ShowStudioHome(initial: true);
            window.Show();
            await window.WriteFromResourceAsync(null);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var project = Doc.Project;
            var editor = Tool<PianoRoll>();
            var model = editor.ViewModel.NotesViewModel;
            var lead = model.Part!;
            var track = project.tracks[lead.trackNo];
            var originals = new[] { project.CreateNote(60, 90, 180), project.CreateNote(60, 270, 210),
                project.CreateNote(60, 570, 160) };
            originals[0].lyric = "a";
            originals[1].lyric = "+";
            originals[2].lyric = "b";
            History(new AddNoteCommand(lead, originals.ToList()));
            History(new SetHarmonyCommand(project, 0, new UChordChart(UScaleMode.Major,
                [UChord.Create(lead.position, lead.position + 280, 0, UChordQuality.Minor)])));
            model.DeselectNotes();
            editor.EditLyrics();
            Layout();
            editor.FindControl<TextBox>("LyricInput")!.Text = "u i";
            Layout();
            model.SelectNote(originals[1]);
            var history = Doc.GetUtvCopyCounts();
            var start = window.CreateHarmonyAsync(editor);
            var prompt = Tool<ClipDecisionDialog>();
            Click(prompt.Back);
            await start.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(history, Doc.GetUtvCopyCounts());
            Assert.True(editor.HasLyricChanges);
            Assert.Single(project.tracks);

            start = window.CreateHarmonyAsync(editor);
            Click(Tool<ClipDecisionDialog>().Apply);
            await Until(() => window.GetVisualDescendants().OfType<HarmonyDialog>().Any());
            var dialog = Tool<HarmonyDialog>();
            Assert.Equal(new[] { "u", "+", "i" }, originals.Select(n => n.lyric));
            var preview = dialog.Proposal!;
            Assert.Equal(2, preview.Notes.Count);
            Assert.Equal(1, preview.IncludedByTie);
            Assert.Equal(2, preview.ChordTones);
            var selection = dialog.FindControl<CheckBox>("SelectedOnly")!;
            selection.IsChecked = false;
            Assert.Equal(3, dialog.Proposal!.Notes.Count);
            var chords = dialog.FindControl<CheckBox>("Chords")!;
            chords.IsChecked = false;
            Assert.Equal(64, dialog.Proposal!.Notes[0].Tone);
            var combo = dialog.FindControl<ComboBox>("Interval")!;
            combo.SelectedIndex = (int)VocalInterval.Unison;
            Assert.False(chords.IsEnabled);
            Assert.Equal(60, dialog.Proposal!.Notes[0].Tone);
            combo.SelectedIndex = (int)VocalInterval.ThirdAbove;
            chords.IsChecked = selection.IsChecked = true;
            dialog.FindControl<TextBox>("TrackName")!.Text = "Answer";
            var create = dialog.FindControl<Button>("Create")!;
            foreach (var size in new[] { (800, 480), (1100, 610), (1366, 768) }) {
                (window.Width, window.Height) = size;
                Layout();
                var piano = dialog.FindControl<HarmonyPreview>("Preview")!;
                var edge = create.TranslatePoint(new Point(create.Bounds.Width, create.Bounds.Height), window)!.Value;
                log.WriteLine($"{size} preview {piano.Bounds} action {edge} combo {combo.Bounds}");
                Assert.True(combo.Bounds.Width >= 96 && piano.Bounds.Width >= 240);
                Assert.True(edge.X <= window.Bounds.Width && edge.Y <= window.Bounds.Height);
            }
            Click(create);
            await start.WaitAsync(TimeSpan.FromSeconds(8));
            Layout();
            Assert.Equal(2, project.tracks.Count);
            var harmony = model.Part!;
            Assert.NotSame(lead, harmony);
            Assert.Equal(lead.trackNo + 1, harmony.trackNo);
            Assert.Equal("Answer", project.tracks[harmony.trackNo].TrackName);
            Assert.Equal(lead.position + 90, harmony.position);
            Assert.Equal(new[] { "u", "+" }, harmony.notes.Select(n => n.lyric));
            Assert.All(harmony.notes, note => Assert.Equal(63, note.tone));
            Assert.All(lead.notes, note => Assert.Equal(60, note.tone));
            Assert.Same(track, model.Reference.Selected);
            Assert.Equal(VocalReferenceMode.Track, model.Reference.Mode);
            Assert.True(model.Reference.HasVisibleNotes);
            Assert.Same(harmony, Assert.Single(window.ViewModel.TracksViewModel.SelectedParts));
            var path = Path.Combine(folder.FullName, "voices.utv");
            Assert.True(window.ViewModel.SaveProject(path));
            Assert.Equal(2, UtvProject.OpenCopy(path).tracks.Count);
            Doc.Undo();
            Layout();
            Assert.Single(project.tracks);
            Assert.Same(lead, Assert.Single(project.parts));
            Assert.Equal("u", originals[0].lyric);
            Assert.NotSame(harmony, model.Part);
            Doc.Undo();
            Assert.Equal("a", originals[0].lyric);
            Doc.Redo();
            Doc.Redo();
            Assert.Equal(2, project.tracks.Count);
        } catch (Exception error) {
            log.WriteLine(error.ToString());
            throw;
        } finally {
            foreach (var dialog in window.GetVisualDescendants().OfType<WorkspaceToolView>()
                         .Where(d => d is HarmonyDialog or ClipDecisionDialog).ToArray()) dialog.Close();
            CloseTestShell(window);
        }
    }
}
