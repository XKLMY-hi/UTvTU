#nullable enable
using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.App;

public sealed partial class StudioHomeTests {
    [AvaloniaFact]
    public void InstrumentLibraryPresentsRealNamesAndVendors() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1366, Height = 800 };
        try {
            window.Show();
            Click(window.FindControl<Button>("MidiTab")!);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var row = window.FindControl<Grid>("MidiPanel")!.GetVisualDescendants().OfType<Button>()
                .Single(x => x.DataContext is VstPluginItem e && e.Uid == BuiltinInstruments.Piano);
            var text = row.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).ToArray();
            Assert.Contains(text, t => t.Text == "Studio Piano" && t.Bounds.Width > 50);
            Assert.Contains(text, t => t.Text?.Contains("UTvTU") == true && t.Bounds.Height > 8);
            Assert.DoesNotContain(text, t => t.Text?.Contains("Avalonia.Controls") == true);
            Assert.Equal("Synth", StudioInstruments.DisplayName(" ", @"D:\Plugins\Synth.vst3\", "placeholder"));
            Assert.Equal("Grand", StudioInstruments.DisplayName(" Grand ", null, "uid"));
        } finally { CloseTestShell(window); }
    }
}
