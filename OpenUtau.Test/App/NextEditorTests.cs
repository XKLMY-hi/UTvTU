using System;
using System.IO;
using System.Linq;
using Avalonia.VisualTree;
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

    [AvaloniaFact]
    public async Task PreviewHostUsesIndependentSavePromptAndStopsOnClose() {
        bool oldRecovery = doc.EnableUtvRecovery;
        var host = new NextEditorHost(null, true);
        var window = host.Window;
        window.Show();
        try {
            Assert.True(doc.EnableUtvRecovery);
            window.Close();
            Dispatcher.UIThread.RunJobs();
            var prompt = Assert.Single(window.OwnedWindows);
            Assert.IsType<Window>(prompt);
            Assert.Equal(3, prompt.GetVisualDescendants().OfType<Button>().Count(b => b.Parent is StackPanel));
            prompt.Close();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.True(window.IsVisible);
            Assert.Single(doc.Project.parts);
        } finally {
            foreach (var prompt in window.OwnedWindows.ToArray()) prompt.Close(Decision.Cancel);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            window.Close();
            Dispatcher.UIThread.RunJobs();
            foreach (var prompt in window.OwnedWindows.ToArray()) prompt.Close(Decision.No);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
        Assert.False(window.IsVisible);
        Assert.Equal(oldRecovery, doc.EnableUtvRecovery);
    }

    [AvaloniaFact]
    public void SeekAndStopUseProjectTempoWithoutWritingUndoHistory() {
        var session = new NextProjectSession();
        session.Load();
        int tick = session.BarStart(1);
        session.Seek(tick);
        Assert.Equal(tick, session.Position().Tick);
        Assert.Equal(1, session.Position().Bar);
        session.Stop();
        Assert.Equal(0, session.Position().Tick);
        Assert.False(session.Dirty);
    }

    [AvaloniaFact]
    public async Task TabsEditRealPartsAndShareMixerHistory() {
        var host = new NextEditorHost(null, false);
        var window = host.Window;
        window.Show();
        try {
            window.CreatePart!(0, 0);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(EditorPage.Piano, window.CurrentPage);
            var piano = Assert.IsType<OpenUtau.App.Controls.PianoRoll>(window.Workspace.Child);
            Assert.Same(Assert.Single(doc.Project.parts), piano.ViewModel.NotesViewModel.Part);
            Assert.NotNull(piano.ViewModel.PlaybackViewModel);
            window.Navigate!(EditorPage.Mixer, null);
            window.UpdateLayout();
            var mixer = Assert.IsType<OpenUtau.App.Controls.MixerControl>(window.Workspace.Child);
            mixer.ViewModel.AddTrack();
            window.Navigate(EditorPage.Arrangement, null);
            Assert.Equal(3, window.Headers.Children.Count);
            window.Navigate(EditorPage.Piano, 0);
            Assert.Same(piano, window.Workspace.Child);
            doc.Undo();
            doc.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(doc.Project.parts);
            Assert.Equal(EditorPage.Arrangement, window.CurrentPage);
        } finally {
            foreach (var prompt in window.OwnedWindows.ToArray()) prompt.Close(Decision.Cancel);
            window.Close();
            Dispatcher.UIThread.RunJobs();
            foreach (var prompt in window.OwnedWindows.ToArray()) prompt.Close(Decision.No);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
    }

    [AvaloniaFact]
    public async Task ToolsOpenInNextWindowsWithoutReplacingTheEditor() {
        var host = new NextEditorHost(null, false);
        var window = host.Window;
        window.Show();
        try {
            var pending = window.PickSinger!(0);
            Dispatcher.UIThread.RunJobs();
            var picker = Assert.IsType<NextToolWindow>(Assert.Single(window.OwnedWindows));
            Assert.IsType<OpenUtau.App.Controls.SingerPicker>(picker.Content);
            picker.Close();
            await pending;
            Assert.True(doc.ChangesSaved);
            foreach (var name in new[] { "render", "singers", "preferences" }) {
                host.OpenTool(name);
                Dispatcher.UIThread.RunJobs();
                var tool = Assert.IsAssignableFrom<NextToolWindow>(Assert.Single(window.OwnedWindows));
                Assert.Same(window, tool.Owner);
                Assert.NotNull(tool.Content);
                tool.Close();
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Assert.Empty(window.OwnedWindows);
                Assert.True(window.IsVisible);
            }
        } finally {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            window.Close();
        }
    }

    public void Dispose() {
        doc.ExecuteCmd(new LoadProjectNotification(before));
        doc.Recovered = recovered;
        dispatcher.Dispose();
    }
}
