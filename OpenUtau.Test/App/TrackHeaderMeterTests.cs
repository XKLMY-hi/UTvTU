using System;
using Avalonia.Headless.XUnit;
using OpenUtau.App.Controls;
using OpenUtau.Core.Render;
using OpenUtau.Core.SignalChain;
using UTvTU.Next.Theming;
using Xunit;

namespace OpenUtau.Test.App;

public class TrackHeaderMeterTests {
    sealed class Stereo : ISignalSource {
        public bool IsReady(int position, int count) => true;
        public int Mix(int position, float[] buffer, int index, int count) {
            buffer[index] += .25f;
            buffer[index + 1] -= 1.25f;
            return position + count;
        }
    }

    [AvaloniaTheory]
    [InlineData(42, 192, 27)]
    // The full strip has a one-DIP separator and nine DIPs at each end.
    [InlineData(63, 264, 44)]
    [InlineData(84, 264, 65)]
    [InlineData(105, 320, 86)]
    public void StereoPeaksDecayWithoutChangingLayoutOrStealingMixerPeaks(int height, int width, int expected) {
        var (win, canvas, row, items) = TrackHeaderLayoutTests.Setup(height, width);
        try {
            var meter = row.PeakMeter;
            Assert.Equal(expected, meter.Bounds.Height);
            Assert.Equal(row.Brush(NextColor.TrackSignal), meter.Signal);
            Assert.Equal(row.Brush(NextColor.TrackMeter), meter.Well);
            Assert.Equal(row.Brush(NextColor.MeterClip), meter.Limit);
            Assert.Equal(row.Brush(NextColor.MeterWarn), meter.Warning);
            var tracker = new LevelTracker(new Stereo());
            TrackLevels.Register(0, tracker);
            tracker.Mix(0, new float[2], 0, 2);
            canvas.UpdateMeters(100);
            Assert.InRange(meter.Left, -12.05f, -12.04f);
            Assert.InRange(meter.Right, 1.93f, 1.94f);
            Assert.Equal(0, TrackLevels.ReadAndReset(0));
            Assert.Equal(expected, TrackHeaderMeter.HeightFor(meter.Right, expected));
            Assert.True(TrackHeaderMeter.HeightFor(-.01f, expected) <= expected - 1);
            Assert.Equal(0, TrackHeaderMeter.HeightFor(float.NaN, expected));
            Assert.True(row.IsMeasureValid && row.IsArrangeValid);
            canvas.UpdateMeters(110);
            Assert.True(meter.Right > 1);
            canvas.UpdateMeters(160);
            Assert.True(meter.Right < 0);
            canvas.UpdateMeters(3000);
            Assert.Equal(-60, meter.Left);
            Assert.Equal(-60, meter.Right);
            for (long i = 0; i < 100; ++i) canvas.UpdateMeters(4000 + i * 30);
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            for (long i = 0; i < 1000; ++i) canvas.UpdateMeters(8000 + i * 30);
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - bytes);
        } finally {
            TrackLevels.Clear();
            items.Clear();
            win.Close();
        }
    }
}
