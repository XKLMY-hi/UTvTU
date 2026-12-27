using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Vst;

public class InstrumentClockTests {
    [Fact]
    public void OffsetAndTempoChangesFollowProjectTimeWithoutCrossingABlockBoundary() {
        var project = new UProject();
        project.tempos.Add(new UTempo(960, 60));
        project.timeSignatures.Add(new UTimeSignature(1, 3, 8));
        project.timeAxis.BuildSegments(project);
        var clock = InstrumentClock.Capture(project.timeAxis, 480, 44100, project.resolution);
        Assert.Equal(3, clock.Changes.Length);
        int frames = 512;
        Assert.Equal(new VstExportContext(22050, 1, 120, 4, 4), clock.At(0, ref frames));
        Assert.Equal(512, frames);
        clock.At(22040, ref frames);
        Assert.Equal(10, frames);
        Assert.Equal(new VstExportContext(44100, 2, 60, 4, 4), clock.At(22050, ref frames));
        Assert.Equal(new VstExportContext(66150, 2.5, 60, 4, 4), clock.At(44100, ref frames));
        clock.At(110249, ref frames);
        Assert.Equal(1, frames);
        Assert.Equal(new VstExportContext(132300, 4, 60, 3, 8), clock.At(110250, ref frames));
    }

    [Fact]
    public void NotesAndClockUseTheSameSampleRoundingOnAFractionalOrigin() {
        var project = new UProject();
        project.tempos.Add(new UTempo(203, 123.4));
        project.tempos.Add(new UTempo(931, 87));
        project.timeAxis.BuildSegments(project);
        const int origin = 327;
        var clip = new UInstrumentClip { Notes = { new UInstrumentNote { Tick = 931-origin } } };
        var note = Assert.Single(clip.Schedule(project.timeAxis, origin, 44100));
        var clock = InstrumentClock.Capture(project.timeAxis, origin, 44100, project.resolution);
        Assert.Equal(note.Start, clock.Changes[1].Offset);
        int frames = 512;
        Assert.Equal(87, clock.At(note.Start, ref frames).Tempo);
        Assert.Equal(123.4, clock.At(note.Start - 1, ref frames).Tempo);
        Assert.Equal(1, frames);
    }
}
