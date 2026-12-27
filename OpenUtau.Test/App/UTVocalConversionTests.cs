using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.Core.UTVocal;
using Xunit;

namespace OpenUtau.Test.App;

public partial class UTVocalTests {
    [Fact]
    public void VoiceGroupsValidateBeforeStartingAConverter() {
        var engine = UTVEngines.Default;
        var soft = new VoiceGroup("Soft", "soft", "", "");
        var same = new VoiceGroup("Power", "SOFT/", "", "");
        Assert.Equal(new VoiceGroupIssue(VoiceGroupError.Duplicate, 2), UTVImport.CheckGroups([soft, same], engine));
        Assert.Equal(new VoiceGroupIssue(VoiceGroupError.Name, 2), UTVImport.CheckGroups([soft, same with { Name = " " }], engine));
        Assert.Null(UTVImport.CheckGroups([soft, same with { Suffix = "_P" }], engine));
        Assert.Equal(new VoiceGroupIssue(VoiceGroupError.Count, 0), UTVImport.CheckGroups([], engine));
        Assert.Throws<ArgumentException>(() => {
            _ = UTVImport.ExtractAsync(engine.Version, "missing", [soft, same], _ => { }, CancellationToken.None);
        });
    }

    [AvaloniaFact]
    public async Task ConversionRechecksRuntimeAndHighlightsInvalidMappingWithoutLeavingForm() {
        var directory = Directory.CreateTempSubdirectory("utv-input-");
        File.WriteAllText(Path.Combine(directory.FullName, "oto.ini"), "");
        Directory.CreateDirectory(Path.Combine(directory.FullName, "soft"));
        File.WriteAllText(Path.Combine(directory.FullName, "soft", "oto.ini"), "");
        bool installed = false;
        var dialog = new UTVConvertDialog(new ClassicStub(directory.FullName), inspect: _ =>
            new UTVEngineStatus(true, "cpu", null, installed ? null : "missing convert.py"));
        try {
            dialog.Show();
            T Find<T>(string name) where T : Control => dialog.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);
            var add = Find<Button>("AddVoice");
            var start = Find<Button>("StartConversion");
            var status = Find<TextBlock>("RuntimeProblem");
            var check = Find<Button>("RecheckRuntime");
            for (int i = 0; !add.IsEnabled && i < 100; i++) {
                await Task.Delay(10);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.True(add.IsEnabled);
            Assert.False(start.IsEnabled);
            Assert.Contains("convert.py", status.Text);
            installed = true;
            check.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(status.IsVisible);
            Assert.True(start.IsEnabled);
            add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.False(start.IsEnabled);
            var invalid = Find<TextBlock>("MappingError");
            Assert.True(invalid.IsVisible);
            Assert.Contains("2", invalid.Text);
            var folders = dialog.GetVisualDescendants().OfType<ComboBox>()
                .Where(c => c.ItemsSource is string[] items && items.Contains("soft")).ToArray();
            Assert.Equal(2, folders.Length);
            folders[1].SelectedItem = "soft";
            Dispatcher.UIThread.RunJobs();
            Assert.False(invalid.IsVisible);
            Assert.True(start.IsEnabled);
        } finally {
            dialog.Close();
            directory.Delete(true);
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConvertedSingerRequiresExplicitChoice(bool choose) {
        var directory = Directory.CreateTempSubdirectory("utv-conversion-");
        var dialog = new UTVConvertDialog(new ClassicStub(), "Use singer");
        try {
            var bank = new UTVSinger(UTVSinger.Save(directory.FullName, "test", "test", "", Pixel(), Pixel(),
                [new ExtractedVoice("Soft", Parameter(1))], false));
            dialog.Show();
            dialog.PresentSaved(bank.Name, bank);
            var use = dialog.GetVisualDescendants().OfType<Button>().Single(c => c.Name == "StartConversion");
            Assert.Equal("Use singer", use.Content);
            Assert.Null(dialog.ChosenSinger);
            if (choose) use.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            else dialog.RequestClose();
            Assert.True(dialog.IsClosed);
            Assert.Same(choose ? bank : null, dialog.ChosenSinger);
        } finally {
            dialog.Close();
            directory.Delete(true);
        }
    }
}
