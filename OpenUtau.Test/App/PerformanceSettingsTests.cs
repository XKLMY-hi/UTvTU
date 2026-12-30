#nullable enable
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using OpenUtau.App;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Newtonsoft.Json;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.App;

public sealed partial class StudioHomeTests {
    [AvaloniaTheory]
    [InlineData(800, 440)]
    [InlineData(1440, 880)]
    public void PerformanceSettingsSearchExpandsAdvancedOptionsAndRestoresManualDisclosure(int width, int height) {
        var view = new PreferencesView { DataContext = new PreferencesViewModel() };
        var window = new Window { Width = width, Height = height, Content = view };
        void Layout() {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
        try {
            window.Show();
            view.ShowDefaultPage();
            Click(view.NavRender);
            Layout();
            Assert.False(view.OnnxDetails.IsExpanded);
            var button = view.OnnxDetails.GetVisualDescendants().OfType<ToggleButton>()
                .Single(item => item.Name == "PART_ToggleButton");
            button.IsChecked = true;
            Layout();
            Assert.True(view.OnnxDetails.IsExpanded);
            Assert.False(view.RenderThreadsDetails.IsExpanded);
            string key = ThemeManager.GetString("prefs.rendering.threads.numthreads");
            view.SettingsSearch.Focus();
            view.SettingsSearch.Text = key;
            Layout();
            Assert.True(view.SettingsSearch.IsFocused);
            Assert.True(view.RenderThreadsDetails.IsExpanded);
            var match = view.RenderThreadsDetails.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == key);
            Assert.True(match.IsEffectivelyVisible);
            var point = match.TranslatePoint(default, view.SettingsScroll)!.Value;
            Assert.InRange(point.Y, -1, view.SettingsScroll.Bounds.Height - match.Bounds.Height + 1);
            view.SettingsSearch.Text = "";
            Layout();
            Assert.True(view.OnnxDetails.IsExpanded);
            Assert.False(view.RenderThreadsDetails.IsExpanded);
            view.SettingsSearch.Text = ThemeManager.GetString("prefs.appearance.playbacknotebounce");
            Layout();
            Assert.True(view.PianoDisplayDetails.IsExpanded && view.PageAppearance.IsVisible);
            view.SettingsSearch.Text = ThemeManager.GetString("prefs.vst.title");
            Layout();
            Assert.True(view.PagePlugins.IsVisible && view.VstPathsDetails.IsExpanded);
            Assert.True(view.NewVstPath.IsEffectivelyVisible);
            view.NewVstPath.Text = "test draft";
            view.SettingsSearch.Text = "utvtu-no-such-setting";
            Layout();
            Assert.True(view.SettingsNoResults.IsVisible);
            view.ShowPlugIns();
            Layout();
            Assert.False(view.VstPathsDetails.IsExpanded);
            Assert.Equal("test draft", view.NewVstPath.Text);
            Assert.True(view.OnnxDetails.IsExpanded);
        } finally {
            window.Close();
            view.ReleaseSession();
        }
    }

    [AvaloniaFact]
    public void PerformanceSettingsPersistAndFeedTheOpenEditorWithoutRewritingExistingNotes() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var project = Doc.Project;
        var part = vm.StartInstrumentPart(PianoSource, 0, project.tracks[0], notes: [
            new() { Key = 48, Length = 240, Velocity = 75, Channel = 2 }
        ])!;
        var existing = part.notes.Single();
        Doc.SearchAllLegacyPlugins();
        using var piano = new PianoRoll(new PianoRollViewModel());
        piano.InitializePianoRollWindowAsync();
        var roll = piano.ViewModel.NotesViewModel;
        Preferences.Default.MidiInput = "37 · Unplugged test device";
        var session = new PreferencesViewModel();
        var view = new PreferencesView { DataContext = session };
        var window = new Window { Width = 940, Height = 600, Content = view };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        try {
            window.Show();
            view.ShowDefaultPage();
            Doc.ExecuteCmd(new LoadPartNotification(part, project, 0));
            Layout();
            Assert.True(roll.IsInstrument);
            Assert.True(view.MidiUnavailable.IsVisible);
            Assert.Equal(Preferences.Default.MidiInput, view.MidiInput.SelectedItem);
            view.ScoreCountInSwitch.IsChecked = false;
            view.ScoreClickSwitch.IsChecked = true;
            view.ScoreQuantizeSwitch.IsChecked = true;
            Click(view.NavEditor);
            Layout();
            Assert.True(view.NoteVelocity.IsEffectivelyVisible);
            view.NoteVelocity.Value = 81;
            view.NoteChannel.SelectedIndex = 6;
            view.AuditionNotesSwitch.IsChecked = false;
            Layout();
            Assert.False(roll.PlayTone);
            roll.PlayTone = true;
            Layout();
            Assert.True(view.AuditionNotesSwitch.IsChecked);
            Click(view.NavRender);
            Layout();
            Assert.True(view.RealtimeInstrumentExportSwitch.IsEffectivelyVisible);
            view.RealtimeInstrumentExportSwitch.IsChecked = false;
            Click(view.NavPlugins);
            view.CheckVstAtStartupSwitch.IsChecked = false;
            Layout();
            view.ReleaseSession();
            var saved = JsonConvert.DeserializeObject<Preferences.SerializablePreferences>(
                File.ReadAllText(PathManager.Inst.PrefsFilePath))!;
            Assert.Equal((81, 7), (saved.InstrumentVelocity, saved.InstrumentChannel));
            Assert.False(saved.ScoreCountIn || saved.RealtimeInstrumentExport || saved.CheckVstAtStartup);
            Assert.True(saved.ScoreClick && saved.ScoreQuantize);
            Assert.Equal("37 · Unplugged test device", saved.MidiInput);

            window.Content = piano;
            Layout();
            Click(piano.ScoreRecord);
            Layout();
            Assert.Equal(0, piano.ScoreInput.SelectedIndex);
            Assert.False(piano.ScoreCountIn.IsChecked);
            Assert.True(piano.ScoreClick.IsChecked);
            Assert.True(piano.ScoreQuantize.IsChecked);
            Assert.Equal(saved.MidiInput, Preferences.Default.MidiInput);
            Click(piano.ScoreRecord);
            roll.SelectNote(existing);
            roll.InsertNote();
            Assert.Equal((81, 7), (part.notes.Last().Playing.Velocity, part.notes.Last().Playing.Channel));
            Assert.Equal((75, 2), (existing.Playing.Velocity, existing.Playing.Channel));
            Doc.Undo();
            Assert.Same(existing, Assert.Single(part.notes));
        } finally {
            window.Close();
            view.ReleaseSession();
        }
    }

    [AvaloniaFact]
    public async Task PerformanceSettingsPreserveManualScansAndSafelyResolveRenumberedMidiDevices() {
        Preferences.Default.CheckVstAtStartup = false;
        int scans = 0;
        using var library = new PluginBrowserViewModel(() => [], () => ++scans);
        await library.RefreshAtStartupAsync(_ => { ++scans; return Task.CompletedTask; });
        Assert.Equal(0, scans);
        await library.RescanInBackgroundAsync();
        Assert.Equal(1, scans);
        Assert.Equal(0, PerformanceDefaults.FindInput(["Keys"], "2 · Synth"));
        Assert.Equal(1, PerformanceDefaults.FindInput(["Keys", "1 · Synth"], "2 · Synth"));
        Assert.Equal(0, PerformanceDefaults.FindInput(["Keys", "1 · Synth", "2 · Synth"], "3 · Synth"));
        Assert.Equal(2, PerformanceDefaults.FindInput(["Keys", "1 · Synth", "2 · Synth"], "2 · Synth"));
        Preferences.Default.InstrumentVelocity = 300;
        Preferences.Default.InstrumentChannel = -10;
        Assert.Equal(new NotePerformance { Velocity = 127, Channel = 1 }, PerformanceDefaults.NewNote);
    }
}
