#nullable enable
using System;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Test.App;

[Collection("WorkspaceSession")]
public sealed class NextNoteDefaultsTests {
    [AvaloniaFact]
    public void OpeningAndDismissingTheToolDoesNotWritePresets() {
        int writes = 0;
        var settings = new NotePresets.SerializableNotePresets { DefaultPitchShape = PitchPointShape.sp };
        var model = new NoteDefaultsViewModel(settings, () => writes++, () => Assert.Fail("No preset changed"));
        var tool = new NoteDefaultsDialog(model);
        var window = new Window { Width = 620, Height = 400, Content = tool };
        try {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var picker = tool.FindControl<ComboBox>("PitchShapePicker")!;
            Assert.Equal(Enum.GetValues<PitchPointShape>().Length, picker.ItemCount);
            Assert.Equal((int)PitchPointShape.sp, picker.SelectedIndex);
            Assert.False(tool.FindControl<Button>("RemovePortamento")!.IsEnabled);
            Assert.False(tool.FindControl<Button>("RemoveVibrato")!.IsEnabled);
            tool.Close();
            Assert.Equal(0, writes);
        } finally { window.Close(); }
    }

    [AvaloniaFact]
    public void SliderGesturesUpdateLiveValuesAndWriteOnceAtClose() {
        int writes = 0;
        var settings = new NotePresets.SerializableNotePresets();
        var model = new NoteDefaultsViewModel(settings, () => writes++, () => Assert.Fail("No preset changed"));
        var tool = new NoteDefaultsDialog(model);
        for (int i = 1; i <= 96; ++i) model.CurrentVibratoIn = i;
        Assert.Equal(96, settings.DefaultVibrato.VibratoIn);
        Assert.Equal(4, settings.DefaultVibrato.VibratoOut);
        model.CurrentVibratoOut = 88;
        Assert.Equal(12, settings.DefaultVibrato.VibratoIn);
        Assert.Equal(88, settings.DefaultVibrato.VibratoOut);
        model.CurrentPitchShape = (int)PitchPointShape.i;
        model.CurrentPitchShape = -1;
        Assert.Equal(PitchPointShape.i, settings.DefaultPitchShape);
        model.DefaultLyric = "lu";
        Assert.Equal("lu", settings.DefaultLyric);
        Assert.Equal(0, writes);
        tool.Close();
        model.Flush();
        Assert.Equal(1, writes);
    }

    [AvaloniaFact]
    public void AddingAndRemovingAPresetUpdatesBothPickersImmediately() {
        int writes = 0, notifications = 0;
        var settings = new NotePresets.SerializableNotePresets();
        var model = new NoteDefaultsViewModel(settings, () => writes++, () => notifications++);
        var tool = new NoteDefaultsDialog(model);
        var window = new Window { Width = 620, Height = 400, Content = tool };
        try {
            window.Show();
            model.SaveVibratoPreset(" ");
            model.RemoveAppliedPortamentoPreset();
            model.SavePortamentoPreset(" Glide ");
            model.SaveVibratoPreset("Gentle");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, writes);
            Assert.Equal("Glide", Assert.Single(settings.PortamentoPresets).Name);
            Assert.Equal("Gentle", Assert.Single(settings.VibratoPresets).Name);
            foreach (var name in new[] { "RemovePortamento", "RemoveVibrato" }) {
                var button = tool.FindControl<Button>(name)!;
                Assert.True(button.IsEnabled);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.False(button.IsEnabled);
            }
            Assert.Empty(settings.PortamentoPresets);
            Assert.Empty(settings.VibratoPresets);
            Assert.Empty(model.PortamentoPresets);
            Assert.Empty(model.VibratoPresets);
            tool.Close();
            Assert.Equal(4, notifications);
            Assert.Equal(4, writes);
        } finally { window.Close(); }
    }
}
