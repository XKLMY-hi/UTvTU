#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using NAudio.Wave;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.App;

[Collection("WorkspaceSession")]
public class VoiceRecorderTests {
    sealed class Input : IWaveIn {
        public WaveFormat WaveFormat { get; set; } = new(44100, 16, 1);
        public event EventHandler<WaveInEventArgs>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped;
        internal int Starts, Stops, Closed;
        public void StartRecording() => ++Starts;
        public void StopRecording() {
            ++Stops;
            RecordingStopped?.Invoke(this, new StoppedEventArgs());
        }
        internal void Unplug() => RecordingStopped?.Invoke(this, new StoppedEventArgs(new IOException("unplug")));
        internal void Send(RecordClock clock, int frames) {
            var pcm = new byte[frames * 2];
            for (int i = 0; i < frames; i++) pcm[i * 2 + 1] = (byte)(1 + i % 45);
            clock.Produced(frames + clock.LeadFrames);
            clock.Synchronize((frames + clock.LeadFrames) * sizeof(float), 0, false);
            DataAvailable?.Invoke(this, new WaveInEventArgs(pcm, pcm.Length));
        }
        public void Dispose() => ++Closed;
    }

    static void Click(VoiceRecorderDialog view, string name) {
        var button = view.FindControl<Button>(name)!;
        Assert.True(button.IsVisible && button.IsEnabled, name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task DryRecordingIsExplicitReviewableAndOneUtvUndoStep(bool discard, bool unplug) {
        using var ui = DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true, installScheduler:false);
        var doc = DocManager.Inst;
        var previous = (doc.Project, doc.playPosTick, doc.EnableUtvRecovery, doc.Recovered);
        var folder = Directory.CreateTempSubdirectory("voice-panel-");
        var input = new Input();
        var open = 0;
        VoiceRecorderDialog? view = null;
        try {
            doc.EnableUtvRecovery = false;
            var p = OpenUtau.Core.Format.Ustx.Create();
            doc.ExecuteCmd(new LoadProjectNotification(p));
            doc.rangeStartTick = 480;
            doc.rangeEndTick = 960;
            var counts = doc.GetUtvCopyCounts();
            var microphone = new VoiceInputDevice("Synthetic input", () => {
                Interlocked.Increment(ref open);
                return input;
            });
            view = new VoiceRecorderDialog(p, null, () => [microphone], folder.FullName, (clock, end, token) => {
                Assert.Equal(960, end);
                Assert.Equal(480, clock.Start);
                input.Send(clock, unplug ? 4410 : 22050);
                if (unplug) input.Unplug();
                return Task.Delay(Timeout.Infinite, token);
            });
            Click(view, "Refresh");
            Assert.Equal(0, open);
            Assert.Empty(Directory.EnumerateFiles(folder.FullName));
            view.FindControl<CheckBox>("CountIn")!.IsChecked = false;
            Click(view, "Record");
            await view.CurrentOperation.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, open);
            Assert.Equal(1, input.Starts);
            Assert.Equal(unplug ? 0 : 1, input.Stops);
            Assert.Equal(1, input.Closed);
            Assert.Equal(counts, doc.GetUtvCopyCounts());
            Assert.Empty(p.parts);
            var path = Assert.Single(Directory.EnumerateFiles(folder.FullName, "*.wav"));
            if (unplug) Assert.Contains("unplug", view.FindControl<TextBlock>("Status")!.Text);
            Click(view, "Cancel");
            Click(view, "Keep");
            Assert.True(File.Exists(path));
            if (discard) {
                view.RequestClose();
                Click(view, "Discard");
                Assert.False(File.Exists(path));
                Assert.Equal(counts, doc.GetUtvCopyCounts());
                Assert.Empty(p.parts);
                return;
            }
            Click(view, "Apply");
            Assert.True(view.IsClosed, view.FindControl<TextBlock>("Status")!.Text);
            var wave = Assert.IsType<UWavePart>(Assert.Single(p.parts));
            Assert.Same(wave, view.CommittedPart);
            Assert.Equal(480, wave.position);
            Assert.Equal(unplug ? 576 : 960, wave.End);
            Assert.Equal(unplug ? 4410 : 22050, wave.Samples.Length);
            Assert.Equal((1, 0, 0), doc.GetUtvCopyCounts());
            var save = new SaveProjectNotification(Path.Combine(folder.FullName, "recorded.utv"));
            doc.ExecuteCmd(save);
            Assert.True(save.Succeeded);
            File.Delete(path);
            Formats.LoadProject([save.Path]);
            var restored = Assert.IsType<UWavePart>(Assert.Single(doc.Project.parts));
            Assert.Null(restored.WaitForSamples(default));
            Assert.True(wave.Samples.AsSpan().SequenceEqual(restored.Samples));
            doc.Undo();
            Assert.Empty(doc.Project.parts);
            Assert.Single(doc.Project.tracks);
            doc.Redo();
            Assert.Contains(restored, doc.Project.parts);
        } finally {
            view?.Close();
            doc.ExecuteCmd(new LoadProjectNotification(previous.Project));
            doc.ExecuteCmd(new SetPlayPosTickNotification(previous.playPosTick));
            doc.EnableUtvRecovery = previous.EnableUtvRecovery;
            doc.Recovered = previous.Recovered;
            folder.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task StopKeepsTheCapturedFramesOnAnExistingTrackAndDoesNotChangeTheRange() {
        using var ui = DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true, installScheduler:false);
        var doc = DocManager.Inst;
        var previous = (doc.Project, doc.playPosTick, doc.EnableUtvRecovery, doc.Recovered);
        var folder = Directory.CreateTempSubdirectory("voice-stop-");
        var input = new Input();
        VoiceRecorderDialog? view = null;
        try {
            doc.EnableUtvRecovery = false;
            var p = OpenUtau.Core.Format.Ustx.Create();
            doc.ExecuteCmd(new LoadProjectNotification(p));
            doc.ExecuteCmd(new SetPlayPosTickNotification(120));
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            view = new VoiceRecorderDialog(p, p.tracks[0], () => [new VoiceInputDevice("Test", () => input)],
                folder.FullName, (clock, end, token) => {
                    Assert.Equal(-1, end);
                    Assert.Equal(120, clock.Start);
                    input.Send(clock, 22050);
                    ready.TrySetResult();
                    return Task.Delay(Timeout.Infinite, token);
                });
            Click(view, "Record");
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Click(view, "Record");
            await view.CurrentOperation.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, input.Closed);
            Assert.Equal(1, input.Stops);
            Click(view, "Apply");
            Assert.True(view.IsClosed);
            Assert.Single(p.tracks);
            var take = Assert.IsType<UWavePart>(Assert.Single(p.parts));
            Assert.Equal((0, 120, 600), (take.trackNo, take.position, take.End));
            Assert.Equal((120, 0, 0), (doc.playPosTick, doc.rangeStartTick, doc.rangeEndTick));
            doc.Undo();
            Assert.Single(p.tracks);
            Assert.Empty(p.parts);
        } finally {
            view?.Close();
            doc.ExecuteCmd(new LoadProjectNotification(previous.Project));
            doc.ExecuteCmd(new SetPlayPosTickNotification(previous.playPosTick));
            doc.EnableUtvRecovery = previous.EnableUtvRecovery;
            doc.Recovered = previous.Recovered;
            folder.Delete(true);
        }
    }

    [AvaloniaFact]
    public void AbsentInputCannotStartAndOccupiedRangesAreProtected() {
        var project = OpenUtau.Core.Format.Ustx.Create();
        var track = project.tracks[0];
        project.parts.Add(new UVoicePart { position = 960, duration = 1920 });
        var plan = new VoiceRecordingPlan(project, track, 240, 0, 0);
        Assert.Equal(960, plan.End);
        Assert.False(plan.Selection);
        Assert.Throws<InvalidOperationException>(() => new VoiceRecordingPlan(project, track, 980, 0, 0));
        Assert.Throws<InvalidOperationException>(() => new VoiceRecordingPlan(project, track, 0, 0, 1440));
        var view = new VoiceRecorderDialog(DocManager.Inst.Project, null, () => []);
        Assert.False(view.FindControl<Button>("Record")!.IsEnabled);
        view.RequestClose();
        Assert.True(view.IsClosed);
    }
}
