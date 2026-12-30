using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia;
using Avalonia.Threading;
using OpenUtau.App;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Export;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.App {
    [Collection("WorkspaceSession")]
    public sealed class RenderWindowWorkflowTests : IDisposable {
        readonly DocManagerTestSetup.ScopedDispatcher dispatcher = DocManagerTestSetup.EnterScopedDispatcher();
        readonly UProject previous = DocManager.Inst.Project;
        readonly string previousPath = PathManager.Inst.DataPath;
        readonly string directory = Path.Combine(Path.GetTempPath(), "utvtu-render-ui-" + Guid.NewGuid().ToString("N"));
        public RenderWindowWorkflowTests() {
            Directory.CreateDirectory(directory);
            typeof(PathManager).GetProperty(nameof(PathManager.DataPath))!.SetValue(PathManager.Inst, directory);
            var project = new UProject();
            var part = new UWavePart { trackNo = 0, channels = 2, sampleRate = 44100 };
            typeof(UWavePart).GetProperty(nameof(UWavePart.Samples))!.SetValue(part, Enumerable.Repeat(.25f, 8820).ToArray());
            typeof(UWavePart).GetField("duration", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(part, 96);
            project.parts.Add(part);
            typeof(DocManager).GetProperty(nameof(DocManager.Project))!.SetValue(DocManager.Inst, project);
        }
        [AvaloniaFact]
        public void DiscoveryOnlyBlocksExportsWhichNeedAnUnresolvedEffect() {
            var track = DocManager.Inst.Project.tracks[0];
            track.TrackName = "Test Keys";
            var slot = new OpenUtau.Core.Vst.VstPluginSlot(0) { PluginUid = "missing:reverb" };
            track.VstSlots.Add(slot);
            var render = new RenderWindow();
            try {
                render.Show();
                var vst = Field<CheckBox>(render, "ChkVst");
                var start = Field<Button>(render, "StartBtn");
                var warning = Field<TextBlock>(render, "ValidationText");
                vst.IsChecked = true;
                render.CheckPluginAvailability(true);
                Assert.False(start.IsEnabled);
                Assert.Equal(string.Format(ThemeManager.GetString("render.validation.vstChecking"), track.TrackName), warning.Text);
                vst.IsChecked = false;
                Assert.True(start.IsEnabled);
                vst.IsChecked = true;
                render.CheckPluginAvailability(false);
                Assert.False(start.IsEnabled);
                Assert.Equal(string.Format(ThemeManager.GetString("render.validation.vstMissing"), track.TrackName), warning.Text);
                slot.Bypassed = true;
                render.CheckPluginAvailability(false);
                Assert.True(start.IsEnabled);
                Assert.Equal("missing:reverb", slot.PluginUid);
            } finally { render.Close(); }
        }

        [AvaloniaFact]
        public void ExportOptionsAndJobReflowWithoutLosingInput() {
            var render = new RenderWindow();
            var pages = new ToolWorkspaceView();
            pages.SetContent("render", render);
            pages.ShowPage("render");
            var host = new Window { Width = 1100, Height = 720, Content = pages };
            try {
                host.Show();
                var input = Field<TextBox>(render, "TailSecondsBox");
                input.Text = "2";
                var job = Field<StackPanel>(render, "JobColumn");
                foreach (int width in new[] { 1100, 670, 1100 }) {
                    host.Width = width;
                    Dispatcher.UIThread.RunJobs();
                    host.UpdateLayout();
                    Assert.Equal(width == 670 ? 1 : 0, Grid.GetRow(job));
                    if (width == 1100) Assert.Equal(340, Field<Border>(render, "DestinationCard").Bounds.Width);
                    Assert.Equal("2", input.Text);
                }
            } finally {
                pages.ReleaseContents();
                render.Close();
                host.Close();
            }
        }

        static T Field<T>(RenderWindow window, string name) where T : Control => window.FindControl<T>(name)!;
        static ExportDeliveryPlan Plan(RenderWindow window) {
            object?[] arguments = { null, null };
            var valid = typeof(RenderWindow).GetMethod("TryPlan", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, arguments);
            Assert.True(Assert.IsType<bool>(valid));
            return Assert.IsType<ExportDeliveryPlan>(arguments[0]);
        }
        [AvaloniaFact]
        public void MissingInstrumentIsRequiredEvenWithInsertsOffButOnlyForItsSelectedTrack() {
            var project = DocManager.Inst.Project;
            var track = new UTrack(project) { TrackNo = 1, TrackName = "Bells",
                Sound = UTrackSound.Instrument("test:missing-bell", "Bell synth") };
            project.tracks.Add(track);
            var score = new UVoicePart { trackNo = 1, position = 0, Duration = 960 };
            score.notes.Add(project.CreateNote(60, 0, 120));
            project.parts.Add(score);
            var render = new RenderWindow();
            try {
                render.Show();
                Dispatcher.UIThread.RunJobs();
                var mode = Field<ComboBox>(render, "ProcessingModeCombo");
                var check = Field<StackPanel>(render, "TrackCheckPanel").Children.OfType<CheckBox>().Last();
                var start = Field<Button>(render, "StartBtn");
                var hint = Field<TextBlock>(render, "ValidationText");
                Field<CheckBox>(render, "ChkVst").IsChecked = false;
                render.CheckPluginAvailability(true);
                Assert.False(start.IsEnabled);
                Assert.Contains("Bell synth", hint.Text);
                Assert.Equal(1, mode.SelectedIndex);
                render.CheckPluginAvailability(false);
                Assert.False(start.IsEnabled);
                Assert.Equal(string.Format(ThemeManager.GetString("render.validation.instrumentMissing"),
                    track.TrackName, track.Sound.Name), hint.Text);
                check.IsChecked = false;
                Assert.True(start.IsEnabled);
                Assert.Equal(ExportProcessingMode.Offline, Plan(render).Audio.ProcessingMode);
                check.IsChecked = true;
                Assert.Equal(1, mode.SelectedIndex);
                track.Sound = UTrackSound.Sample;
                render.CheckPluginAvailability(false);
                Assert.True(start.IsEnabled);
                Assert.Equal(ExportProcessingMode.Offline, Plan(render).Audio.ProcessingMode);
            } finally { render.Close(); }
        }

        [AvaloniaFact]
        public void SharedVstDefaultsToRealTimeAndRespectsAnExplicitOfflineSelection() {
            using var plugin = new OpenUtau.Test.Core.Vst.LocalSynth();
            var project = DocManager.Inst.Project;
            var track = project.tracks[0];
            var score = new UVoicePart { trackNo = 0, Duration = 960 };
            project.parts.Add(score);
            var sound = UTrackSound.Instrument(plugin.Entry.Uid, plugin.Entry.Name);
            track.Sound = sound;
            var render = new RenderWindow();
            try {
                render.Show();
                Dispatcher.UIThread.RunJobs();
                var mode = Field<ComboBox>(render, "ProcessingModeCombo");
                Assert.Equal(0, mode.SelectedIndex); // an empty assignment cannot require the plug-in
                score.notes.Add(project.CreateNote(61, 0, 120));
                render.CheckPluginAvailability(false);
                var plan = Plan(render);
                Assert.Equal(ExportProcessingMode.Realtime, plan.Audio.ProcessingMode);
                Assert.False(plan.NeedsDevice(plan.Audio));
                Assert.Equal(ThemeManager.GetString("render.processing.instrument"),
                    Field<TextBlock>(render, "ProcessingHint").Text);
                mode.SelectedIndex = 0;
                Field<RadioButton>(render, "RadioPerTrack").IsChecked = true;
                render.CheckPluginAvailability(false);
                Assert.Equal(ExportProcessingMode.Offline, Plan(render).Audio.ProcessingMode);
            } finally { render.Close(); }
        }

        [AvaloniaFact]
        public void ProcessingDefaultsToOfflineAndManualChoiceUpdatesThePlanAndSummary() {
            var window = new RenderWindow();
            try {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var processing = Field<ComboBox>(window, "ProcessingModeCombo");
                Assert.Equal("Offline", Assert.IsType<ComboBoxItem>(processing.SelectedItem).Tag);
                Assert.Equal(ExportProcessingMode.Offline, Plan(window).Audio.ProcessingMode);
                Assert.Contains(ThemeManager.GetString("render.processing.offline"), Field<TextBlock>(window, "OutputSummaryText").Text);
                processing.SelectedIndex = 1;
                Assert.Equal(ExportProcessingMode.Realtime, Plan(window).Audio.ProcessingMode);
                Assert.Contains(ThemeManager.GetString("render.processing.realtime"), Field<TextBlock>(window, "OutputSummaryText").Text);
                processing.SelectedIndex = 0;
                Assert.Equal(ExportProcessingMode.Offline, Plan(window).Audio.ProcessingMode);
            } finally { window.Close(); }
        }
        [AvaloniaFact]
        public void ProcessingChoiceSurvivesOutputModeAndEffectChangesWithoutAutomaticFallback() {
            var window = new RenderWindow();
            try {
                window.Show();
                var processing = Field<ComboBox>(window, "ProcessingModeCombo");
                processing.SelectedIndex = 1;
                var stem = Field<RadioButton>(window, "RadioPerTrack");
                stem.IsChecked = true;
                Assert.Equal(stem.FindResource(stem.ActualThemeVariant, "Next.Selection"), stem.Background);
                Assert.Equal(stem.FindResource(stem.ActualThemeVariant, "Next.OnSelection"), stem.Foreground);
                Field<CheckBox>(window, "ChkVst").IsChecked = true;
                Assert.Equal(ExportProcessingMode.Realtime, Plan(window).Audio.ProcessingMode);
                processing.SelectedIndex = 0;
                Field<RadioButton>(window, "RadioMixdown").IsChecked = true;
                Assert.True(Plan(window).Audio.VstEffects);
                Assert.Equal(ExportProcessingMode.Offline, Plan(window).Audio.ProcessingMode);
                Assert.Contains(ThemeManager.GetString("render.processing.offline"), Field<TextBlock>(window, "OutputSummaryText").Text);
            } finally { window.Close(); }
        }
        [AvaloniaFact]
        public void ModeRangeTrackSelectionAndInvalidInputControlTheRealStartButton() {
            var window = new RenderWindow { Width = 620, Height = 480 };
            try {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.True(Field<Button>(window, "StartBtn").IsEnabled);
                Field<RadioButton>(window, "RadioPerTrack").IsChecked = true;
                Assert.False(Field<CheckBox>(window, "ChkMaster").IsEnabled);
                Assert.True(Field<ComboBox>(window, "FormatCombo").IsEnabled);
                Assert.True(Field<ComboBox>(window, "SampleRateCombo").IsEnabled);
                window.OnSelectNoTracks(null, new RoutedEventArgs());
                Assert.False(Field<Button>(window, "StartBtn").IsEnabled);
                window.OnSelectAllTracks(null, new RoutedEventArgs());
                Field<RadioButton>(window, "RadioCustom").IsChecked = true;
                Assert.True(Field<Grid>(window, "CustomSecondsPanel").IsVisible);
                Field<TextBox>(window, "CustomEndSecondsBox").Text = "NaN";
                Dispatcher.UIThread.RunJobs(); // TextChanged is posted by Avalonia after the property update.
                Assert.False(Field<Button>(window, "StartBtn").IsEnabled);
                Field<TextBox>(window, "CustomEndSecondsBox").Text = ".05";
                Dispatcher.UIThread.RunJobs();
                Assert.True(Field<Button>(window, "StartBtn").IsEnabled);
                Field<TextBox>(window, "TailSecondsBox").Text = "31";
                Dispatcher.UIThread.RunJobs();
                Assert.False(Field<Button>(window, "StartBtn").IsEnabled);
                Field<TextBox>(window, "TailSecondsBox").Text = "0";
                Dispatcher.UIThread.RunJobs();
                Assert.True(Field<Button>(window, "StartBtn").IsEnabled);
                Assert.Equal(40, Field<Button>(window, "StartBtn").Bounds.Height);
            } finally { window.Close(); }
        }
        [AvaloniaTheory]
        [InlineData(-24, false)]
        [InlineData(-6, true)]
        public void SilentMasterWarnsOnlyForMixdownWithMasterProcessing(double position, bool muted) {
            var project = DocManager.Inst.Project;
            var value = new MasterOutput(position, muted);
            new SetMasterOutputCommand(project, value).Execute();
            var window = new RenderWindow();
            try {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var text = Field<TextBlock>(window, "ValidationText");
                Assert.True(text.IsVisible);
                Assert.Equal(ThemeManager.GetString("render.warning.mastermute"), text.Text);
                Assert.Equal(0, Plan(window).Audio.MasterGain);
                Field<CheckBox>(window, "ChkMaster").IsChecked = false;
                Assert.Equal(1, Plan(window).Audio.MasterGain);
                Assert.False(text.IsVisible);
                Field<CheckBox>(window, "ChkMaster").IsChecked = true;
                Assert.True(text.IsVisible);
                Field<RadioButton>(window, "RadioPerTrack").IsChecked = true;
                Assert.False(text.IsVisible);
                Assert.Equal(1, Plan(window).Audio.MasterGain);
                Assert.Equal(value, project.Master);
            } finally { window.Close(); }
        }

        [AvaloniaFact]
        public async Task StartWritesARealFileAndRestoresTheJobControls() {
            var window = new RenderWindow();
            try {
                window.Show();
                Field<TextBox>(window, "OutputPathBox").Text = Path.Combine(directory, "actual.wav");
                Field<CheckBox>(window, "ChkVst").IsChecked = false;
                Field<CheckBox>(window, "ChkBuiltinFx").IsChecked = false;
                Field<ComboBox>(window, "FormatCombo").SelectedIndex = 1;
                Field<ComboBox>(window, "SampleRateCombo").SelectedIndex = 1;
                window.OnStartRender(null, new RoutedEventArgs());
                Assert.False(Field<StackPanel>(window, "InputPanel").IsEnabled);
                Assert.False(Field<ComboBox>(window, "ProcessingModeCombo").IsEffectivelyEnabled);
                Assert.True(Field<Button>(window, "CancelBtn").IsEnabled);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (Field<StackPanel>(window, "InputPanel").IsEnabled == false && watch.Elapsed.TotalSeconds < 5) {
                    await Task.Delay(10);
                    Dispatcher.UIThread.RunJobs();
                }
                Assert.True(Field<StackPanel>(window, "InputPanel").IsEnabled);
                Assert.False(Field<Button>(window, "CancelBtn").IsEnabled);
                Assert.Equal(100, Field<ProgressBar>(window, "ProgressBarControl").Value);
                Assert.Equal(ThemeManager.GetString("render.status.done"), Field<TextBlock>(window, "ProgressLabel").Text);
                var result = Field<TextBlock>(window, "ProgressSubLabel");
                Assert.True(result.IsVisible);
                Assert.Contains("— LUFS", result.Text);
                Assert.Contains("dBTP", result.Text);
                Assert.DoesNotContain("renderError", result.Classes);
                using var reader = new NAudio.Wave.WaveFileReader(Path.Combine(directory, "actual.wav"));
                Assert.Equal(24, reader.WaveFormat.BitsPerSample);
                Assert.Equal(48000, reader.WaveFormat.SampleRate);
                Field<TextBox>(window, "OutputPathBox").Text = Path.Combine(directory, "second.wav");
                Dispatcher.UIThread.RunJobs();
                Assert.False(window.HasJobStatus);
                Assert.Equal(0, Field<ProgressBar>(window, "ProgressBarControl").Value);
                Assert.Equal(ThemeManager.GetString("render.ready"), Field<TextBlock>(window, "ProgressLabel").Text);
                Assert.False(Field<TextBlock>(window, "ProgressSubLabel").IsVisible);
            } finally { window.Close(); }
        }
        public void Dispose() {
            typeof(DocManager).GetProperty(nameof(DocManager.Project))!.SetValue(DocManager.Inst, previous);
            typeof(PathManager).GetProperty(nameof(PathManager.DataPath))!.SetValue(PathManager.Inst, previousPath);
            dispatcher.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }
}
