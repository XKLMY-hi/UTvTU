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

    bool resolvingDraft;

    async Task<bool> CanOpenClip(UWavePart? target) {
        if (resolvingDraft || shellDisposed) return false;
        if (clipEditor == null) return true;
        if (target != null && ReferenceEquals(ClipTarget, target)) {
            RevealClipEditor();
            return false;
        }
        if (!await ResolveClipOnly(DraftPurpose.Replace)) return false;
        clipEditor?.Close();
        return true;
    }

    Task<bool> ConfirmSaveWithClip() => ResolveDraft(DraftPurpose.Save);
    Task<bool> ConfirmRenderWithClip() => ResolveDraft(DraftPurpose.Render);

    // A navigation action never drops input captured by the keyboard or a
    // live take. Ordinary view changes don't come through this path at all.
    internal async Task<bool> ResolveDraft(DraftPurpose purpose) {
        ArrangementHeaders.FinishRename();
        if (!await ResolveLyrics(purpose)) return false;
        return await ResolveClipOnly(purpose);
    }

    internal Task OpenPartFromLyrics(UVoicePart part) => OpenPianoRollPartAsync(part, part.position);

    void RevealLyrics() {
        if (pianoRoll == null || shellDisposed) return;
        if (Home != null) ExitStudioHome();
        if (pianoRollWindow != null) {
            pianoRollWindow.Show();
            pianoRollWindow.Activate();
        } else SwitchToView(AppSurface.PianoRoll);
        pianoRoll.FocusLyrics();
    }

    async Task<bool> ResolveLyrics(DraftPurpose purpose) {
        if (resolvingDraft || shellDisposed) return false;
        if (pianoRoll is not { Draft: { } draft } editor) return true;
        editor.SyncLyricInput();
        bool leaving = purpose is DraftPurpose.Replace or DraftPurpose.Exit;
        if (!editor.HasLyricChanges) {
            if (leaving) editor.CloseLyrics();
            return true;
        }
        if (ToolDialogHost.HasDialogs) return false;
        var project = DocManager.Inst.Project;
        resolvingDraft = true;
        try {
            string source = $"{ThemeManager.GetString("lyrics.caption")}  ·  {draft.TrackName} / {draft.Part.DisplayName}";
            string text = draft.Text;
            var identity = draft.Cells;
            var prompt = new ClipDecisionDialog(purpose, source, ThemeManager.GetString("lyrics.apply"), draft.CanApply);
            await prompt.ShowDialog(this);
            if (shellDisposed || project != DocManager.Inst.Project || editor.Draft != draft) return false;
            editor.SyncLyricInput();
            if (text != draft.Text || identity != draft.Cells) return false;
            if (prompt.Choice == DraftChoice.Apply && editor.CommitLyrics()) return true;
            if (prompt.Choice == DraftChoice.Continue) {
                if (leaving) editor.CloseLyrics();
                return true;
            }
            RevealLyrics();
            return false;
        } catch (Exception error) {
            if (!shellDisposed) {
                RevealLyrics();
                await MessageBox.ShowError(this, error);
            }
            return false;
        } finally {
            resolvingDraft = false;
        }
    }

    async Task<bool> ResolveClipOnly(DraftPurpose purpose) {
        if (resolvingDraft || shellDisposed) return false;
        if (clipEditor is not { } editor || !HasClipChanges) return true;
        if (ToolDialogHost.HasDialogs) return false;
        if (editor is InstrumentDialog { Working: true } or AudioClipDialog { Working: true }) {
            RevealClipEditor();
            return false;
        }
        resolvingDraft = true;
        var doc = DocManager.Inst;
        var project = doc.Project;
        var revision = doc.Revision;
        try {
            var instrument = editor as InstrumentDialog;
            var audio = editor as AudioClipDialog;
            string source = ClipTarget?.DisplayName ?? ThemeManager.GetString("studio.dock.newMidi");
            int affected = instrument?.OtherTargets ?? 0;
            if (affected > 0)
                source += "   ·   " + string.Format(ThemeManager.GetString("studio.dock.also"), affected);
            var prompt = new ClipDecisionDialog(purpose, source,
                instrument?.DraftAction ?? ThemeManager.GetString("button.apply"),
                instrument?.CanApplyDraft ?? (audio is { StillValid: true } && audio.Apply.IsEnabled));
            await prompt.ShowDialog(this);
            if (shellDisposed || !ReferenceEquals(project, doc.Project) || !ReferenceEquals(editor, clipEditor)) return false;
            switch (prompt.Choice) {
                case DraftChoice.Apply:
                    if (revision != doc.Revision || doc.HasOpenUndoGroup ||
                        (instrument != null && affected != instrument.OtherTargets)) break;
                    bool committed = instrument != null ? await instrument.ApplyDraft() :
                        audio != null && await audio.ApplyDraft();
                    if (committed && !shellDisposed && project == doc.Project && clipEditor == null) return true;
                    break;
                case DraftChoice.Continue:
                    if (purpose is DraftPurpose.Replace or DraftPurpose.Exit) editor.Close();
                    return true;
            }
            RevealClipEditor();
            return false;
        } catch (Exception error) {
            if (!shellDisposed) {
                RevealClipEditor();
                await MessageBox.ShowError(this, error);
            }
            return false;
        } finally {
            resolvingDraft = false;
        }
    }

    async void TryExitWithDraft() {
        exitPending = true;
        try {
            if (await ResolveDraft(DraftPurpose.Exit) && !shellDisposed)
                Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (!shellDisposed) Close(); });
        } finally { exitPending = false; }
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
