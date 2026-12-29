using System;
using System.Threading.Tasks;
using Avalonia.Interactivity;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Views;

public partial class MainWindow {
    async void OpenVoiceRecorder(object? sender, RoutedEventArgs e) => await RecordVoiceOnTrackAsync(null);

    internal async Task RecordVoiceOnTrackAsync(UTrack? target) {
        var project = DocManager.Inst.Project;
        if (shellDisposed || ToolDialogHost.HasDialogs || renderTool?.IsRendering == true ||
            PlaybackManager.Inst.IsRecording || target != null && !project.tracks.Contains(target)) return;
        FinishPartEdit();
        pianoRoll?.CancelActiveInput();
        ++pianoRollOpenGeneration;
        try {
            var dialog = new VoiceRecorderDialog(project, target, VoiceInputDevice.List);
            await dialog.ShowDialog(this);
            if (shellDisposed || project != DocManager.Inst.Project) return;
            if (dialog.CommittedPart is { } result && project.parts.Contains(result)) {
                viewModel.TracksViewModel.DeselectParts();
                viewModel.TracksViewModel.SelectPart(result);
            }
        } catch (Exception error) {
            if (!shellDisposed) await MessageBox.ShowError(this, error);
        }
    }
}
