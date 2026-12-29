using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using ReactiveUI;
using Serilog;

namespace OpenUtau.App.Views;

public sealed record UtvMediaRow(string Name, string Hash, string Identity, string Usage);

public partial class UtvMediaDialog : WorkspaceToolView {
    readonly UProject project;
    UtvMediaRepair? repair;
    CancellationTokenSource? operation;

    static string T(string key, params object[] values) =>
        string.Format(ThemeManager.GetString("media." + key), values);

    public UtvMediaDialog() : this(new UProject()) { }

    internal UtvMediaDialog(UProject project) {
        this.project = project;
        InitializeComponent();
        Refresh();
    }

    void Refresh() {
        repair = UtvMediaRepair.Inspect(project);
        var missing = repair?.Missing ?? [];
        Summary.Text = missing.Count == 0 ? T("summary.clear") : T("summary", missing.Count, missing.Sum(w => w.Active));
        Hint.Text = T("hint");
        Complete.IsVisible = missing.Count == 0;
        Complete.Text = repair == null ? T("unavailable") : T("complete");
        Actions.IsVisible = missing.Count > 0;
        MissingList.ItemsSource = missing.Select(row => new UtvMediaRow(
            string.IsNullOrWhiteSpace(row.Name) || row.Name == row.Hash ? T("untitled") : row.Name,
            row.Hash, $"SHA-256  {row.Hash[..12]}…",
            row.Active == 0 ? T("history", row.Retained) :
                row.Retained == 0 ? T("active", row.Active) : T("both", row.Active, row.Retained))).ToList();
    }

    async void OnFiles(object? sender, RoutedEventArgs e) {
        try {
            var files = await FilePicker.OpenFiles(WindowHost, "media.files", null, FilePickerFileTypes.All);
            if (files is { Length: > 0 }) await RestoreAsync(files);
        } catch (Exception ex) { ReportError(ex); }
    }

    async void OnFolder(object? sender, RoutedEventArgs e) {
        try {
            var folder = await FilePicker.OpenFolder(WindowHost, "media.folder", null);
            if (folder != null) await RestoreAsync([], folder);
        } catch (Exception ex) { ReportError(ex); }
    }

    async void OnRescan(object? sender, RoutedEventArgs e) => await RestoreAsync([]);

    internal async Task RestoreAsync(string[] files, string? folder = null) {
        if (IsClosed || operation != null || repair == null || DocManager.Inst.Project != project) return;
        if (!repair.IsCurrent) {
            Refresh();
            Feedback.Text = T("changed");
            return;
        }
        using var stop = operation = new CancellationTokenSource();
        Actions.IsEnabled = false;
        Busy.IsVisible = Busy.IsIndeterminate = true;
        Feedback.Text = T("busy");
        Dismiss.Content = ThemeManager.GetString("button.cancel");
        try {
            var result = folder == null ? await repair.RepairAsync(files, stop.Token)
                : await repair.RepairFolderAsync(folder, stop.Token);
            if (IsClosed || DocManager.Inst.Project != project) return;
            foreach (var clip in result.Active) {
                MessageBus.Current.SendMessage(new PartRefreshEvent(clip));
                _ = RedrawAsync(project, clip);
            }
            Feedback.Text = (result.Matched > 0 ? T("found", result.Matched) : T("none")) +
                (result.Conflicts > 0 ? "  " + T("conflicts", result.Conflicts) : "") +
                (result.Unreadable > 0 ? "  " + T("unreadable", result.Unreadable) : "") +
                (result.DecodeErrors > 0 ? "  " + T("decode", result.DecodeErrors) : "");
        } catch (OperationCanceledException) when (stop.IsCancellationRequested) {
            if (!IsClosed) Feedback.Text = T("canceled");
        } catch (Exception error) {
            ReportError(error);
        } finally {
            operation = null;
            if (!IsClosed && DocManager.Inst.Project == project) {
                Busy.IsVisible = Busy.IsIndeterminate = false;
                Dismiss.Content = T("close");
                Actions.IsEnabled = true;
                Refresh();
            }
        }
    }

    static async Task RedrawAsync(UProject project, UWavePart clip) {
        try {
            if (clip.Peaks != null) await clip.Peaks;
            if (DocManager.Inst.Project == project && project.parts.Contains(clip))
                MessageBus.Current.SendMessage(new PartRedrawEvent(clip));
        } catch (Exception error) { Log.Warning(error, "Could not rebuild restored waveform"); }
    }

    void ReportError(Exception error) {
        Log.Error(error, "Could not restore UTV media");
        if (!IsClosed) Feedback.Text = T("error", error.Message);
    }

    void OnDismiss(object? sender, RoutedEventArgs e) => RequestClose();
    internal override void RequestClose() {
        if (operation != null) operation.Cancel();
        else Close();
    }
    protected override void OnClosed(EventArgs e) {
        operation?.Cancel();
        base.OnClosed(e);
    }
}

public partial class MainWindow {
    void UpdateMediaStatus() {
        if (shellDisposed) return;
        int count = UtvMediaRepair.OfflineCount(DocManager.Inst.Project);
        MissingMediaButton.IsVisible = count != 0;
        MissingMediaText.Text = string.Format(ThemeManager.GetString("media.offline"), count);
    }

    async void OnFindMedia(object? sender, RoutedEventArgs args) => await FindMediaAsync();

    internal async Task FindMediaAsync() {
        if (shellDisposed || ToolDialogHost.IsBlocking || Home != null || renderTool?.IsRendering == true ||
                PlaybackManager.Inst.IsRecording) return;
        try {
            FinishPartEdit();
            if (DocManager.Inst.HasOpenUndoGroup) return;
            if (viewModel.PlaybackViewModel.IsPlaying) PlaybackManager.Inst.PausePlayback();
            await new UtvMediaDialog(DocManager.Inst.Project).ShowDialog(this);
        } catch (Exception error) {
            if (!shellDisposed) await MessageBox.ShowError(this, error);
        } finally { UpdateMediaStatus(); }
    }
}
