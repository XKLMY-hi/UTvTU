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

    [AvaloniaFact]
    public void OpenMixerPublishesOneTrackListAndKeepsUnchangedChannels() {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var previous = (doc.Project, doc.Recovered, doc.EnableUtvRecovery, doc.playPosTick);
        MixerControl mixer = null;
        try {
            doc.EnableUtvRecovery = false;
            doc.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Format.Ustx.Create()));
            // A mixer can stay alive offscreen while the arranger opens another project.
            mixer = new MixerControl();
            var project = OpenUtau.Core.Format.Ustx.Create();
            while (project.tracks.Count < 80)
                project.tracks.Add(new UTrack(project) { TrackNo = project.tracks.Count });
            var strips = mixer.TrackStripsPanel.Children;
            int lists = 0, created = 0;
            mixer.ViewModel.Tracks.CollectionChanged += (_, _) => ++lists;
            strips.CollectionChanged += (_, e) => created += e.NewItems?.OfType<MixerTrackStrip>().Count() ?? 0;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            doc.ExecuteCmd(new LoadProjectNotification(project));
            Pump();
            TestContext.Current.TestOutputHelper!.WriteLine(
                $"Mixer load 80 tracks: {timer.Elapsed.TotalMilliseconds:F1} ms, lists={lists}, strips={created}");
            Assert.Equal(1, lists);
            Assert.Equal(80, created);
            Assert.Equal(80, strips.Count);
            var lead = project.tracks[2];
            var chosen = Assert.IsType<MixerTrackStrip>(strips[2]);
            var other = strips[0];
            mixer.ViewModel.SelectTrack(lead);

            void Edit(UCommand cmd) {
                doc.StartUndoGroup();
                doc.ExecuteCmd(cmd);
                doc.EndUndoGroup();
                Pump();
            }

            Edit(new RenameTrackCommand(project, lead, "副歌"));
            Assert.Same(chosen, strips[2]);
            Assert.Equal("副歌", chosen.TrackNameLabel.Text);
            Assert.Equal(1, lists);
            Edit(new MoveTrackCommand(project, lead, true));
            Assert.Same(chosen, strips[1]);
            Assert.Equal("02", chosen.ChannelNumber.Text);
            Assert.Same(other, strips[0]);
            Assert.True(chosen.IsSelected);
            Assert.Same(lead, mixer.ViewModel.SelectedTrack);
            var track = new UTrack(project) { TrackNo = 0 };
            Edit(new AddTrackCommand(project, track));
            Assert.Equal(81, strips.Count);
            Assert.Same(chosen, strips[2]);
            Assert.Same(other, strips[1]);
            doc.Undo();
            Pump();
            Assert.Equal(80, strips.Count);
            Assert.Same(chosen, strips[1]);
            Edit(new RemoveTrackCommand(project, lead));
            Assert.NotSame(lead, mixer.ViewModel.SelectedTrack);
            Assert.DoesNotContain(chosen, strips);
            Assert.Same(other, strips[0]);
            doc.Undo();
            Pump();
            Assert.Equal(project.tracks, strips.OfType<MixerTrackStrip>().Select(x => x.Track).ToList());
        } finally {
            mixer?.Shutdown();
            doc.ExecuteCmd(new LoadProjectNotification(previous.Project));
            doc.ExecuteCmd(new SetPlayPosTickNotification(previous.playPosTick));
            doc.EnableUtvRecovery = previous.EnableUtvRecovery;
            doc.Recovered = previous.Recovered;
        }
    }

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
