#nullable enable
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Theming;
using Xunit;

namespace OpenUtau.Test.App;

[Collection("WorkspaceSession")]
public sealed class NextVoiceToolTests {
    [Fact]
    public void ImportKeepsBlankFieldsAndSkipsUnrecognizedTones() {
        var rows = new[] { new VoiceColorRow(60, "p", "s"), new VoiceColorRow(61, "p", "s") };
        using var data = new StringReader(
            $"bad row\nunknown\tA\tB\n{rows[0].Tone}\tnew \t\n{rows[1].Tone.ToLowerInvariant()}\t\t_S\n");
        EditSubbanksDialog.ImportMap(data, rows);
        Assert.Equal(("new ", string.Empty), (rows[0].Prefix, rows[0].Suffix));
        Assert.Equal((string.Empty, "_S"), (rows[1].Prefix, rows[1].Suffix));
    }

    private sealed class InterruptedReader(string firstLine) : TextReader {
        bool started;
        public override string ReadLine() {
            if (started) throw new IOException();
            started = true;
            return firstLine;
        }
    }

    [Fact]
    public void FailedImportLeavesExistingMappingIntact() {
        var row = new VoiceColorRow(60, "p", "s");
        using var data = new InterruptedReader($"{row.Tone}\tnew\t");
        Assert.Throws<IOException>(() => EditSubbanksDialog.ImportMap(data, new[] { row }));
        Assert.Equal(("p", "s"), (row.Prefix, row.Suffix));
    }

    [AvaloniaFact]
    public void ModelActionsAreReachableAndReflectTheInstalledModels() {
        var tool = new TranscribeDialog();
        var window = new Window { Width = 500, Height = 360, Content = tool };
        try {
            window.Show();
            foreach (bool available in new[] { false, true }) {
                tool.DataContext = new {
                    RmvpeAvailable = available, GameAvailable = available, SomeAvailable = available,
                    GameOptionsVisible = false, CanRun = available, PredictPitd = false
                };
                Dispatcher.UIThread.RunJobs();
                var actions = tool.GetVisualDescendants().OfType<Button>().Where(b => b.Tag is string).ToArray();
                Assert.Equal(new[] { "game", "some", "rmvpe" }, actions.Select(b => b.Tag));
                Assert.All(actions, button => {
                    Assert.Equal(!available, button.IsVisible);
                    Assert.True(button.Focusable);
                });
                Assert.Equal(available, tool.FindControl<CheckBox>("RmvpeCheck")!.IsVisible);
                Assert.Equal(available, tool.FindControl<Button>("OkButton")!.IsEnabled);
            }
        } finally { window.Close(); }
    }

    [AvaloniaFact]
    public void ShortViewportsKeepVoiceToolActionsInsideTheHost() {
        foreach (var tool in new WorkspaceToolView[] {
            new DsScriptExportDialog(), new SingerPublishDialog(), new EditSubbanksDialog(),
            new TranscribeDialog(), new SingerSetupDialog(), new MergeVoicebankDialog()
        }) {
            tool.Width = tool.Height = double.NaN;
            var window = new Window { Width = 420, Height = 300, Content = tool };
            try {
                WorkspaceTheme.Attach(window, tool);
                window.Show();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var primary = tool.GetVisualDescendants().OfType<Button>()
                    .First(b => b.Classes.Contains("primary") && b.Classes.Contains("dialogAction") && b.IsEffectivelyVisible);
                Assert.Equal(34, primary.Bounds.Height);
                var point = primary.TranslatePoint(default, window)!.Value;
                Assert.InRange(point.Y, 0, window.Bounds.Height - primary.Bounds.Height + .5);
                Assert.InRange(point.X, 0, window.Bounds.Width - primary.Bounds.Width + .5);
            } finally { window.Close(); }
        }
    }
}
