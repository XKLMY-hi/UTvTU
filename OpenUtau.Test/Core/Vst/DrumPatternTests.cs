using System.Linq;
using OpenUtau.App.ViewModels;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

public class DrumPatternTests {
    [Fact]
    public void OneStrokeOneUndoAndOnlyChannelTenIsChanged() {
        var old = new UInstrumentClip { Notes = { new UInstrumentNote { Key = 36, Tick = 120 } } };
        var draft = new InstrumentDraft(old);
        var pattern = new DrumPattern(draft, 480);
        draft.Begin();
        pattern.Set(0, 1, 127);
        pattern.Set(0, 2, 55);
        draft.Commit();
        pattern.SetSwing(67);
        Assert.Equal(161, pattern[0, 1]!.Tick);
        Assert.Equal(240, pattern[0, 2]!.Tick);
        Assert.Equal(120, draft.Notes[0].Tick);
        draft.Undo();
        pattern.Refresh();
        Assert.Equal(50, pattern.Swing);
        Assert.Equal(120, pattern[0, 1]!.Tick);
        draft.Undo();
        Assert.Equal(1, Assert.Single(draft.Notes).Channel);
        Assert.False(draft.HasChanges);
    }

    [Fact]
    public void DuplicatingAPagePreservesDynamicsFlamsAndTheEntireRestAtTheEnd() {
        var project = OpenUtau.Core.Format.Ustx.Create();
        var source = new UInstrumentClip {
            Live = true, PluginUid = BuiltinInstruments.Drums,
            Notes = {
                new UInstrumentNote { Key = 38, Channel = 10, Length = 30, Velocity = 25 },
                new UInstrumentNote { Key = 38, Channel = 10, Length = 30, Tick = 40, Velocity = 114 },
            },
        };
        var draft = new InstrumentDraft(source);
        var pattern = new DrumPattern(draft, 480);
        pattern.Duplicate();
        Assert.Equal(1, pattern.Page);
        Assert.Equal(4, draft.Notes.Count);
        Assert.Equal(1960, draft.Notes[^1].Tick);
        Assert.Equal(114, draft.Notes[^1].Velocity);
        pattern.Navigate(0);
        Assert.False(pattern.CanCopy);
        pattern.Duplicate();
        Assert.Equal(4, draft.Notes.Count);
        var part = new UWavePart { position = 480, instrument = new UInstrumentClip {
            Live = true, PluginUid = source.PluginUid, Notes = draft.Notes } };
        var monitor = part.ForMonitor(2400, 4320);
        Assert.Equal(1920, monitor.Duration);
        var score = LiveInstrumentPlan.EditedScore(project.timeAxis, monitor, draft.Notes);
        Assert.Equal(2, score.Length);
        Assert.Equal(9, score.First().Channel);
        Assert.Equal(LiveInstrumentPlan.Frame(project.timeAxis, 2400), score.First().Start);
        Assert.Equal(2, source.Notes.Count);
    }
}
