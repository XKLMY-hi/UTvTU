#nullable enable
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Audio;
using OpenUtau.Core;
using OpenUtau.Core.Vst;
using OpenUtau.Test.Core.Vst;
using Xunit;

namespace OpenUtau.Test.App;

public sealed partial class StudioHomeTests {
    [AvaloniaFact]
    public async Task StudioPianoKeyAndPencilBothStopWritingToReusedDeviceBytes() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var player = PlaybackManager.Inst;
        var old = player.AudioOutput;
        var device = new LiveInstrumentPlaybackTests.Device();
        var project = Doc.Project;
        var part = vm.StartInstrumentPart(PianoSource, 0, project.tracks[0])!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        Doc.SearchAllLegacyPlugins();
        using var piano = new PianoRoll(new PianoRollViewModel());
        piano.InitializePianoRollWindowAsync();
        var window = new Window { Width = 1260, Height = 780, Content = piano };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        var buffer = new byte[441 * 8];
        var samples = new float[882];
        async Task Listen(string name) {
            await player.LiveInstruments.PendingKeys.WaitAsync(timeout.Token);
            var sink = new DeviceWaveProvider(device.Output);
            var clock = Stopwatch.StartNew();
            float peak = 0, last = 0;
            for (int j = 0; j < 143; ++j) {
                int n = sink.Read(buffer, 0, buffer.Length);
                if (n == 0) break;
                Buffer.BlockCopy(buffer, 0, samples, 0, n);
                float level = samples.Max(Math.Abs);
                peak = Math.Max(peak, level);
                if (j >= 123) last = Math.Max(last, level);
                int delay = (j + 1) * 10 - (int)clock.ElapsedMilliseconds;
                if (delay > 0) await Task.Delay(delay, timeout.Token);
            }
            log.WriteLine($"{name} peak={peak} final 200 ms peak={last}");
            Assert.InRange(peak, .005f, .5f);
            Assert.Equal(0f, last);
        }
        try {
            player.AudioOutput = device;
            window.Show();
            Layout();
            Doc.ExecuteCmd(new LoadPartNotification(part, project, 0));
            var roll = piano.ViewModel.NotesViewModel;
            var canvas = Assert.Single(piano.GetVisualDescendants().OfType<NotesCanvas>());
            var keyboard = Assert.Single(piano.GetVisualDescendants().OfType<TrackBackground>().Where(t => t.IsKeyboard));
            piano.ViewModel.ToolIndex = 1;
            piano.ViewModel.PenToolIndex = 0;
            roll.PlayTone = true;
            roll.IsSnapOn = true;
            roll.SnapDiv = 16;
            roll.TickOffset = 0;
            roll.TickWidth = .18;
            roll.TrackHeight = 18;
            roll.TrackOffset = 57;
            Layout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Layout();
            var middle = roll.TickToneToPoint(265, 60) + new Point(0, roll.TrackHeight / 2);
            var hit = keyboard.TranslatePoint(new Point(10, middle.Y), window)!.Value;
            Assert.Same(keyboard, window.InputHitTest(hit));
            window.MouseDown(hit, MouseButton.Left);
            window.MouseUp(hit, MouseButton.Left);
            Assert.Empty(part.notes);
            Assert.NotNull(device.Output);
            await Listen("key");
            var position = canvas.TranslatePoint(middle, window)!.Value;
            Assert.Same(canvas, window.InputHitTest(position));
            window.MouseDown(position, MouseButton.Left);
            window.MouseUp(position, MouseButton.Left);
            Layout();
            Assert.Equal(60, Assert.Single(part.notes).tone);
            await Listen("pencil");
        } finally {
            window.Close();
            player.StopPlayback();
            await player.ReleaseInstrumentsAsync();
            player.AudioOutput = old;
        }
    }
}
