using System;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.Views;
using OpenUtau.App.ViewModels;
using OpenUtau.Core.UTVocal;
using OpenUtau.Core.Ustx;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.App;

public partial class UTVocalTests {
    [AvaloniaFact]
    public void VocalCatalogueOpensPackageAndReturnsToClassicWithoutMisleadingOtoSettings() {
        using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var folder = Directory.CreateTempSubdirectory("utv-catalogue-");
        var window = new Window { Width = 840, Height = 560 };
        try {
            var bank = new UTVSinger(UTVSinger.Save(folder.FullName, "test", "Singer", "Notes", Pixel(), Pixel(),
                [new ExtractedVoice("Soft", Parameter(1)), new ExtractedVoice("Cute", Parameter(2))], false));
            var classic = new ResourceCenterTests.Singer("Classic");
            using var vm = new SingersViewModel(new USinger[] { bank, classic }, selectFirst: false);
            var page = new SingersDialog { DataContext = vm };
            page.ShowCatalogue();
            window.Content = page;
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.Null(vm.Singer);
            Assert.Equal(0, classic.LoadCalls);
            var list = page.FindControl<ListBox>("CatalogueList")!;
            Assert.False(page.FindControl<Button>("WriteSelection")!.IsEnabled);
            list.SelectedItem = bank;
            Dispatcher.UIThread.RunJobs();
            Assert.True(page.FindControl<Button>("WriteSelection")!.IsEnabled);
            Assert.False(page.FindControl<Button>("ConvertSelection")!.IsVisible);
            list.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("dialogAction") && b.DataContext == bank)
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Same(bank, vm.Singer);
            Assert.True(page.FindControl<Border>("VocalBankSurface")!.IsEffectivelyVisible);
            Assert.False(page.FindControl<Button>("SingerOptions")!.IsEffectivelyVisible);
            Assert.False(page.FindControl<Button>("OtoTab")!.IsEffectivelyVisible);
            Assert.False(page.FindControl<DataGrid>("OtoGrid")!.IsEffectivelyVisible);
            Assert.Equal(bank.Capabilities.DisplayName, page.FindControl<TextBlock>("VocalBankEngine")!.Text);
            var voices = page.FindControl<TextBlock>("VocalBankVoices")!.Text!;
            Assert.Contains("Soft", voices);
            Assert.Contains("Cute", voices);
            Assert.Equal("Notes", vm.VocalBank!.Description);
            Assert.Empty(vm.Otos);
            var previous = vm.VocalBank;
            vm.RecheckVocalBank();
            Assert.NotSame(previous, vm.VocalBank);
            vm.Singer = classic;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, classic.LoadCalls);
            Assert.Null(vm.VocalBank);
            Assert.Single(vm.Otos);
            Assert.False(page.FindControl<Border>("VocalBankSurface")!.IsVisible);
            Assert.True(page.FindControl<Button>("OtoTab")!.IsEffectivelyVisible);
        } finally {
            window.Close();
            folder.Delete(true);
        }
    }
}
