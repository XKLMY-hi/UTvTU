using System;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.UTVocal;
using ReactiveUI;
using Xunit;

namespace OpenUtau.Test.App;

public partial class UTVocalTests {
    static UTVEngineCapabilities CustomControls() {
        var curves = new[] { "dyn", "pitd" };
        var inputs = new UExpressionDescriptor[] {
            new("Tension", "uvt", -125, 160, 0),
            new("Color mix", "uvmix", 0, 80, 8),
            new("Source", "uvsrc", false, ["Soft", "Neutral", "Edge"]) { defaultValue = 1 },
        };
        var schema = new UTVEngineCapabilities("test", 1, 42, false, curves, inputs, []);
        curves[0] = "ignored";
        inputs[0].max = 1;
        inputs[2].options[1] = "changed";
        return schema;
    }

    [Fact]
    public void ControlSchemaIsOwnedByTheEngineAndRejectsAmbiguousIds() {
        var schema = CustomControls();
        Assert.Equal("dyn", schema.CurveKeys[0]);
        Assert.Equal(160, schema.NoteParameters[0].Maximum);
        Assert.Equal("Neutral", schema.NoteParameters[2].Options[1]);
        Assert.Equal(1, schema.NoteParameters[2].DefaultValue);
        Assert.False(UTVEngines.Available.Any(e => e.Version == "test"));
        Assert.False(UTVEngines.Inspect("3.0").CanRender);
        static UTVEngineCapabilities Make(params UExpressionDescriptor[] items) =>
            new("invalid", 4, 60, false, ["dyn"], items, [0]);
        var one = new UExpressionDescriptor("One", "uvone", -10, 80, 0);
        Assert.Throws<ArgumentException>(() => Make(one, one));
        Assert.Throws<ArgumentException>(() => Make(new UExpressionDescriptor("Other", "vel", 0, 100, 0)));
        Assert.Throws<ArgumentException>(() => Make(new UExpressionDescriptor("One", "uvone", 0, 100, 0) { max = float.NaN }));
        Assert.Throws<ArgumentException>(() => Make(new UExpressionDescriptor("One", "uvone", false, [])));
        Assert.Throws<ArgumentException>(() => new UTVEngineCapabilities("invalid", 1, 1, false, ["uvone"], [one], []));
        Assert.Throws<ArgumentException>(() => new UTVEngineCapabilities("invalid", 1, 1, false, ["dyn"], ["uvs"], [0, 6]));
        Assert.Throws<ArgumentException>(() => new UTVEngineCapabilities("invalid", 1, 1, false, ["dyn"], ["uvl"], [], [0, 1], (2, 3)));
    }

    [Fact]
    public void EngineInputSnapshotDistinguishesAnOverrideFromDefaultAndIgnoresOtherEngines() {
        using var dispatcher = TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var folder = Directory.CreateTempSubdirectory("utv-parameter-snapshot-");
        try {
            var bank = new UTVSinger(FutureBank(folder), _ => new TestEngine { Capabilities = CustomControls() });
            // Use one time axis, since its revision is part of the render cache key.
            var project = Ustx.Create();
            UNote source = null!;
            var a = OneNote(bank, existing: project, change: n => source = n);
            var b = OneNote(bank, existing: project, change: n => n.phonemeExpressions.Add(new UExpression("uvmix") { value = 8 }));
            var c = OneNote(bank, existing: project, change: n => n.phonemeExpressions.Add(new UExpression("uvmix") { value = 27 }));
            var d = OneNote(bank, existing: project, change: n => n.phonemeExpressions.Add(new UExpression("uvnotused") { value = 27 }));
            source.phonemeExpressions.Add(new UExpression("uvmix") { value = 60 });
            Assert.Equal(3, a.notes[0].EngineInputs.Length);
            Assert.Equal("uvmix", a.notes[0].EngineInputs[1].Key);
            Assert.Null(a.notes[0].EngineInputs[1].Stored);
            Assert.Equal(8, a.notes[0].EngineInputs[1].Value);
            Assert.Equal(8, b.notes[0].EngineInputs[1].Stored);
            Assert.Equal(27, c.notes[0].EngineInputs[1].Value);
            Assert.NotEqual(a.preEffectHash, b.preEffectHash);
            Assert.NotEqual(b.hash, c.hash);
            Assert.Equal(a.hash, d.hash);
            var fixedBank = new UTVSinger(UTVSinger.Save(folder.FullName, "fixed", "test", "", Pixel(), Pixel(),
                [new ExtractedVoice("Soft", Parameter(1))], false));
            Assert.True(OneNote(fixedBank).notes[0].EngineInputs.IsEmpty);
        } finally { folder.Delete(true); }
    }

    [AvaloniaFact]
    public void InspectorUsesCustomEngineRangesAndUtvRestoresOverridesWithoutTheAdapter() {
        if (!OperatingSystem.IsWindows()) return;
        using var dispatcher = TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var folder = Directory.CreateTempSubdirectory("utv-control-schema-");
        var manager = DocManager.Inst;
        var previous = manager.Project;
        var window = new Window { Width = 330, Height = 600 };
        var singer = new UTVSinger(FutureBank(folder), _ => new TestEngine { Capabilities = CustomControls() });
        SingerManager.Inst.Singers.Add(singer.Id, singer);
        try {
            var source = Ustx.Create();
            source.tracks[0].Singer = singer;
            source.tracks[0].RendererSettings.Validate(source.tracks[0]);
            var voice = new UVoicePart { trackNo = 0, Duration = 1920 };
            voice.notes.Add(source.CreateNote(60, 0, 480));
            source.parts.Add(voice);
            var path = UtvProject.CreateCopy(Path.Combine(folder.FullName, "song"), source);
            Formats.LoadProject([path]);
            UVoicePart Part() => Assert.IsType<UVoicePart>(manager.Project.parts.Single());
            UNote Current() => Part().notes.Single();
            var inspector = new NotePropertiesControl();
            using var model = (NotePropertiesViewModel)inspector.DataContext!;
            window.Content = inspector;
            window.Show();
            manager.ExecuteCmd(new LoadPartNotification(Part(), manager.Project, 0));
            var selection = new NoteSelectionViewModel();
            selection.Add(Current());
            MessageBus.Current.SendMessage(new NotesSelectionEvent(selection));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(singer.Capabilities.NoteKeys, model.Expressions.Select(e => e.abbr));
            Assert.False(inspector.FindControl<Button>("GeneratePitchButton")!.IsVisible);
            var tension = model.Expressions.Single(e => e.abbr == "uvt");
            var mix = model.Expressions.Single(e => e.abbr == "uvmix");
            var mode = model.Expressions.Single(e => e.abbr == "uvsrc");
            Assert.Equal("Color mix", mix.Name);
            Assert.Equal((0f, 80f, 8f), (mix.Min, mix.Max, mix.Value));
            Assert.Equal(1, mode.SelectedOption);
            Assert.Equal(new[] { "Soft", "Neutral", "Edge" }, mode.Options);
            using (var edit = model.BeginInputEdit()) {
                Assert.False(edit.ApplyExpression(mix, 81f));
                Assert.True(edit.ApplyExpression(mix, 25f));
                Assert.True(edit.ApplyExpression(tension, 133f));
                Assert.True(edit.ApplyOption(mode, 2));
            }
            Assert.Equal((1, 0, 0), manager.GetUtvCopyCounts());
            Assert.Equal(26, manager.CaptureUtvHistory(manager.Project, manager.CopyHistory).Version);
            void Changed() {
                Assert.Equal(25, UTVControls.Read(Current(), "uvmix"));
                Assert.Equal(133, UTVControls.Read(Current(), "uvt"));
                Assert.Equal(2, UTVControls.Read(Current(), "uvsrc"));
            }
            Changed();
            UtvProject.SaveExisting(path, manager.Project);
            SingerManager.Inst.Singers.Remove(singer.Id);
            Formats.LoadProject([path]);
            Changed();
            manager.Undo();
            Assert.Empty(Current().phonemeExpressions);
            manager.Redo();
            Changed();
            UtvProject.SaveExisting(path, manager.Project);
            SingerManager.Inst.Singers.Add(singer.Id, singer);
            Formats.LoadProject([path]);
            Changed();
            Assert.Equal(160, Current().phonemeExpressions.Single(e => e.abbr == "uvt").descriptor.max);
            Assert.False(manager.Project.expressions.ContainsKey("uvmix"));
        } finally {
            window.Close();
            manager.ExecuteCmd(new LoadProjectNotification(previous));
            SingerManager.Inst.Singers.Remove(singer.Id);
            folder.Delete(true);
        }
    }
}
