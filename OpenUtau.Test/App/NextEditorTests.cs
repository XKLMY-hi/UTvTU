using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.App;
using OpenUtau.Core;
using OpenUtau.Test.TestSupport;
using UTvTU.Next.Editor;
using Xunit;

namespace OpenUtau.Test.App;

[Collection("WorkspaceSession")]
public class NextEditorTests : IDisposable {
    readonly DocManagerTestSetup.ScopedDispatcher dispatcher =
        DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
    readonly DocManager doc = DocManager.Inst;
    readonly OpenUtau.Core.Ustx.UProject before = DocManager.Inst.Project;
    readonly bool recovered = DocManager.Inst.Recovered;

    [AvaloniaFact]
    public void TrackHistorySurvivesRealUtvRoundTrip() {
        var session = new NextProjectSession();
        var dir = Directory.CreateTempSubdirectory("next-history-");
        try {
            session.Load();
            Assert.Single(session.Snapshot().Tracks);
            session.Execute(Edit.AddTrack);
            session.Execute(Edit.Mute, 1);
            Assert.True(session.Snapshot().Tracks[1].Mute);
            session.Execute(Edit.Undo);
            var file = Path.Combine(dir.FullName, "tracks.utv");
            Assert.True(session.Save(file, false, false));
            Assert.False(session.Dirty);
            session.Load();
            session.Load(new[] { file });
            Assert.Equal(2, session.Snapshot().Tracks.Count);
            Assert.False(session.Snapshot().Tracks[1].Mute);
            session.Execute(Edit.Redo);
            Assert.True(session.Snapshot().Tracks[1].Mute);
            session.Execute(Edit.Undo);
            session.Execute(Edit.Undo);
            Assert.Single(session.Snapshot().Tracks);
        } finally {
            session.Load();
            dir.Delete(true);
        }
    }

    [AvaloniaFact]
    public void DemoUsesStandaloneWindowAndCancelledCloseKeepsTheSession() {
        var session = new NextProjectSession();
        session.Load(demo: true);
        Assert.Single(session.Snapshot().Clips);
        Assert.True(session.BarStart(1) > 0);
        bool accept = false;
        int requests = 0;
        var window = new EditorWindow(session, action => {
            Assert.Equal(FileAction.Close, action);
            requests++;
            return Task.FromResult(accept);
        }, ThemeManager.GetString);
        try {
            window.Show();
            window.UpdateLayout();
            Assert.Equal(typeof(Window), window.GetType().BaseType);
            Assert.Equal(2, window.Headers.Children.Count);
            ((Button)window.Headers.Children[1]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(3, window.Headers.Children.Count);
            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Z,
                KeyModifiers = KeyModifiers.Control });
            Assert.Equal(2, window.Headers.Children.Count);
            window.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, requests);
            Assert.True(window.IsVisible);
        } finally {
            accept = true;
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
        Assert.False(window.IsVisible);
    }

    [AvaloniaFact]
    public void FailedLoadPreservesCurrentDocument() {
        var session = new NextProjectSession();
        session.Load(demo: true);
        var current = doc.Project;
        Assert.ThrowsAny<Exception>(() => session.Load(new[] { Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".utv") }));
        Assert.Same(current, doc.Project);
        Assert.Single(session.Snapshot().Clips);
    }

    public void Dispose() {
        doc.ExecuteCmd(new LoadProjectNotification(before));
        doc.Recovered = recovered;
        dispatcher.Dispose();
    }
}
