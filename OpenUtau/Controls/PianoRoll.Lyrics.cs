using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.App.Editing;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.App.Controls {
    public partial class PianoRoll {
        LyricDraft.Cell[]? displayed;
        internal LyricDraft? Draft { get; private set; }
        internal bool HasLyricChanges => Draft?.IsDirty == true;
        internal bool TypingLyrics => LyricInput.IsKeyboardFocusWithin;

        static string FillText(string suffix, params object[] args) =>
            string.Format(ThemeManager.GetString("vocal.fill." + suffix), args);

        internal void EditLyrics() {
            if (Draft != null) {
                FocusLyrics();
                return;
            }
            var notes = ViewModel.NotesViewModel;
            if (!notes.HasSingingPart || notes.Part is not { } part || !notes.Project.parts.Contains(part) ||
                (uint)part.trackNo >= (uint)notes.Project.tracks.Count) return;
            if (part.notes.Count == 0) {
                _ = MessageBox.Show(RootWindow, ThemeManager.GetString("lyrics.nonote"),
                    ThemeManager.GetString("lyrics.caption"), MessageBox.MessageBoxButtons.Ok);
                return;
            }
            LyricBox?.EndEdit();
            FinishNoteEdit();
            Draft = new LyricDraft(notes.Project, part, notes.Selection);
            LyricBatch.IsVisible = true;
            UpdateRibbonHeight(Bounds.Height);
            // A TextBox is reused between projects. Do not let its native
            // Ctrl+Z stack carry a previous singer's text into a new session.
            LyricInput.IsUndoEnabled = false;
            try { ReadDraft(); }
            finally { LyricInput.IsUndoEnabled = true; }
            FocusLyrics(true);
        }

        internal void FocusLyrics(bool selectAll = false) {
            var draft = Draft;
            Dispatcher.UIThread.Post(() => {
                if (disposed || draft == null || draft != Draft || !LyricInput.IsEffectivelyVisible) return;
                LyricInput.Focus();
                if (selectAll) LyricInput.SelectAll();
            }, DispatcherPriority.Input);
        }

        void ReadDraft() {
            if (Draft is not { } draft) return;
            LyricInput.Text = draft.Text;
            RefreshAssignment();
        }

        // TextBox.TextChanged is dispatched. Navigation and save must also see
        // text typed in the very same dispatcher turn.
        internal void SyncLyricInput() {
            if (Draft is { } draft && draft.Text != (LyricInput.Text ?? "")) {
                draft.Preview(LyricInput.Text ?? "", draft.Split);
                RefreshAssignment();
            }
        }

        void LyricsChanged(object? sender, TextChangedEventArgs args) => SyncLyricInput();

        void RefreshAssignment() {
            if (Draft is not { } draft) return;
            LyricTarget.Text = $"{FillText(draft.Scope.ToString())}  ·  {draft.TrackName} / {draft.Part.DisplayName}  ·  {draft.Phonemizer}";
            string counts = $"{draft.Provided} / {draft.Required}";
            bool current = draft.IsCurrent;
            LyricStatus.Text = !current ? FillText("conflict") :
                draft.Incomplete ? FillText("unfinished") :
                draft.Required == 0 ? FillText("tiesOnly") :
                draft.Provided > draft.Required ? FillText("extra", draft.Provided - draft.Required, counts) :
                draft.Blanks != 0 ? FillText("missing", draft.Blanks, counts) :
                FillText("match", counts);
            ToolTip.SetTip(LyricStatus, LyricStatus.Text);
            LyricStatus.Classes.Set("warning", !draft.Matches || !current);
            LyricApply.IsEnabled = current && draft.Matches && !DocManager.Inst.HasOpenUndoGroup;
            if (displayed == draft.Cells) return;
            displayed = draft.Cells;
            var preview = new StringBuilder();
            foreach (var cell in draft.Cells) {
                if (preview.Length > 0) preview.Append("  ·  ");
                if (cell.Extra) preview.Append('⟨');
                preview.Append(cell.Blank ? "□" : cell.Word);
                if (cell.Extra) preview.Append('⟩');
            }
            LyricPreview.Text = preview.ToString();
        }

        void ScrollLyricPreview(object? sender, PointerWheelEventArgs e) {
            if (e.Delta.Y == 0) return;
            LyricPreviewScroll.Offset += new Vector(-100 * e.Delta.Y, 0);
            e.Handled = true;
        }

        void OnLyricInputKey(object? sender, KeyEventArgs e) {
            if (e.Key == Key.Enter && e.KeyModifiers == cmdKey) {
                e.Handled = true;
                ApplyLyrics(sender, e);
            } else if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None) {
                e.Handled = true;
                Focus(); // keep the draft when dismissing IME / text focus
            }
        }

        void CancelLyrics(object? sender, RoutedEventArgs args) {
            CloseLyrics();
            Focus();
        }

        void ApplyLyrics(object? sender, RoutedEventArgs args) {
            if (CommitLyrics()) Focus();
        }

        internal bool CommitLyrics() {
            SyncLyricInput();
            if (Draft == null || !Draft.Apply()) {
                RefreshAssignment();
                FocusLyrics();
                return false;
            }
            CloseLyrics();
            return true;
        }

        internal void CloseLyrics() {
            Draft = null;
            displayed = null;
            LyricInput.IsUndoEnabled = false;
            LyricInput.Text = "";
            LyricPreview.Text = "";
            LyricTarget.Text = "";
            LyricBatch.IsVisible = false;
            UpdateRibbonHeight(Bounds.Height);
            ShowWords();
        }

        void LyricDocumentChanged(UCommand command) {
            if (Draft is not { } draft) return;
            if (command is LoadProjectNotification) {
                CloseLyrics();
            } else if (command is LoadPartNotification other && other.part != draft.Part && !draft.IsDirty) {
                CloseLyrics();
            } else if (command is CommandHistoryChangedNotification or LoadPartNotification or ValidateProjectNotification) {
                // Re-check once the command group is closed. Checking only
                // during an edit leaves Apply disabled after unrelated edits.
                RefreshAssignment();
            }
        }

        // Direct part switches from a pointer gesture must never continue that
        // gesture against a newly loaded part while a decision is pending.
        bool CanFollowPart(UVoicePart part) {
            if (Draft == null || Draft.Part == part) return true;
            SyncLyricInput();
            if (!HasLyricChanges) {
                CloseLyrics();
                return true;
            }
            if (MainWindow != null) _ = MainWindow.OpenPartFromLyrics(part);
            else FocusLyrics();
            return false;
        }

        void ShowLyricOptions(object? sender, RoutedEventArgs args) {
            SyncLyricInput();
            if (Draft is not { } draft) return;
            var menu = new MenuFlyout();
            void Add(string title, Action action, bool? check = null, bool enabled = true) {
                var item = new MenuItem { Header = title, IsEnabled = enabled };
                if (check.HasValue) {
                    item.ToggleType = MenuItemToggleType.CheckBox;
                    item.IsChecked = check.Value;
                }
                item.Click += (_, _) => {
                    if (draft != Draft) return;
                    SyncLyricInput();
                    action();
                    ReadDraft();
                    FocusLyrics();
                };
                menu.Items.Add(item);
            }
            foreach (var scope in Enum.GetValues<LyricScope>()) {
                if (scope == LyricScope.Part || draft.HasSelection) {
                    Add(FillText(scope.ToString()), () => draft.SetRange(scope, draft.KeepTies), draft.Scope == scope);
                }
            }
            menu.Items.Add(new Separator());
            foreach (var split in Enum.GetValues<LyricSplit>()) {
                Add(FillText(split.ToString()), () => draft.Preview(draft.Text, split), draft.Split == split);
            }
            Add(FillText("ties"), () => draft.SetRange(draft.Scope, !draft.KeepTies), draft.KeepTies, draft.HasTies);
            if (ActiveLyricsHelper.Inst.Current is { } helper) {
                Add(FillText("convert", helper.Source), () => _ = ConvertDraft(draft, helper), enabled: !draft.Incomplete);
            }
            menu.Items.Add(new Separator());
            Add(ThemeManager.GetString("lyrics.reset"), draft.Reset);
            menu.ShowAt(LyricOptions);
            args.Handled = true;
        }

        async Task ConvertDraft(LyricDraft draft, ILyricsHelper helper) {
            string text = draft.Text;
            var split = draft.Split;
            bool brackets = Preferences.Default.LyricsHelperBrackets;
            var scope = draft.Scope;
            bool ties = draft.KeepTies;
            try {
                string result = await Task.Run(() => LyricDraft.ConvertText(text, split, helper, brackets));
                if (disposed || Draft != draft || text != LyricInput.Text || split != draft.Split ||
                    scope != draft.Scope || ties != draft.KeepTies) return;
                draft.Preview(result, split);
                ReadDraft();
                FocusLyrics();
            } catch (Exception error) {
                Log.Warning(error, "Lyrics helper unavailable");
                if (!disposed && Draft == draft) LyricStatus.Text = FillText("convertFailed");
            }
        }
    }
}
