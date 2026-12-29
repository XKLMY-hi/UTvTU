using System;
using System.Diagnostics;
using System.IO;
using System.Reactive.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using NWaves.Signals;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.App;

public class AudioClipToolsTests(ITestOutputHelper log) {
    [Fact]
    public void OverviewPreservesClippedTransientsStereoAndBackwardFades() {
        float[] samples = [1, 1, .25f, -.4f, -.5f, .6f, .75f, -.8f, 1, 1];
        var crop = new UAudioEdit { SourceFrames = 5, StartFrame = 1, Frames = 3 };
        var overview = new ClipEnvelope(samples, 2, crop, default);
        Assert.Equal(3, overview.Length);
        Assert.Equal(new ClipEnvelope.Peak(-.5f, .75f), overview.At(0, 1, 0, 1, false));
        Assert.Equal(new ClipEnvelope.Peak(-.8f, .6f), overview.At(0, 1, 1, 1, true));
        Assert.Equal(new ClipEnvelope.Peak(-1.6f, 0), overview.At(0, 3, 1, 2, true));
        var fades = new ClipEnvelope(samples, 2, crop with { InLength = 2, InOffset = 1, OutLength = 1 }, default);
        Assert.Equal(.375f, fades.At(0, 3, 0, 1, true).Max);
        Assert.Equal(-.5f, fades.At(1, 3, 0, 1, true).Min);
        Assert.Equal(0, fades.At(2, 3, 0, 1, true).Max);
        var buffer = new float[44100 * 60];
        buffer[12345] = -1;
        buffer[^1] = .8f;
        var full = new UAudioEdit { SourceFrames = buffer.Length, Frames = buffer.Length };
        long start = GC.GetAllocatedBytesForCurrentThread();
        var longTake = new ClipEnvelope(buffer, 1, full, default);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        log.WriteLine($"60s overview: {bytes} bytes");
        Assert.InRange(bytes, 0, 65536);
        Assert.Equal(ClipEnvelope.MaxBins, longTake.Length);
        Assert.Equal(-1, longTake.At(0, 100, 0, 1, false).Min);
        Assert.Equal(.8f, longTake.At(0, 100, 0, 1, true).Max);
        Assert.Throws<OperationCanceledException>(() =>
            new ClipEnvelope(buffer, 1, full, new System.Threading.CancellationToken(true)));
    }

    [AvaloniaFact]
    public void ClipEditsAreDraftsUntilConfirmedAndUnavailableOnLiveInstruments() {
        var original = new UAudioEdit { Frames = 400, SourceFrames = 900, Reverse = true, GainDb = -6 };
        var clip = new UWavePart { audio = original };
        var menu = new PartsContextMenuArgs { Part = clip };
        Assert.True(menu.CanEditAudio);
        Assert.True(menu.CanSplit);
        var dialog = new AudioClipDialog(clip);
        Assert.Equal(-6m, dialog.Gain.Value);
        Assert.True(dialog.Reverse.IsChecked);
        dialog.Reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(0m, dialog.Gain.Value);
        Assert.False(dialog.Reverse.IsChecked);
        Assert.Null(dialog.Result);
        dialog.Gain.Value = -2.5m;
        dialog.Apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal((-2.5, false), dialog.Result.Value);
        Assert.Same(original, clip.audio);
        menu.Part = new UWavePart { instrument = new UInstrumentClip { Live = true } };
        Assert.False(menu.CanEditAudio);
        Assert.False(menu.HasWaveAudio);
        Assert.False(menu.CanSplit);
    }

    [AvaloniaFact]
    public async Task FitPreparesTheExactSelectionAndKeepsTheClipUnchangedUntilCommit() {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var previous = doc.Project;
        var previousRange = new SetRangeSelectionNotification(doc.rangeStartTick, doc.rangeEndTick);
        var project = OpenUtau.Core.Format.Ustx.Create();
        var folder = Directory.CreateTempSubdirectory("utv-fit-");
        var clip = new UWavePart { FilePath = Path.Combine(folder.FullName, "input.wav"), position = 960 };
        try {
            OpenUtau.Core.Format.Wave.WriteMono16Wav(clip.FilePath, new float[44100]);
            doc.ExecuteCmd(new LoadProjectNotification(project));
            project.parts.Add(clip);
            clip.Load(project);
            await clip.Peaks;
            var noRange = new AudioClipDialog(clip);
            Assert.False(noRange.Fit.IsEnabled);
            noRange.Close();
            doc.ExecuteCmd(new SetRangeSelectionNotification(960, 2400));
            var dialog = new AudioClipDialog(clip);
            Assert.True(dialog.Fit.IsEnabled);
            dialog.Fit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(150m, dialog.Duration.Value);
            dialog.Pitch.Value = -2.5m;
            dialog.Apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await dialog.Pending;
            Assert.Equal((0d, false), dialog.Result);
            Assert.NotNull(dialog.Prepared);
            Assert.Equal(66150, dialog.Prepared.audio.Warp.OutputFrames);
            Assert.Equal(-2.5, dialog.Prepared.audio.Warp.Semitones);
            Assert.Equal(960, dialog.Prepared.position);
            Assert.Same(clip, Assert.Single(project.parts));
            Assert.Null(clip.audio);
            await dialog.Prepared.Peaks;
            var stale = new AudioClipDialog(clip);
            stale.Pitch.Value = 1;
            doc.ExecuteCmd(new LoadProjectNotification(previous));
            stale.Apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await stale.Pending;
            Assert.Null(stale.Prepared);
            Assert.Null(stale.Result);
            stale.Close();
        } finally {
            if (doc.Project != previous) doc.ExecuteCmd(new LoadProjectNotification(previous));
            doc.ExecuteCmd(previousRange);
            folder.Delete(true);
        }
    }

    [AvaloniaFact]
    public void TenMinuteWaveformAllocationsStayBoundedByTheViewport() {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var doc = DocManager.Inst;
        var previous = doc.Project;
        var project = OpenUtau.Core.Format.Ustx.Create();
        const int seconds = 600;
        const int rate = 4410;
        float[] samples = new float[rate * seconds];
        for (int i = 0; i < samples.Length; ++i) samples[i] = (i % 201 - 100) / 100f;
        var peaks = new DiscreteSignal(rate, samples, false);
        var wave = new UWavePart {
            fileDurationMs = seconds * 1000d, peaksSampleRate = rate, Peaks = Task.FromResult(new[] { peaks, peaks }),
            audio = new UAudioEdit { SourceFrames = seconds * 44100, Frames = seconds * 44100, GainDb = 6, Reverse = true },
        };
        try {
            doc.ExecuteCmd(new LoadProjectNotification(project));
            wave.Validate(new ValidateOptions(), project, project.tracks[0]);
            var canvas = new PartsCanvas();
            canvas.Bind(PartsCanvas.TickWidthProperty, Observable.Return(.3));
            canvas.Bind(PartsCanvas.TrackHeightProperty, Observable.Return(120d));
            canvas.Bind(PartsCanvas.TickOffsetProperty, Observable.Return(1234d));
            canvas.Bind(PartsCanvas.TrackOffsetProperty, Observable.Return(0d));
            using var control = new PartControl(wave, canvas);
            void Draw() => control.DrawWaveform(wave, 1200, Avalonia.Media.Colors.White);
            Draw();
            Draw();
            var timer = Stopwatch.StartNew();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 24; i++) Draw();
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            timer.Stop();
            log.WriteLine($"Stereo 10 min, 1200px: {bytes / 24} bytes and {timer.Elapsed.TotalMilliseconds / 24:F3} ms per redraw");
            Assert.True(bytes < 24L * 65536, $"Unexpected waveform allocations: {bytes} bytes.");
        } finally {
            doc.ExecuteCmd(new LoadProjectNotification(previous));
        }
    }
}
