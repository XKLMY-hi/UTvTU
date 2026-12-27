using System;
using System.IO;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Views;

public partial class MainWindow {
    internal static bool IsSingleMidi(string[] paths) => paths.Length == 1 &&
        Path.GetExtension(paths[0]).ToLowerInvariant() is ".mid" or ".midi";

    // Preserve the existing vocal parser for scores. Instrument notes remain polyphonic and are
    // held outside the project until the user actually freezes a sound.
    internal async Task OpenMidiAsync(string path, MidiEntry entry) {
        if (shellDisposed || ToolDialogHost.HasDialogs || renderTool?.IsRendering == true) return;
        var doc = DocManager.Inst;
        var project = doc.Project;
        var origin = Math.Max(0, doc.playPosTick);
        var chooser = new MidiDestinationDialog(path, entry);
        await chooser.ShowDialog(this);
        if (shellDisposed || doc.Project != project) return;
        switch (chooser.Destination) {
            case MidiDestination.Instrument:
                var notes = await Task.Run(() => UInstrumentClip.ImportMidi(path, project.resolution));
                if (shellDisposed || doc.Project != project) return;
                if (notes.Count == 0) throw new InvalidDataException(ThemeManager.GetString("instrument.empty"));
                if (await EditInstrumentAsync(null, start: origin, notes: notes) != null) {
                    HideWelcome();
                    viewModel.ViewSwitcher.SwitchToWorkspace();
                }
                break;
            case MidiDestination.VocalTracks:
                await ImportProjectTracks([path]);
                if (!shellDisposed && doc.Project == project) ValidateTracksVoiceColor();
                break;
            case MidiDestination.VocalProject:
                if (await CanReplaceSession()) viewModel.OpenProject([path]);
                break;
        }
    }
}
