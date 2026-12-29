using Avalonia.Headless.XUnit;
using OpenUtau.App.Controls;
using OpenUtau.App.Views;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.App;

public class SectionLaneTests {
    [AvaloniaFact]
    public void MatchesTheRulerAtFractionalZoomAndHonorsHalfOpenEdges() {
        var a = USection.Create("A", 480, 960);
        var b = USection.Create("B", 960, 1440);
        var lane = new SectionLane { TickOffset = 479.5, TickWidth = .25 };
        lane.Update([a, b], 480, 960);
        Assert.Null(lane.At(0));
        Assert.Same(a, lane.At(.125));
        Assert.Same(b, lane.At(120.125));
        Assert.Null(lane.At(240.125));
        lane.TickOffset = 960;
        Assert.Same(b, lane.At(0));
    }

    [Fact]
    public void DefaultRangeUsesFourActualBarsAcrossAMeterChange() {
        var project = OpenUtau.Core.Format.Ustx.Create();
        project.timeSignatures.Add(new UTimeSignature(2, 3, 4));
        project.timeAxis.BuildSegments(project);
        Assert.Equal((1920, 8160, false), MainWindow.SectionRange(project, 2020, 0, 0));
        Assert.Equal((220, 480, true), MainWindow.SectionRange(project, 2020, 220, 480));
    }
}
