#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.App;

public sealed partial class StudioHomeTests {
    static UTrackSound PianoSource => UTrackSound.Instrument(BuiltinInstruments.Piano, "Studio Piano");

    [AvaloniaFact]
    public void PerformanceInspectorEditsAChordAsOneStepAndFollowsASourceChangeAndRestoredUndo() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var p = Doc.Project;
        var part = vm.StartInstrumentPart(PianoSource, 480, p.tracks[0], notes: [
            new() { Key = 48, Length = 720, Velocity = 74, Channel = 2 },
            new() { Key = 64, Length = 240, Velocity = 103, Channel = 7 },
        ])!;
        using var roll = new NotesViewModel();
        var inspector = new NotePropertiesControl { Width = 292 };
        using var view = (NotePropertiesViewModel)inspector.DataContext!;
        var window = new Window { Width = 292, Height = 520, Content = inspector };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        void Open(UVoicePart score, UProject project) {
            Doc.ExecuteCmd(new LoadPartNotification(score, project, score.position));
            roll.SelectNote(score.notes.First());
            roll.SelectNote(score.notes.Last(), false);
            Layout();
            Assert.True(roll.IsInstrument && view.IsInstrument);
            Assert.False(roll.PhonemesVisible);
            Assert.True(inspector.PlayingPanel.IsEffectivelyVisible);
            Assert.False(inspector.ExpressionGroup.IsEffectivelyVisible || inspector.PortamentoGroup.IsEffectivelyVisible ||
                inspector.VibratoGroup.IsEffectivelyVisible);
            Assert.True(view.MixedPlaying);
        }
        void Edit(string key, string value, Key submit = Key.Enter) {
            var box = inspector.PlayingPanel.GetVisualDescendants().OfType<TextBox>().Single(b => (string?)b.Tag == key);
            Assert.True(box.IsEffectivelyEnabled && box.IsEffectivelyVisible);
            Assert.True(box.Focus());
            box.Text = value;
            box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = submit });
            Layout();
            Assert.False(Doc.HasOpenUndoGroup);
        }
        try {
            window.Show();
            Open(part, p);
            var before = Doc.GetUtvCopyCounts();
            Edit("MidiVelocity", "0");
            Edit("MidiVelocity", "128");
            Edit("MidiChannel", "17");
            Edit("LengthTicks", "NaN");
            Edit("LengthTicks", "0");
            Edit("FadeOutTicks", "72", Key.Escape);
            Edit("FadeInTicks", "-20");
            Assert.Equal(before, Doc.GetUtvCopyCounts());
            Edit("MidiVelocity", "88");
            Assert.All(part.notes, n => Assert.Equal(88, n.Playing.Velocity));
            Assert.Equal(new[] { 2, 7 }, part.notes.OrderBy(n => n.tone).Select(n => n.Playing.Channel));
            Edit("MidiChannel", "6");
            Edit("FadeInTicks", "150");
            Edit("FadeOutTicks", "120");
            Edit("LengthTicks", "180");
            Assert.False(view.MixedPlaying);
            Assert.All(part.notes, n => Assert.Equal((6, 150, 120, 180),
                (n.Playing.Channel, n.Playing.FadeInTicks, n.Playing.FadeOutTicks, n.duration)));
            Assert.Equal((before.Item1 + 5, 0, 0), Doc.GetUtvCopyCounts());
            Doc.Undo();
            Assert.Equal(new[] { 720, 240 }, part.notes.OrderBy(n => n.tone).Select(n => n.duration));
            Assert.True(view.MixedPlaying);
            var stale = view.BeginInputEdit();
            Assert.True(TrackVoiceSelection.Select(p, p.tracks[0], null));
            Layout();
            Assert.False(roll.IsInstrument || view.IsInstrument || inspector.PlayingPanel.IsEffectivelyVisible);
            Assert.True(roll.HasSingingPart && inspector.PortamentoGroup.IsEffectivelyVisible);
            Assert.False(stale.ApplyParameter("MidiVelocity", 104));
            stale.Dispose();
            Assert.All(part.notes, n => Assert.Equal("a", n.lyric));
            Doc.Undo();
            Layout();
            Assert.True(view.IsInstrument);
            Assert.True(vm.SaveProject(Path.Combine(folder.FullName, "performance.utv")));
            vm.OpenProject([Path.Combine(folder.FullName, "performance.utv")]);
            var loaded = Assert.Single(Doc.Project.parts.OfType<UVoicePart>());
            Open(loaded, Doc.Project);
            Doc.Undo();
            Layout();
            Assert.Equal(0, view.FadeOutTicks);
            Assert.Equal(150, view.FadeInTicks);
            Assert.All(loaded.notes, n => Assert.Equal(0, n.Playing.FadeOutTicks));
            Doc.Redo();
            Layout();
            Assert.Equal(120, view.FadeOutTicks);
            Assert.False(Doc.HasOpenUndoGroup);
        } finally {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void InstrumentPencilAndInsertUseAnIndependentDefaultLyric() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var p = Doc.Project;
        var part = vm.StartInstrumentPart(PianoSource, 0, p.tracks[0])!;
        using var roll = new NotesViewModel();
        Doc.ExecuteCmd(new LoadPartNotification(part, p, 0));
        Assert.True(roll.IsInstrument);
        Doc.StartUndoGroup();
        var note = roll.MaybeAddNote(roll.TickToneToPoint(100, 60), false,
            cmd => { Doc.ExecuteCmd(cmd); return true; });
        Doc.EndUndoGroup();
        Assert.Same(note, Assert.Single(part.notes));
        roll.SelectNote(note!);
        roll.InsertNote();
        Assert.Equal(2, part.notes.Count);
        Assert.All(part.notes, n => {
            Assert.Equal("a", n.lyric);
            Assert.Equal(NotePerformance.Default, n.Performance);
        });
        Doc.Undo();
        Doc.Undo();
        Assert.Empty(part.notes);
    }

    [AvaloniaFact]
    public void SharedPianoRollSwitchesInPlaceWithAnEditablePolyphonicVelocityLane() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var p = Doc.Project;
        var part = vm.StartInstrumentPart(PianoSource, 0, p.tracks[0], notes: [
            new() { Key = 55, Tick = 240, Length = 360, Velocity = 74, Channel = 3 },
            new() { Key = 64, Tick = 240, Length = 240, Velocity = 105, Channel = 7 },
        ])!;
        Doc.SearchAllLegacyPlugins();
        using var piano = new PianoRoll(new PianoRollViewModel());
        piano.InitializePianoRollWindowAsync();
        var window = new Window { Width = 1160, Height = 690, Content = piano };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        var roll = piano.ViewModel.NotesViewModel;
        try {
            window.Show();
            Layout();
            piano.ViewModel.ToolIndex = 6;
            Doc.ExecuteCmd(new LoadPartNotification(part, p, 0));
            piano.AttachExpressions();
            piano.ExpPanel.IsCollapsed = false;
            Layout();
            var lane = piano.VelocityEditor;
            Assert.Equal(1, piano.ViewModel.ToolIndex);
            Assert.True(lane.IsEffectivelyVisible && lane.Bounds.Height >= 50, lane.Bounds.ToString());
            Assert.False(piano.ExpressionTools.IsEffectivelyVisible || piano.LyricRibbon.IsEffectivelyVisible ||
                piano.HarmonyButton.IsEffectivelyVisible || piano.EditorAction3.IsEffectivelyVisible);
            Assert.Equal("Studio Piano", piano.VoiceName.Text);
            Assert.True(piano.PianoGlyph.IsEffectivelyVisible);
            var handles = lane.Handles(roll).ToArray();
            Assert.Equal(2, handles.Length);
            Assert.Equal(new[] { 55, 64 }, handles.Select(h => h.Note.tone));
            Assert.True(handles[1].Center.X - handles[0].Center.X >= 6);
            Point At(int index, int velocity) => lane.TranslatePoint(new Point(handles[index].Center.X, lane.Y(velocity)), window)!.Value;
            var start = At(1, handles[1].Note.Playing.Velocity);
            var end = At(1, 40);
            var before = Doc.GetUtvCopyCounts();
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(At(1, 82), RawInputModifiers.LeftMouseButton);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            Layout();
            Assert.Equal(40, handles[1].Note.Playing.Velocity);
            Assert.Equal(74, handles[0].Note.Playing.Velocity);
            Assert.Equal((before.Item1 + 1, 0, 0), Doc.GetUtvCopyCounts());
            Assert.False(Doc.HasOpenUndoGroup);
            Doc.Undo();
            Layout();
            Assert.Equal(105, handles[1].Note.Playing.Velocity);
            roll.SelectAllNotes();
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(At(1, 55), RawInputModifiers.LeftMouseButton);
            window.MouseUp(At(1, 55), MouseButton.Left);
            Layout();
            Assert.All(part.notes, n => Assert.Equal(55, n.Playing.Velocity));
            Assert.Equal(2, roll.Selection.Count);
            Assert.True(TrackVoiceSelection.Select(p, p.tracks[0], null));
            Layout();
            Assert.Same(part, roll.Part);
            Assert.Equal(2, roll.Selection.Count);
            Assert.Equal(6, piano.ViewModel.ToolIndex);
            Assert.True(piano.SingerGlyph.IsEffectivelyVisible && piano.LyricRibbon.IsEffectivelyVisible &&
                piano.ExpressionTools.IsEffectivelyVisible && piano.EditorAction3.IsEffectivelyVisible);
            Assert.False(lane.IsEffectivelyVisible);
            Doc.Undo();
            Layout();
            Assert.Same(part, roll.Part);
            Assert.True(lane.IsEffectivelyVisible);
            Assert.Equal(2, lane.Handles(roll).Count());
        } finally { window.Close(); }
    }
}
