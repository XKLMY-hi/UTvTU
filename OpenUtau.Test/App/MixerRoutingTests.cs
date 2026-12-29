using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using OpenUtau.App.Controls;
using OpenUtau.App.Editing;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.App;

[Collection("WorkspaceSession")]
public class MixerRoutingTests {
    static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    static void Pump() => Dispatcher.UIThread.RunJobs();

    [AvaloniaTheory]
    [InlineData(480, 360)]
    [InlineData(910, 480)]
    [InlineData(1440, 810)]
    public void DockRoutesThroughRealStripsUndoAndReparentWithoutDuplicatingEdits(int width, int height) {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var previous = (doc.Project, doc.Recovered, doc.EnableUtvRecovery, doc.playPosTick);
        var window = new Window { Width = width, Height = height };
        var floating = new Window { Width = width, Height = height };
        MixerControl? mixer = null;
        try {
            doc.EnableUtvRecovery = false;
            var project = OpenUtau.Core.Format.Ustx.Create();
            var lead = project.tracks[0];
            var other = new UTrack { TrackNo = 1, TrackName = new string('音', 120) };
            project.tracks.Add(other);
            doc.ExecuteCmd(new LoadProjectNotification(project));
            window.Content = mixer = new MixerControl();
            window.Show();
            Pump();
            Assert.Equal(2, mixer.TrackStripsPanel.Children.Count);
            var strip = (MixerTrackStrip)mixer.TrackStripsPanel.Children[0];
            Click(strip.RouteButton);
            Pump();
            Assert.True(mixer.RouteHost.IsVisible);
            Assert.False(mixer.RackHost.IsVisible);
            Assert.InRange(mixer.RouteHost.Bounds.Width, 300, width);
            var panel = mixer.RoutingPanel;
            panel.AddBus(MixBusKind.Group);
            Pump();
            var group = Assert.Single(project.MixBuses.Buses);
            Assert.Equal(group.Id, lead.Routing.Group);
            Assert.Null(other.Routing.Group);
            Assert.Equal(2, panel.Feeds.Children.Count);
            Assert.Equal(group.Id, panel.ActiveBus);
            var member = (MixerFeedRow)panel.Feeds.Children[1];
            member.Connected.IsChecked = true;
            Click(member.Connected);
            Pump();
            Assert.Equal(group.Id, other.Routing.Group);
            Assert.Contains(group.Name, strip.RouteLabel.Text);
            var groupStrip = Assert.Single(mixer.TrackStripsPanel.Children.OfType<MixerBusStrip>());
            Assert.Equal(strip.Bounds.Width, groupStrip.Bounds.Width);
            Assert.Equal(strip.FaderBox.Bounds.Height, groupStrip.FaderBox.Bounds.Height);
            Click(groupStrip.Mute);
            Pump();
            Assert.True(project.MixBuses.Find(group.Id)!.Muted);
            doc.Undo();
            Pump();
            Assert.False(project.MixBuses.Find(group.Id)!.Muted);
            mixer.ShowRouting(lead);
            panel.AddBus(MixBusKind.Delay);
            Pump();
            var echo = project.MixBuses.Buses[1];
            Assert.Equal(-12, lead.Routing.Level(echo.Id));
            Assert.Null(other.Routing.Level(echo.Id));
            var row = (MixerFeedRow)panel.Feeds.Children[0];
            Assert.True(row.Level.IsEnabled);
            Assert.InRange(row.Level.Bounds.Width, 100, 336);
            int prior = doc.GetUtvCopyCounts().Item1;
            row.Begin();
            for (int i = 1; i <= 32; ++i) row.Level.Value = -12 - i * .5;
            Assert.Equal(-12, lead.Routing.Level(echo.Id));
            row.Finish();
            Pump();
            Assert.Equal(prior + 1, doc.GetUtvCopyCounts().Item1);
            Assert.Equal(-28, lead.Routing.Level(echo.Id));
            doc.Undo();
            Pump();
            Assert.Equal(-12, lead.Routing.Level(echo.Id));
            doc.Redo();
            Pump();
            Assert.Equal(-28, row.Level.Value);
            Assert.Equal(4, mixer.TrackStripsPanel.Children.Count);
            window.Content = null;
            floating.Content = mixer;
            floating.Show();
            Pump();
            Assert.True(mixer.LevelTimerRunning);
            prior = doc.GetUtvCopyCounts().Item1;
            panel.Time.Value = 400;
            Pump();
            Assert.Equal(prior + 1, doc.GetUtvCopyCounts().Item1);
            Assert.Equal(400, project.MixBuses.Find(echo.Id)!.DelayMs);
            Click(panel.Remove);
            Pump();
            Assert.Null(lead.Routing.Level(echo.Id));
            Assert.Equal(3, mixer.TrackStripsPanel.Children.Count);
            doc.Undo();
            Pump();
            Assert.Equal(-28, lead.Routing.Level(echo.Id));
            Click(panel.Close);
            Assert.False(mixer.RouteHost.IsVisible);
            var stale = new MixerRoutingEditor(project);
            doc.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Format.Ustx.Create()));
            Pump();
            Assert.Null(stale.Add(MixBusKind.Group, lead));
            Assert.False(stale.Send(lead, echo.Id, -2));
            Assert.Empty(doc.Project.MixBuses.Buses);
            Assert.Empty(mixer.TrackStripsPanel.Children.OfType<MixerBusStrip>());
            Assert.Equal((0, 0, 0), doc.GetUtvCopyCounts());
        } finally {
            mixer?.Shutdown();
            floating.Close();
            window.Close();
            doc.ExecuteCmd(new LoadProjectNotification(previous.Project));
            doc.ExecuteCmd(new SetPlayPosTickNotification(previous.playPosTick));
            doc.EnableUtvRecovery = previous.EnableUtvRecovery;
            doc.Recovered = previous.Recovered;
        }
    }
}
