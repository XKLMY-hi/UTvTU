using System;
using System.Linq;
using OpenUtau.App.ViewModels;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

public class InstrumentDraftTests {
    [Fact]
    public void OneDragIsOneUndoStepAndNeverMutatesTheOriginal() {
        var clip = new UInstrumentClip { Notes = {
            new UInstrumentNote { Key = 2, Tick = 40, Length = 120, Velocity = 2 },
            new UInstrumentNote { Key = 66, Tick = 100, Length = 240, Velocity = 110 },
        } };
        var draft = new InstrumentDraft(clip);
        draft.Selection.UnionWith(draft.Notes);
        draft.Begin();
        draft.Transform(-150, -14);
        Assert.Equal((0, 0), (draft.Notes[0].Tick, draft.Notes[0].Key));
        Assert.Equal((60, 64), (draft.Notes[1].Tick, draft.Notes[1].Key));
        draft.Transform(100, 70);
        draft.Commit();
        Assert.Equal((140, 63), (draft.Notes[0].Tick, draft.Notes[0].Key));
        Assert.Equal(127, draft.Notes[1].Key);
        Assert.Equal((40, 2), (clip.Notes[0].Tick, clip.Notes[0].Key));
        draft.Undo();
        Assert.False(draft.HasChanges);
        Assert.False(draft.CanUndo);
        Assert.True(draft.CanRedo);
        Assert.Equal(2, draft.Selection.Count);
        draft.Redo();
        Assert.Equal((140, 63), (draft.Notes[0].Tick, draft.Notes[0].Key));
        draft.Begin();
        draft.Transform(-300, 0, resize: true);
        draft.Commit();
        Assert.Equal(new[] { 1, 121 }, draft.Notes.Select(n => n.Length));
        draft.Begin();
        draft.Transform(0, 70, velocity: true);
        draft.Commit();
        Assert.Equal(new[] { 19, 127 }, draft.Notes.Select(n => n.Velocity));
        draft.Begin();
        draft.Transform(0, -40);
        draft.Revert();
        Assert.Equal(127, draft.Notes[1].Key);
    }

    [Fact]
    public void AppendLayerReplaceAndDuplicateKeepChannelsAndLengthsAndUndoIndependently() {
        var draft = new InstrumentDraft(null);
        draft.Add(240);
        var incoming = new[] { new UInstrumentNote { Key = 42, Tick = 60, Length = 90, Channel = 14 } };
        draft.Import(incoming, InstrumentImportMode.Append);
        Assert.Equal(300, draft.Notes[1].Tick);
        draft.Import(incoming, InstrumentImportMode.Layer);
        Assert.Equal(60, draft.Notes[2].Tick);
        draft.Duplicate();
        Assert.Equal((150, 90, 14), (draft.Notes[3].Tick, draft.Notes[3].Length, draft.Notes[3].Channel));
        draft.Delete();
        Assert.Equal(3, draft.Notes.Count);
        draft.Import(incoming, InstrumentImportMode.Replace);
        Assert.Single(draft.Notes);
        draft.Undo();
        Assert.Equal(3, draft.Notes.Count);
        draft.Delete();
        draft.SelectOnly(draft.Notes[0]);
        draft.Delete();
        Assert.False(draft.CanRedo);
        incoming[0].Tick = 1;
        Assert.Equal(60, draft.Notes[^1].Tick);
        Assert.Throws<ArgumentOutOfRangeException>(() => draft.Import(
            new[] { new UInstrumentNote { Tick = -1 } }, InstrumentImportMode.Replace));
        Assert.Equal(2, draft.Notes.Count);
    }
}
