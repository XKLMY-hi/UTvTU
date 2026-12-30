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
    [AvaloniaFact]
    public void InlineDrumGridSendsOneStrokeToTheSharedScoreAndPreservesOtherVoicesAndHistory() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var project = Doc.Project;
        var track = project.tracks.Single();
        var part = vm.StartInstrumentPart(UTrackSound.Instrument(BuiltinInstruments.Drums, "Kit"), 0, track,
            notes: [
                new() { Key = 60, Tick = 1, Length = 480, Velocity = 51, Channel = 3 },
                new() { Key = 36, Tick = 120, Length = 72, Velocity = 70, Channel = 1 }
            ])!;
        var untouched = part.notes.First();
        var original = part.notes.Last();
        Doc.StartUndoGroup();
        Doc.ExecuteCmd(new ChangeNoteLyricCommand(part, original, "鼓"));
        Doc.ExecuteCmd(new SetNotePerformanceCommand(part, [original], p => p with { FadeOutTicks = 12 }));
        Doc.EndUndoGroup();
        Doc.SearchAllLegacyPlugins();
        using var piano = new PianoRoll(new PianoRollViewModel());
        piano.InitializePianoRollWindowAsync();
        var window = new Window { Width = 1240, Height = 720, Content = piano };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        try {
            window.Show();
            Layout();
            Doc.ExecuteCmd(new LoadPartNotification(part, project, 0));
            var roll = piano.ViewModel.NotesViewModel;
            roll.PlayTone = false;
            Layout();
            piano.OpenSteps(null, new RoutedEventArgs());
            Layout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Layout();
            var grid = piano.StepGrid;
            Assert.True(grid.IsEffectivelyVisible);
            Assert.True(grid.Bounds.Width > 460 && grid.Bounds.Height >= 150, grid.Bounds.ToString());
            Assert.Equal(70, grid.Pattern[0, 1]!.Velocity);
            Point At(int col, int row) => grid.TranslatePoint(new Point(
                94 + (col + .5) * (grid.Bounds.Width - 94) / 16, 22 + (row + .5) * (grid.Bounds.Height - 22) / 9), window)!.Value;

            int count = Doc.GetUtvCopyCounts().Item1;
            var start = At(2, 1);
            var end = At(4, 1);
            Assert.Same(grid, window.InputHitTest(start));
            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            Assert.Equal(2, part.notes.Count);
            window.MouseUp(end, MouseButton.Left);
            Layout();
            Assert.Equal(5, part.notes.Count);
            Assert.Equal((count + 1, 0, 0), Doc.GetUtvCopyCounts());
            var hits = part.notes.Where(n => n.tone == 38).ToArray();
            Assert.Equal(new[] { 240, 360, 480 }, hits.Select(n => n.position));
            Assert.All(hits, n => Assert.Equal(("a", 10), (n.lyric, n.Playing.Channel)));
            Doc.Undo();
            Layout();
            Assert.Null(grid.Pattern[1, 2]);
            Assert.Equal(2, part.notes.Count);
            Doc.Redo();
            Layout();
            Assert.NotNull(grid.Pattern[1, 2]);
            piano.StepSwing.SelectedIndex = 2;
            Layout();
            Assert.Equal(139, original.position);
            Assert.Equal(1, original.Playing.Channel);
            Assert.Same(untouched, part.notes.First());
            Assert.Equal((1, 60, 51, 3), (untouched.position, untouched.tone, untouched.Playing.Velocity, untouched.Playing.Channel));
            Click(piano.CopySteps);
            Layout();
            Assert.Equal(1, grid.Pattern.Page);
            Assert.Equal(9, part.notes.Count);
            var repeated = part.notes.Single(n => n.tone == 36 && n.position > 1920);
            Assert.Equal(("鼓", 2059, 1, 12), (repeated.lyric, repeated.position, repeated.Playing.Channel, repeated.Playing.FadeOutTicks));
            Assert.Single(part.notes.Where(n => n.tone == 60));
            Click(piano.ReturnToKeys);
            Layout();
            Assert.False(grid.IsEffectivelyVisible);
            Assert.Same(part, roll.Part);
            var path = Path.Combine(folder.FullName, "beat.utv");
            Assert.True(vm.SaveProject(path));
            vm.OpenProject([path]);
            var reopened = Assert.IsType<UVoicePart>(Assert.Single(Doc.Project.parts));
            Assert.Equal(9, reopened.notes.Count);
            Doc.Undo();
            Assert.Equal(5, reopened.notes.Count);
            Doc.Undo();
            Assert.Equal(120, reopened.notes.Single(n => n.tone == 36).position);
            Doc.Undo();
            Assert.Equal(2, reopened.notes.Count);
            Assert.Equal("鼓", reopened.notes.Last().lyric);
        } finally { window.Close(); }
    }

    [AvaloniaFact]
    public void ExternalDrumsOnlyEditChannelTenAndStaleGridCannotWriteThroughAnotherEdit() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var project = Doc.Project;
        var part = vm.StartInstrumentPart(PianoSource, 0, project.tracks.Single(), notes: [
            new() { Tick = 0, Length = 120, Channel = 1, Velocity = 51, Key = 36 },
            new() { Tick = 0, Length =  60, Channel = 10, Velocity = 72, Key = 36 }
        ])!;
        using var roll = new NotesViewModel();
        Doc.ExecuteCmd(new LoadPartNotification(part, project, 0));
        var grid = new DrumScore(InstrumentEditTarget.Capture(roll)!, 0);
        Assert.Equal(72, grid.Pattern[0, 0]!.Velocity);
        grid.Pattern.Set(0, 0, 110);
        Assert.True(grid.Commit());
        Assert.Equal(51, part.notes.Single(n => n.Playing.Channel == 1).Playing.Velocity);
        Assert.Equal(110, part.notes.Single(n => n.Playing.Channel == 10).Playing.Velocity);
        grid.Pattern.Set(0, 0, 0);
        Assert.False(grid.Commit());
        Assert.Equal(2, part.notes.Count);
        grid = new DrumScore(InstrumentEditTarget.Capture(roll)!, 0);
        grid.Pattern.Set(0, 0, 0);
        Assert.True(grid.Commit());
        Assert.Equal(1, Assert.Single(part.notes).Playing.Channel);
        Doc.Undo();
        Assert.Equal(2, part.notes.Count);
    }
}
