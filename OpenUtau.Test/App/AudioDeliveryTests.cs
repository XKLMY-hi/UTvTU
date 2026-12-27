using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App;
using OpenUtau.App.Controls;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.App {
    [Collection("WorkspaceSession")]
    public sealed class AudioDeliveryTests : IDisposable {
        readonly DocManagerTestSetup.ScopedDispatcher dispatcher = DocManagerTestSetup.EnterScopedDispatcher();
        readonly UProject previous = DocManager.Inst.Project;
        readonly string root = Directory.CreateTempSubdirectory("utv-export-").FullName;
        readonly UProject project;

        public AudioDeliveryTests() {
            project = new UProject { FilePath = Path.Combine(root, "live.utv") };
            project.tracks[0].TrackName = "A";
            project.tracks.Add(new UTrack("B"));
            project.parts.Add(new UVoicePart { trackNo = 0, duration = 480 });
            project.parts.Add(new UVoicePart { trackNo = 1, duration = 480 });
            SetProject(project);
        }

        static void SetProject(UProject value) =>
            typeof(DocManager).GetProperty(nameof(DocManager.Project))!.SetValue(DocManager.Inst, value);

        sealed class Host : WindowEx, IWorkspaceToolHost {
            readonly ContentControl content = new();
            public readonly WorkspaceDialogHost Dialogs = new();
            public Host() {
                Width = 1000;
                Height = 720;
                Content = new Grid { Children = { content, Dialogs } };
            }
            public void PresentTool(WorkspaceToolView tool) {
                if (tool is RenderWindow) content.Content = tool;
                else Dialogs.Push(tool);
            }
        }

        [AvaloniaTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ExistingStemNeedsApprovalAndRevalidatesSourcesAfterConfirmation(bool accept) {
            string existing = Path.Combine(root, "mix_02_B.wav");
            File.WriteAllText(existing, "keep");
            var host = new Host();
            var render = new RenderWindow();
            try {
                host.Show();
                render.Show(host);
                render.FindControl<TextBox>("OutputPathBox")!.Text = Path.Combine(root, "mix.wav");
                render.FindControl<RadioButton>("RadioPerTrack")!.IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                render.OnStartRender(null, new());
                Dispatcher.UIThread.RunJobs();
                host.UpdateLayout();
                Assert.True(host.Dialogs.HasDialogs);
                Assert.False(render.IsRendering);
                Assert.False(render.FindControl<Button>("StartBtn")!.IsEnabled);
                if (accept) {
                    project.parts.Add(new UWavePart { FilePath = existing });
                    host.Dialogs.GetVisualDescendants().OfType<Button>()
                        .Single(b => b.Classes.Contains("dialogAction") && b.Classes.Contains("primary"))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                } else {
                    host.Dialogs.CloseTop();
                }
                var inputs = render.FindControl<StackPanel>("InputPanel")!;
                for (int i = 0; i < 100 && !inputs.IsEnabled; i++) {
                    await Task.Delay(10);
                    Dispatcher.UIThread.RunJobs();
                }
                Assert.True(inputs.IsEnabled);
                Assert.Equal(!accept, render.FindControl<Button>("StartBtn")!.IsEnabled);
                Assert.False(render.IsRendering);
                Assert.Equal("keep", File.ReadAllText(existing));
                Assert.Equal(existing, Assert.Single(Directory.GetFiles(root)));
            } finally { render.Close(); host.Close(); }
        }

        [AvaloniaTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void NeitherMixNorGeneratedStemCanOverwriteMutedSources(bool stems) {
            string mediaName = stems ? "delivery_02_B.wav" : "delivery.wav";
            string source = Path.Combine(root, mediaName);
            File.WriteAllText(source, "source");
            project.tracks.Add(new UTrack("Muted") { Muted = true });
            project.parts.Add(new UWavePart {
                relativePath = Path.Combine(".", mediaName), trackNo = 2, instrument = new UInstrumentClip()
            });
            var render = new RenderWindow();
            try {
                render.Show();
                if (stems) render.FindControl<RadioButton>("RadioPerTrack")!.IsChecked = true;
                var input = render.FindControl<TextBox>("OutputPathBox")!;
                input.Text = Path.Combine(root, "DELIVERY.wav");
                Dispatcher.UIThread.RunJobs();
                Assert.False(render.FindControl<Button>("StartBtn")!.IsEnabled);
                Assert.Equal(ThemeManager.GetString("render.validation.source"),
                    render.FindControl<TextBlock>("ValidationText")!.Text);
                Assert.False(render.FindControl<StackPanel>("JobProgress")!.IsVisible);
                Assert.False(render.FindControl<ScrollViewer>("OutputFilesHost")!.IsVisible);
                render.OnStartRender(null, new());
                Assert.False(render.IsRendering);
                Assert.Equal("source", File.ReadAllText(source));

                input.Text = Path.Combine(root, "new.wav");
                Dispatcher.UIThread.RunJobs();
                Assert.True(render.FindControl<Button>("StartBtn")!.IsEnabled);
                Assert.False(render.FindControl<TextBlock>("ValidationText")!.IsVisible);
                Assert.Equal(stems, render.FindControl<TextBlock>("StemPrefixHint")!.IsVisible);
                var files = render.FindControl<SelectableTextBlock>("OutputFiles")!.Text;
                Assert.Equal(stems ? Path.Combine(root, "new_01_A.wav") + Environment.NewLine +
                    Path.Combine(root, "new_02_B.wav") : input.Text, files);
            } finally { render.Close(); }
        }

        [AvaloniaFact]
        public void PrefixIsNotItselfAStemAndAStaleMixDestinationIsNotReused() {
            string prefix = Path.Combine(root, "track.wav");
            project.parts.Add(new UWavePart { FilePath = prefix, trackNo = 0 });
            var render = new RenderWindow { Width = 620, Height = 412 };
            try {
                render.Show();
                render.FindControl<TextBox>("OutputPathBox")!.Text = prefix;
                Dispatcher.UIThread.RunJobs();
                var start = render.FindControl<Button>("StartBtn")!;
                Assert.False(start.IsEnabled);
                var help = render.FindControl<Expander>("DeliveryHelp")!;
                Assert.False(help.IsExpanded);
                help.IsExpanded = true;
                render.FindControl<RadioButton>("RadioPerTrack")!.IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                render.WindowHost.UpdateLayout();
                Assert.True(start.IsEnabled);
                Assert.True(start.Bounds.Height > 0);
                Assert.True(render.FindControl<ScrollViewer>("ExportScroll")!.Bounds.Height > 0);
                Assert.Contains("track_01_A.wav", render.FindControl<SelectableTextBlock>("OutputFiles")!.Text);
                render.FindControl<RadioButton>("RadioMixdown")!.IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                Assert.False(start.IsEnabled);
            } finally { render.Close(); }
        }

        public void Dispose() {
            SetProject(previous);
            dispatcher.Dispose();
            Directory.Delete(root, true);
        }
    }
}
