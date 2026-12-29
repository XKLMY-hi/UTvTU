using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Views;

public partial class MainWindow {
    // One non-modal draft beside the vocal editor. The project, the editor
    // target and the arrangement selection are three separate lifetimes.
    WorkspaceToolView? clipEditor;
    bool resumeClipAfterMixer;
    AppSurface beforeClipMixer;

    UWavePart? ClipTarget => clipEditor switch {
        InstrumentDialog instrument => instrument.SourceClip,
        AudioClipDialog audio => audio.SourceClip,
        _ => null,
    };

    bool HasClipChanges => clipEditor switch {
        InstrumentDialog instrument => instrument.HasPendingEdits,
        AudioClipDialog audio => audio.HasPendingEdits,
        _ => false,
    };

    void OnReturnToClip(object? sender, RoutedEventArgs args) => RevealClipEditor();

    void RevealClipEditor() {
        if (shellDisposed || clipEditor == null) return;
        if (PreferencesHost.IsVisible && !PreferencesHost.TryLeavePage()) return;
        if (ToolWorkspaceHost.IsVisible) HideToolWorkspace();
        if (Home != null) ExitStudioHome();
        FinishPartEdit();
        pianoRoll?.CancelActiveInput();
        ++pianoRollOpenGeneration;
        viewModel.ViewSwitcher.ShowClipEditor(true);
        FitClipEditor();
        if (clipEditor is AudioClipDialog audio) audio.RefreshRange();
        UpdateDockTitle();
        clipEditor.Focus();
    }

    void MountClipEditor(WorkspaceToolView tool) {
        if (!ReferenceEquals(tool, clipEditor)) {
            if (clipEditor != null) {
                // All normal entries settle the old draft before constructing
                // this one. A re-entrant Opened event still cannot discard it.
                tool.Close();
                RevealClipEditor();
                return;
            }
            clipEditor = tool;
            if (tool is AudioClipDialog audio) audio.AttachToDock(viewModel.PlaybackViewModel.MovePlayPos);
            if (tool is InstrumentDialog instrument) instrument.AttachToDock();
            tool.Focusable = true;
            tool.Width = tool.Height = double.NaN;
            ClipEditorHost.Content = tool;
            ClipScroller.Offset = default;
            ClipTabTitle.Text = ThemeManager.GetString(tool is InstrumentDialog ? "studio.dock.midi" : "studio.dock.audio");
            ClipTab.IsVisible = true;
            tool.RemoveFromHost = UnmountClipEditor;
        }
        RevealClipEditor();
    }

    void FitClipEditor() {
        if (clipEditor == null || !viewModel.ViewSwitcher.ShowClip) return;
        var size = ClipPane.Bounds;
        if (size.Width < 40 || size.Height < 40) return;
        bool midi = clipEditor is InstrumentDialog;
        // A bounded editing canvas makes the piano roll consume the remaining
        // space. In a narrow window the outer scroller keeps every command reachable.
        double minWidth = midi ? 710 : 640, minHeight = midi ? 272 : 238;
        double w = size.Width - 24, h = size.Height - 16;
        if (w < minWidth) h -= 16;
        if (h < minHeight) w -= 16;
        clipEditor.Width = Math.Max(minWidth, w);
        clipEditor.Height = Math.Max(minHeight, h);
    }

    void UnmountClipEditor(WorkspaceToolView tool) {
        if (!ReferenceEquals(tool, clipEditor)) return;
        bool visible = viewModel.ViewSwitcher.ShowClip;
        clipEditor = null;
        resumeClipAfterMixer = false;
        ClipTab.IsVisible = false;
        ClipEditorHost.Content = null;
        viewModel.ViewSwitcher.ShowClipEditor(false);
        if (!visible || shellDisposed) return;
        if (viewModel.ViewSwitcher.ShowPianoRoll) pianoRoll?.Focus();
        else Focus();
    }

    void PauseClipInput() {
        if (clipEditor is InstrumentDialog instrument) instrument.PauseInput();
        if (clipEditor is AudioClipDialog audio) audio.StopAudition();
    }

    // Only a clean draft can be replaced directly. When the project is
    // different, the load notification also dismisses any obsolete host.
    bool CanOpenClip(UWavePart? target) {
        if (clipEditor == null) return true;
        if (target != null && ReferenceEquals(ClipTarget, target)) {
            RevealClipEditor();
            return false;
        }
        if (HasClipChanges) {
            RevealClipEditor();
            clipEditor.RequestClose();
            return false;
        }
        clipEditor.Close();
        return true;
    }

    async Task<bool> ConfirmSaveWithClip() {
        if (!HasClipChanges) return true;
        var draft = clipEditor;
        bool allow = await MessageBox.Show(this, ThemeManager.GetString("studio.dock.onlySaved"),
            ThemeManager.GetString("studio.dock.draft"), MessageBox.MessageBoxButtons.YesNo) == MessageBox.MessageBoxResult.Yes;
        if (!allow) RevealClipEditor();
        return allow && !shellDisposed && ReferenceEquals(draft, clipEditor);
    }

    bool DeferForClip() {
        if (!HasClipChanges) return false;
        RevealClipEditor();
        clipEditor?.RequestClose();
        return true;
    }

    bool ClipOwnsKey(KeyEventArgs args) {
        if (!ClipEditorHost.IsKeyboardFocusWithin) return false;
        if (args.Key == Key.Escape && args.KeyModifiers == KeyModifiers.None) {
            if (!args.Handled) clipEditor?.RequestClose();
            args.Handled = true;
            return true;
        }
        // Ctrl+M/S and the numbered view shortcuts still reach the shell.
        // Notes, Delete and draft history must never fall through to tracks.
        return (args.KeyModifiers & cmdKey) == 0 ||
            args.Key is not (Key.M or Key.S or Key.D1 or Key.D2 or Key.D3);
    }
}
