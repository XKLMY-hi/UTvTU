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
}
