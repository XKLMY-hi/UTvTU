using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.App;

[Collection("WorkspaceSession")]
public class AutomationLaneTests {
    [AvaloniaFact]
    public void DragPublishesOnceCancelsSafelyAndNeverOverwritesANeighbour() {
        var lane = new AutomationLane { TickOffset = 479.5, TickWidth = .25, Snap = t => (int)Math.Round(t / 120d) * 120 };
        var track = new UTrack();
        int edits = 0;
        lane.Committed += (target, points) => {
            Assert.Same(track, target);
            new SetTrackAutomationCommand(target, points).Execute();
            edits++;
        };
        lane.Measure(new(720, 120));
        lane.Arrange(new Rect(0, 0, 720, 120));
        lane.ShowLane(track, AutomationParameter.Volume);
        Assert.Equal(.125, lane.X(480));
        Point At(int tick, double value) => new(lane.X(tick), lane.Y(value));
        lane.Begin(At(690, -15), false);
        for (int i = 720; i <= 960; i++) lane.Drag(At(i, -12), false);
        Assert.Empty(track.Automation.Volume);
        lane.End();
        Assert.Equal(new AutomationPoint(960, -12), Assert.Single(track.Automation.Volume));
        Assert.Equal(1, edits);
        lane.Begin(At(960, -12), false);
        lane.Drag(At(2000, 6), false);
        lane.Cancel();
        lane.End();
        Assert.Equal(1, edits);
        lane.Begin(At(1572, 0), true);
        lane.End();
        Assert.Equal(1572, lane.Selected?.Tick);
        lane.Begin(At(1572, 0), false);
        lane.Drag(At(1572, 6), false);
        lane.End();
        Assert.Equal(new AutomationPoint(1572, 6), lane.Selected);
        Assert.False(lane.ReplaceSelected(960, -3));
        Assert.False(lane.ReplaceSelected(1500, double.NaN));
        Assert.True(lane.ReplaceSelected(1440, 1.2));
        lane.Begin(At(1440, 1.2), false);
        lane.Drag(At(600, 3), false);
        lane.End();
        Assert.Equal(961, lane.Selected?.Tick);
        lane.DeleteSelected();
        Assert.Single(track.Automation.Volume);
        lane.ShowLane(track, AutomationParameter.Pan);
        lane.Begin(At(721, -80), true);
        lane.End();
        lane.Begin(At(721, -80), true);
        // A concurrent undo/replace invalidates this gesture.
        new SetTrackAutomationCommand(track, track.Automation.With(AutomationParameter.Pan, [new(0, 24)])).Execute();
        lane.End();
        Assert.Equal(new AutomationPoint(0, 24), Assert.Single(track.Automation.Pan));
        lane.ClearLane();
        Assert.Empty(track.Automation.Pan);
        Assert.Single(track.Automation.Volume);
        Assert.True(MainWindow.ShouldYieldShortcutToFocus(lane, Key.Delete, KeyModifiers.None));
        Assert.False(MainWindow.ShouldYieldShortcutToFocus(lane, Key.Space, KeyModifiers.None));
        Assert.False(MainWindow.ShouldYieldShortcutToFocus(lane, Key.Z, KeyModifiers.Control));
    }

    [AvaloniaTheory]
    [InlineData(320, 0, 220)]
    [InlineData(524, 178, 328)]
    [InlineData(1210, 261, 640)]
    public void ActualPanelFollowsRulerAndClosesWhenTheTrackDisappears(int width, int inset, int available) {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var before = (doc.Project, doc.Recovered, doc.EnableUtvRecovery, doc.playPosTick);
        var win = new Window { Width = width, Height = 240 };
        try {
            doc.EnableUtvRecovery = false;
            var project = OpenUtau.Core.Format.Ustx.Create();
            var track = project.tracks[0];
            track.TrackName = new string('长', 200);
            doc.ExecuteCmd(new LoadProjectNotification(project));
            using var vm = new TracksViewModel { TickOffset = 59.5, TickWidth = .125 };
            var panel = new AutomationPanel { DataContext = vm };
            var lane = panel.FindControl<AutomationLane>("Lane")!;
            win.Content = panel;
            win.Show();
            panel.Align(inset, available);
            panel.Edit(track, AutomationParameter.Volume);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(inset, lane.TranslatePoint(default, panel)!.Value.X, 3);
            Assert.InRange(lane.Bounds.Width, width - inset - 10d, width - inset);
            Assert.True(lane.Bounds.Height >= 54);
            Assert.InRange(panel.FindControl<Button>("Channel")!.Bounds.Width, 25, width);
            Assert.Equal((480 - 59.5) / 8, lane.X(480));
            vm.TickOffset = 73.75;
            vm.TickWidth = .25;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((480 - 73.75) / 4, lane.X(480));
            lane.Begin(new(lane.X(480), lane.Y(-6)), true);
            lane.Drag(new(lane.X(1100), lane.Y(-9)), true);
            lane.End();
            Assert.Equal(1100, Assert.Single(track.Automation.Volume).Tick);
            Assert.Equal((1, 0, 0), doc.GetUtvCopyCounts());
            doc.Undo();
            Assert.True(track.Automation.IsEmpty);
            doc.Redo();
            Assert.Single(track.Automation.Volume);
            panel.Edit(track, AutomationParameter.Pan);
            lane.Begin(new(lane.X(480), lane.Y(75)), false);
            var cmd = new RemoveTrackCommand(project, track);
            cmd.Execute();
            panel.Refresh(cmd);
            Assert.False(lane.Editing);
            Assert.False(panel.IsVisible);
            Assert.Null(panel.Track);
            cmd.Unexecute();
            Assert.Empty(track.Automation.Pan);
        } finally {
            win.Close();
            doc.ExecuteCmd(new LoadProjectNotification(before.Project));
            doc.ExecuteCmd(new SetPlayPosTickNotification(before.playPosTick));
            doc.EnableUtvRecovery = before.EnableUtvRecovery;
            doc.Recovered = before.Recovered;
        }
    }
}
