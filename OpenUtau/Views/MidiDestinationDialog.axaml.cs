using System.IO;
using Avalonia.Interactivity;
using OpenUtau.App.Controls;

namespace OpenUtau.App.Views;

internal enum MidiEntry { Open, Import, Drop }
internal enum MidiDestination { Cancel, Instrument, VocalTracks, VocalProject }

public partial class MidiDestinationDialog : WorkspaceToolView {
    internal MidiDestination Destination { get; private set; }

    public MidiDestinationDialog() => InitializeComponent();

    internal MidiDestinationDialog(string file, MidiEntry entry) : this() {
        FileName.Text = Path.GetFileName(file);
        AsVoice.IsVisible = VoiceHint.IsVisible = entry != MidiEntry.Open;
        AsProject.IsVisible = ProjectHint.IsVisible = entry != MidiEntry.Import;
    }

    void Select(MidiDestination choice) {
        Destination = choice;
        Close();
    }

    void ChooseInstrument(object? sender, RoutedEventArgs args) => Select(MidiDestination.Instrument);
    void ChooseVoice(object? sender, RoutedEventArgs args) => Select(MidiDestination.VocalTracks);
    void ChooseProject(object? sender, RoutedEventArgs args) => Select(MidiDestination.VocalProject);
    void Cancel(object? sender, RoutedEventArgs args) => Close();
}
