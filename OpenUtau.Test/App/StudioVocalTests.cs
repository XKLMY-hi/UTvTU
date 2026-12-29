using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.App;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Test.App;

public sealed partial class StudioHomeTests {
    static (UProject project, UVoicePart harmony, UVoicePart lead, UVoicePart extra) Voices() {
        var project = OpenUtau.Core.Format.Ustx.Create();
        project.tracks[0].TrackName = "Harmony L";
        project.tracks.Add(new UTrack("Lead") { TrackNo = 1 });
        project.tracks.Add(new UTrack("Harmony R") { TrackNo = 2 });
        project.tracks.Add(new UTrack("Empty") { TrackNo = 3 });
        var harmony = new UVoicePart { position = 1920, Duration = 3840, trackNo = 0 };
        var lead = new UVoicePart { position = 1440, Duration = 3840, trackNo = 1 };
        var extra = new UVoicePart { position = 2400, Duration = 1920, trackNo = 2 };
        harmony.notes.Add(project.CreateNote(59, 240, 180));
        lead.notes.Add(project.CreateNote(76, 0, 480));      // touches, does not intersect
        lead.notes.Add(project.CreateNote(72, 480, 720));
        lead.notes.Add(project.CreateNote(71, 1920, 240));
        extra.notes.Add(project.CreateNote(60, 100, 300));
        project.parts.AddRange([harmony, lead, extra]);
        Doc.ExecuteCmd(new LoadProjectNotification(project));
        return (project, harmony, lead, extra);
    }

    static void History(UCommand cmd) {
        Doc.StartUndoGroup("test");
        try { Doc.ExecuteCmd(cmd); }
        finally { Doc.EndUndoGroup(); }
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void VocalReferenceFiltersByProjectTimeLeavesInputAndSelectionOnTheEditedPart() {
        var (project, harmony, lead, extra) = Voices();
        using var model = new NotesViewModel();
        model.Bounds = new Rect(0, 0, 480, 240);
        model.TickWidth = .5;
        model.TrackHeight = 20;
        model.TrackOffset = 3;
        model.Part = harmony;
        var current = harmony.notes.First();
        model.SelectNote(current);
        var reference = model.Reference;
        var revision = Doc.Revision;
        Assert.Equal(new[] { project.tracks[1], project.tracks[2] }, reference.Candidates().ToArray());
        Assert.False(reference.Choose(VocalReferenceMode.Track, project.tracks[0]));
        Assert.False(reference.Choose(VocalReferenceMode.Track, project.tracks[3]));
        Assert.True(reference.Choose(VocalReferenceMode.Track, project.tracks[1]));
        Assert.Equal("Lead", reference.Name);
        Assert.Same(lead, Assert.Single(reference.Parts));
        var guide = reference.For(lead)!;
        var visible = Assert.Single(guide.Window(1, 960).ToArray());
        Assert.Equal((0, 720, 72d), (visible.Start, visible.End, visible.Tone));
        Assert.True(guide.Window(720, 1440).IsEmpty);
        var point = model.TickToneToPoint(280, 72 - .5);
        Assert.InRange(point.Y, 1, 239);
        Assert.False(model.HitTest.HitTestNote(point).hitBody);
        var target = model.TickToneToPoint(280, 59 - .5);
        Assert.InRange(target.Y, 1, 239);
        Assert.Same(current, model.HitTest.HitTestNote(target).note);
        var fitted = (model.TrackHeight, model.TrackOffset);
        model.TickOffset = 1700;
        Assert.True(reference.Empty);
        Assert.False(reference.Fit());
        Assert.Equal(fitted, (model.TrackHeight, model.TrackOffset));
        model.TickOffset = 0;
        Assert.True(reference.Choose(VocalReferenceMode.All));
        Assert.Contains(extra, reference.Parts);
        model.TrackOffset = 2;
        model.TickOffset = 650;
        Assert.Equal(2, model.TrackOffset);
        Assert.True(reference.Fit());
        Assert.True(model.TrackOffset > 2);
        reference.Choose(VocalReferenceMode.Off);
        Assert.Equal((20d, 3d), (model.TrackHeight, model.TrackOffset));
        Assert.Empty(reference.Parts);
        Assert.False(reference.Empty);
        Assert.Same(current, Assert.Single(model.Selection));
        Assert.Equal(revision, Doc.Revision);
    }

    [AvaloniaFact]
    public void VocalReferenceRetainsIdentityThroughEditsUndoAndReorderWithoutRetargeting() {
        var (project, harmony, lead, _) = Voices();
        using var model = new NotesViewModel { Part = harmony, Bounds = new Rect(0, 0, 760, 230) };
        var note = harmony.notes.First();
        model.SelectNote(note);
        var reference = model.Reference;
        var singer = project.tracks[1];
        reference.Choose(VocalReferenceMode.Track, singer);
        History(new MoveTrackCommand(project, singer, up: false));
        Assert.Equal(2, lead.trackNo);
        Assert.Same(singer, reference.Selected);
        Assert.Same(lead, Assert.Single(reference.Parts));
        History(new RenameTrackCommand(project, singer, "Lead vocal"));
        Assert.Equal("Lead vocal", reference.Name);
        var updated = new UVoicePart { trackNo = lead.trackNo, position = lead.position, Duration = lead.Duration };
        updated.notes.Add(project.CreateNote(69, 500, 200));
        History(new ReplacePartCommand(project, lead, updated));
        Assert.Same(harmony, model.Part);
        Assert.Same(note, Assert.Single(model.Selection));
        Assert.Null(reference.For(lead));
        Assert.Equal(69d, Assert.Single(reference.For(updated)!.Window(0, 480).ToArray()).Tone);
        Doc.Undo();
        Dispatcher.UIThread.RunJobs();
        Assert.Same(harmony, model.Part);
        Assert.Same(note, Assert.Single(model.Selection));
        Assert.Same(lead, Assert.Single(reference.Parts));
        History(new RemoveTrackCommand(project, singer));
        Assert.False(reference.Enabled);
        Assert.Null(reference.Selected);
        Assert.Empty(reference.Parts);
        Doc.Undo();
        Dispatcher.UIThread.RunJobs();
        Assert.False(reference.Enabled);
        Assert.True(reference.Choose(VocalReferenceMode.Track, singer));
        Doc.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Format.Ustx.Create()));
        Dispatcher.UIThread.RunJobs();
        Assert.Null(reference.Selected);
        Assert.Empty(reference.Parts);
        Assert.Null(model.Part);
    }

    [AvaloniaFact]
    public void VocalReferenceReadOnlyOutlineSurvivesUnisonAndClipsBothBoundaries() {
        var (_, harmony, lead, _) = Voices();
        var note = lead.notes.Skip(1).First();
        note.duration = 600;
        harmony.position = lead.position + note.position + 100;
        harmony.Duration = 250;
        var guide = new VocalReference.Guide(Doc.Project.tracks[1], lead, harmony);
        var cropped = Assert.Single(guide.Window(0, 1000).ToArray());
        Assert.Equal((0, 250), (cropped.Start, cropped.End));
        var a = new Point(40.5, 33.6);
        var size = new Size(150, 16);
        var ghost = NotesGeometry.ReferenceRect(a, size);
        var body = NotesGeometry.NoteBodyRect(a, size);
        Assert.True(ghost.Top < body.Top && ghost.Bottom > body.Bottom);
        Assert.True(ghost.Left <= body.Left && ghost.Right > body.Right);
        Assert.True(NotesGeometry.ReferenceRect(a, new Size(.05, 8)).Width > 0);
    }

    [AvaloniaFact]
    public void VocalReferenceMenuDoesNotReloadThePartOrWriteNamedTrackPreferences() {
        var (project, harmony, lead, _) = Voices();
        Preferences.Default.ShowGhostNotes = false;
        using var piano = new PianoRoll(new PianoRollViewModel());
        var window = new Window { Content = piano, Width = 1240, Height = 720 };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        try {
            window.Show();
            piano.InitializePianoRollWindowAsync();
            Doc.ExecuteCmd(new LoadPartNotification(harmony, project, harmony.position));
            Layout();
            var model = piano.ViewModel.NotesViewModel;
            var current = harmony.notes.First();
            model.SelectNote(current);
            Assert.False(model.Reference.Enabled);
            var trigger = piano.FindControl<Button>("ReferenceButton")!;
            Assert.True(trigger.IsEffectivelyVisible && trigger.Bounds.Width > 40);
            var menu = piano.CreateReferenceMenu();
            var choices = menu.Items.OfType<MenuItem>().ToList();
            Assert.Equal(5, choices.Count);
            Assert.False(choices.Last().IsEnabled);
            choices[2].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Layout();
            Assert.True(model.Reference.Enabled);
            Assert.Same(lead, Assert.Single(model.Reference.Parts));
            Assert.False(Preferences.Default.ShowGhostNotes);
            Assert.Equal("Lead", piano.FindControl<TextBlock>("ReferenceName")!.Text);
            Assert.False(piano.FindControl<TextBlock>("ReferenceEmpty")!.IsVisible);
            Assert.Same(current, Assert.Single(model.Selection));
            piano.CreateReferenceMenu().Items.OfType<MenuItem>().First().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Layout();
            Assert.False(model.Reference.Enabled);
            Assert.Same(current, Assert.Single(model.Selection));
        } finally {
            window.Close();
        }
    }
    [AvaloniaFact]
    public void LyricRibbonSeeksToAbsoluteOnsetDragsBothWaysAndReusesItsButtons() {
        var (project, harmony, lead, _) = Voices();
        harmony.notes.Clear();
        const int count = 2048;
        harmony.Duration = 480 * count + 960;
        for (int i = 0; i < count; ++i) {
            var note = project.CreateNote(64 + i % 4, i * 480 + 130, 240);
            note.lyric = i switch { 0 => "だ", 1 => "+", 2 => "ね", _ => i.ToString() };
            harmony.notes.Add(note);
        }
        var notes = harmony.notes.ToArray();
        using var player = new PlaybackViewModel();
        using var piano = new PianoRoll(new PianoRollViewModel { PlaybackViewModel = player });
        var window = new Window { Content = piano, Width = 1080, Height = 600 };
        void Layout() {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
        try {
            window.Show();
            piano.InitializePianoRollWindowAsync();
            Doc.ExecuteCmd(new LoadPartNotification(harmony, project, harmony.position));
            Layout();
            var strip = piano.FindControl<StackPanel>("LyricWords")!;
            var counter = piano.FindControl<TextBlock>("WordCount")!;
            var model = piano.ViewModel.NotesViewModel;
            var revision = Doc.Revision;
            string Label(int slot) => ((TextBlock)((Button)strip.Children[slot]).Content!).Text!;
            Point At(int slot) {
                var word = strip.Children[slot];
                return word.TranslatePoint(new Point(word.Bounds.Width / 2, word.Bounds.Height / 2), window)!.Value;
            }
            void Drag(int start, int end) {
                window.MouseMove(At(start));
                window.MouseDown(At(start), MouseButton.Left);
                window.MouseMove(At(end));
                window.MouseUp(At(end), MouseButton.Left);
                Layout();
            }
            Assert.True(strip.IsEffectivelyVisible);
            Assert.InRange(strip.Children.Count, 4, 36);
            Assert.Equal("+", Label(1));
            Drag(1, 1);
            Assert.Same(notes[1], Assert.Single(model.Selection));
            Assert.Equal(harmony.position + 480 + 130, Doc.playPosTick);
            Drag(0, 3);
            Assert.Equal(notes.Take(4), model.Selection.ToArray());
            Assert.Same(notes[3], model.Selection.Head);
            Assert.Equal("4 / 2048", counter.Text);
            Assert.Equal(harmony.position + 130, Doc.playPosTick);
            Drag(3, 1);
            Assert.Equal(notes.Skip(1).Take(3), model.Selection.ToArray());
            Assert.Same(notes[1], model.Selection.Head);
            Assert.Equal("3 / 2048", counter.Text);
            model.SelectNote(notes[^1]);
            Layout();
            Assert.Contains(strip.Children.OfType<Button>(), b => b.IsVisible &&
                ((TextBlock)b.Content!).Text == "2047" && b.Classes.Contains("current"));
            Assert.InRange(strip.Children.Count, 4, 36);
            Assert.Equal(revision, Doc.Revision);
            model.SelectNote(notes[0]);
            Layout();
            History(new ChangeNoteLyricCommand(harmony, notes[0], "changed"));
            Layout();
            Assert.Equal("changed", Label(0));
            Doc.Undo();
            Layout();
            Assert.Equal("だ", Label(0));
            window.Height = 270;
            Layout();
            Assert.False(strip.IsEffectivelyVisible);
            window.Width = 510;
            window.Height = 360;
            Layout();
            Assert.True(strip.IsEffectivelyVisible && strip.Bounds.Width > 0);
            var button = piano.FindControl<Button>("ReferenceButton")!;
            Assert.True(button.IsEffectivelyVisible);
            log.WriteLine($"Narrow piano: toolbar={piano.FindControl<Border>("EditorToolbar")!.Bounds}, notes={model.Bounds}, ribbon={strip.Bounds}.");
            var splitter = piano.FindControl<PanelSplitter>("ExpPanelSplitter")!;
            var rows = (Grid)splitter.Parent!;
            Assert.Equal(splitter.PanelHeight, rows.RowDefinitions[5].ActualHeight, 1);
            Assert.InRange(splitter.MaxAllowed(), 100, 116);
            Assert.True(model.Bounds.Height >= 90 && model.Bounds.Width >= 300);
            var more = piano.FindControl<Button>("EditorNext")!;
            var tools = piano.FindControl<ScrollViewer>("EditorScroll")!;
            Assert.True(more.IsEffectivelyVisible && more.IsEnabled);
            Click(more);
            Layout();
            Assert.True(tools.Offset.X > 0);
            var inspector = piano.FindControl<Border>("NoteInspector")!;
            Assert.False(inspector.IsVisible);
            var show = piano.FindControl<Avalonia.Controls.Primitives.ToggleButton>("InspectorSwitch")!;
            bool original = model.ShowNoteParams;
            Click(show);
            Layout();
            Assert.True(inspector.IsVisible);
            Click(show);
            Layout();
            Assert.False(inspector.IsVisible);
            Assert.Equal(original, model.ShowNoteParams);
            window.Width = 300;
            window.Height = 200;
            Layout();
            Assert.True(model.Bounds.Width >= 145 && model.Bounds.Height >= 75, $"smallest: {model.Bounds}");
            window.Width = 510;
            window.Height = 360;
            Layout();
            Doc.ExecuteCmd(new LoadPartNotification(lead, project, lead.position));
            Layout();
            Assert.Equal("0 / 3", counter.Text);
            Assert.Equal(3, strip.Children.Count(c => c.IsVisible));
        } finally {
            window.Close();
        }
    }
}
