using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
    [Fact]
    public void CopyingExpressionsKeepsUnrecognizedValuesButEditsStillUseCurrentLimits() {
        var value = new UExpression("uvfuture") { value = 250, index = 2 };
        Assert.Equal(250, value.Clone().value);
        value.descriptor = new UExpressionDescriptor("Future", "uvfuture", -100, 100, 0);
        var copy = value.Clone();
        Assert.Equal(250, copy.value);
        Assert.Equal(2, copy.index);
        Assert.Equal("uvfuture", copy.abbr);
        copy.value = 240;
        Assert.Equal(100, copy.value);
        Assert.Equal(250, value.value);
    }

    [AvaloniaFact]
    public void AbsentVoiceSurvivesCopyChoiceUndoAndReopeningWithASmallerBank() {
        if (!OperatingSystem.IsWindows()) return;
        using var dispatcher = TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var directory = Directory.CreateTempSubdirectory("utv-smaller-bank-");
        var manager = DocManager.Inst;
        var previous = manager.Project;
        var window = new Window { Width = 330, Height = 620 };
        var singer = new UTVSinger(UTVSinger.Save(directory.FullName, Guid.NewGuid().ToString(), "sample", "", Pixel(), Pixel(),
            [new ExtractedVoice("Soft", Parameter(1))], false));
        SingerManager.Inst.Singers.Add(singer.Id, singer);
        try {
            var source = Ustx.Create();
            source.tracks[0].Singer = singer;
            source.tracks[0].RendererSettings.Validate(source.tracks[0]);
            var original = new UVoicePart { trackNo = 0, Duration = 1920 };
            var note = source.CreateNote(60, 0, 480);
            note.phonemeExpressions.Add(new UExpression("uvc") { index = 0, value = 1 });
            original.notes.Add(note);
            source.parts.Add(original);
            string path = UtvProject.CreateCopy(Path.Combine(directory.FullName, "song"), source);
            Formats.LoadProject([path]);
            UVoicePart Part() => manager.Project.parts.OfType<UVoicePart>().Single();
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
            var voice = model.Expressions.Single(property => property.abbr == "uvc");
            Assert.Equal(-1, voice.SelectedOption);
            Assert.Contains("2", voice.OptionPlaceholder);
            Assert.Equal(1, UTVControls.From(Current().Clone()).Voice);
            var row = inspector.GetVisualDescendants().OfType<NotePropertyExpression>()
                .Single(control => control.DataContext == voice);
            row.comboBox.IsDropDownOpen = true;
            Dispatcher.UIThread.RunJobs();
            row.comboBox.SetCurrentValue(ComboBox.SelectedIndexProperty, 0);
            row.comboBox.IsDropDownOpen = false;
            Assert.Null(UTVControls.Read(Current(), "uvc"));
            manager.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, UTVControls.From(Current()).Voice);
            Assert.Equal(-1, voice.SelectedOption);
            UtvProject.SaveExisting(path, manager.Project);
            Formats.LoadProject([path]);
            Assert.Equal(1, UTVControls.From(Current()).Voice);
            manager.Redo();
            Assert.Null(UTVControls.Read(Current(), "uvc"));
            manager.Undo();
            Assert.Equal(1, UTVControls.From(Current().Clone()).Voice);
        } finally {
            window.Close();
            manager.ExecuteCmd(new LoadProjectNotification(previous));
            SingerManager.Inst.Singers.Remove(singer.Id);
            directory.Delete(true);
        }
    }

    [AvaloniaFact]
    public void VocalInspectorMapsAudibleStylesPreservesStoredMarkersAndResetsAsOneEdit() {
        using var dispatcher = TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var directory = Directory.CreateTempSubdirectory("utv-inspector-");
        var previous = DocManager.Inst.Project;
        var window = new Window { Width = 330, Height = 620 };
        try {
            var singer = new UTVSinger(UTVSinger.Save(directory.FullName, "test", "test", "", Pixel(), Pixel(),
                [new ExtractedVoice("Soft", Parameter(1)), new ExtractedVoice("Power", Parameter(2))], false));
            var project = Ustx.Create();
            var track = project.tracks[0];
            track.Singer = singer;
            track.RendererSettings.Validate(track);
            var part = new UVoicePart { trackNo = 0, Duration = 1920 };
            var note = project.CreateNote(60, 0, 480);
            var other = project.CreateNote(62, 480, 480);
            note.phonemeExpressions.Add(new UExpression(UTVControls.ByName["uvs"]) { value = 2, index = 0 });
            note.phonemeExpressions.Add(new UExpression(UTVControls.ByName["uvl"]) { value = 2, index = 0 });
            note.phonemeExpressions.Add(new UExpression(UTVControls.ByName["uvx"]) { value = 1, index = 0 });
            note.phonemeExpressions.Add(new UExpression(UTVControls.ByName["uvt"]) { value = 36 });
            other.phonemeExpressions.Add(new UExpression(singer.VoiceSelector) { value = 1, index = 0 });
            other.tuning = 22;
            part.notes.Add(note);
            part.notes.Add(other);
            project.parts.Add(part);
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            var inspector = new NotePropertiesControl();
            using var model = (NotePropertiesViewModel)inspector.DataContext!;
            window.Content = inspector;
            window.Show();
            DocManager.Inst.ExecuteCmd(new LoadPartNotification(part, project, 0));
            var selection = new NoteSelectionViewModel();
            selection.Add(note);
            MessageBus.Current.SendMessage(new NotesSelectionEvent(selection));
            Dispatcher.UIThread.RunJobs();
            Assert.True(model.IsVocal);
            Assert.True(model.CanResetPerformance);
            var generate = inspector.FindControl<Button>("GeneratePitchButton")!;
            Assert.True(generate.IsVisible && generate.IsEnabled);
            inspector.ShowPitchResult(part, 15);
            Assert.Contains("15", inspector.FindControl<TextBlock>("PitchEditStatus")!.Text);
            Assert.Equal(singer.Capabilities.NoteKeys, model.Expressions.Select(property => property.abbr));
            Assert.Equal(36, model.Expressions.Single(property => property.abbr == "uvt").Value);
            var level = model.Expressions.Single(property => property.abbr == "uvl");
            Assert.Equal(3, level.Options.Count);
            Assert.Equal(new[] { 1, 0, 3 }, Enumerable.Range(0, 3).Select(level.OptionValue));
            Assert.Equal(1, level.SelectedOption);
            Assert.Null(level.OptionPlaceholder);
            Assert.Equal(2, UTVControls.From(note).Layer);
            var levelRow = inspector.GetVisualDescendants().OfType<NotePropertyExpression>()
                .Single(control => control.DataContext == level);
            levelRow.comboBox.IsDropDownOpen = true;
            Dispatcher.UIThread.RunJobs();
            levelRow.comboBox.SetCurrentValue(ComboBox.SelectedIndexProperty, 0);
            Assert.Equal(1, UTVControls.From(note).Layer);
            levelRow.comboBox.SetCurrentValue(ComboBox.SelectedIndexProperty, 2);
            Assert.Equal(3, UTVControls.From(note).Layer);
            levelRow.comboBox.SetCurrentValue(ComboBox.SelectedIndexProperty, 1);
            levelRow.comboBox.IsDropDownOpen = false;
            Assert.Null(UTVControls.Read(note, "uvl"));
            DocManager.Inst.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, UTVControls.From(note).Layer);
            Assert.Equal(1, level.SelectedOption);
            var style = model.Expressions.Single(property => property.abbr == "uvs");
            Assert.Equal(3, style.Options.Count);
            Assert.Equal(-1, style.SelectedOption);
            Assert.False(string.IsNullOrWhiteSpace(style.OptionPlaceholder));
            Assert.Equal(2, UTVControls.From(note).Style);
            var row = inspector.GetVisualDescendants().OfType<NotePropertyExpression>()
                .Single(control => control.DataContext == style);
            row.comboBox.IsDropDownOpen = true;
            Dispatcher.UIThread.RunJobs();
            row.comboBox.SetCurrentValue(ComboBox.SelectedIndexProperty, 1);
            Assert.Equal(4, UTVControls.From(note).Style);
            row.comboBox.SetCurrentValue(ComboBox.SelectedIndexProperty, 2);
            row.comboBox.IsDropDownOpen = false;
            Assert.Equal(5, UTVControls.From(note).Style);
            Assert.Equal(0, UTVControls.From(other).Style);
            selection.Add(other);
            MessageBus.Current.SendMessage(new NotesSelectionEvent(selection));
            Dispatcher.UIThread.RunJobs();
            var reset = inspector.GetVisualDescendants().OfType<Button>().Single(button =>
                button.Content as string == OpenUtau.App.ThemeManager.GetString("utvocal.resetperformance"));
            Assert.True(reset.IsEnabled);
            reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(0, UTVControls.From(note).Tension);
            Assert.Equal(0, UTVControls.From(note).Layer);
            Assert.Equal(0, UTVControls.From(note).Style);
            Assert.Equal(1, UTVControls.From(note).Tail);
            Assert.Equal(0, UTVControls.From(other).Voice);
            Assert.Equal(22, other.tuning);
            Assert.False(model.CanResetPerformance);
            Assert.Null(DocManager.Inst.ActiveUndoGroup);
            DocManager.Inst.Undo();
            Assert.Equal(36, UTVControls.From(note).Tension);
            Assert.Equal(2, UTVControls.From(note).Layer);
            Assert.Equal(5, UTVControls.From(note).Style);
            Assert.Equal(1, UTVControls.From(other).Voice);
            DocManager.Inst.Undo();
            Assert.Equal(2, UTVControls.From(note).Style);
            Assert.Equal(1, UTVControls.From(note).Tail);
        } finally {
            window.Close();
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(previous));
            directory.Delete(true);
        }
    }
}
