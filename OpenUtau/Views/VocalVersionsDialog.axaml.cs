using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.App.Controls;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.App.Views;

public partial class VocalVersionsDialog : WorkspaceToolView {
    readonly UProject project;
    readonly UVoicePart part;
    readonly UNote[] selected;
    readonly Func<bool> valid;
    readonly Action<string, IReadOnlyList<UCommand>> edit;
    VocalTake? chosen;
    bool renaming, canCapture, refreshing;
    CancellationTokenSource? listening;
    bool listenCurrent;
    internal IReadOnlyList<UNote>? Restored { get; private set; }

    static string T(string key, params object[] values) =>
        string.Format(ThemeManager.GetString("takes." + key), values);

    // A XAML preview has no active selection or command sink. Keep it independent
    // of the current document, even when the designer runs inside the application.
    public VocalVersionsDialog() : this(new UProject(), new UVoicePart(), [], static () => false, static (_, _) => { }) {
        IsEnabled = false;
    }

    internal VocalVersionsDialog(UProject project, UVoicePart part, UNote[] selected, Func<bool> valid,
            Action<string, IReadOnlyList<UCommand>> edit) {
        InitializeComponent();
        this.project = project;
        this.part = part;
        this.selected = selected;
        this.valid = valid;
        this.edit = edit;
        PartLabel.Text = part.name;
        int index = part.VocalTakes.Length - 1;
        try {
            var capture = VocalVersions.Range(part, selected);
            Scope.Text = T(selected.Length == 0 ? "whole" : "range", capture.Count);
            canCapture = true;
            if (selected.Length > 0) {
                for (int i = index; i >= 0; --i) {
                    var take = part.VocalTakes[i];
                    if (take.Start == capture.Start && take.End == capture.End) { index = i; break; }
                }
            }
        } catch (InvalidOperationException error) {
            Scope.Text = ThemeManager.GetString(error.Message);
        }
        Versions.SelectionChanged += (_, _) => {
            if (!refreshing && Versions.SelectedIndex >= 0) ShowSelected();
        };
        VersionTitle.TextChanged += (_, _) => Buttons();
        Refresh(index);
    }

    void Buttons() {
        bool idle = listening == null;
        Versions.IsEnabled = VersionTitle.IsEnabled = idle;
        RenameVersion.IsEnabled = RemoveVersion.IsEnabled = idle && !renaming;
        ResetTitle.IsVisible = renaming;
        SaveVersion.Content = T(renaming ? "rename" : "store");
        SaveVersion.IsEnabled = idle && (renaming || canCapture) && !string.IsNullOrWhiteSpace(VersionTitle.Text);
        UseVersion.IsEnabled = idle && !renaming && chosen != null;
        PlayCurrent.IsEnabled = idle || listenCurrent;
        PlaySaved.IsEnabled = idle || !listenCurrent;
        PlayCurrent.Content = T(!idle && listenCurrent ? "stop" : "listenA");
        PlaySaved.Content = T(!idle && !listenCurrent ? "stop" : "listenB");
    }

    string Suggest(string key) {
        int number = part.VocalTakes.Length + 1;
        string name = $"{T(key)} {number}";
        while (part.VocalTakes.Any(t => t.Name == name)) name = $"{T(key)} {++number}";
        return name;
    }

    string At(int local) {
        long tick = (long)part.position + local;
        if (tick is < 0 or > int.MaxValue) return "—";
        project.timeAxis.TickPosToBarBeat((int)tick, out int bar, out int beat, out int sub);
        return $"{bar + 1}.{beat + 1}.{sub:000}";
    }

    void Refresh(int index) {
        refreshing = true;
        Versions.ItemsSource = part.VocalTakes.Select(t => $"{t.Name}   ·   {At(t.Start)}   ·   {T("count", t.Count)}").ToArray();
        Versions.SelectedIndex = part.VocalTakes.IsEmpty ? -1 : Math.Clamp(index, 0, part.VocalTakes.Length - 1);
        refreshing = false;
        ShowSelected();
    }

    void ShowSelected() {
        renaming = false;
        VersionTitle.Text = Suggest("default");
        chosen = (uint)Versions.SelectedIndex < part.VocalTakes.Length ? part.VocalTakes[Versions.SelectedIndex] : null;
        SavedPanel.IsVisible = chosen != null;
        EmptyHint.IsVisible = chosen == null;
        Status.Text = T(chosen == null ? "scope" : "hint");
        PositionLabel.Text = "";
        if (chosen is { } take) {
            var now = part.notes.Where(n => n.End > take.Start && n.position < take.End)
                .Select(n => new VocalTakeNote(n.position, n.duration, n.tone, n.lyric)).ToArray();
            static string Lyrics(IEnumerable<VocalTakeNote> notes) => string.Join(" ", notes.Take(80).Select(n => n.Lyric));
            CurrentWords.Text = now.Length == 0 ? "—" : Lyrics(now);
            SavedWords.Text = Lyrics(take.Notes);
            PositionLabel.Text = $"{At(take.Start)}  –  {At(take.End)}";
            Preview.Set(now, take);
        }
        Buttons();
    }

    void Warn(Exception error) {
        if (error.Message.StartsWith("takes.", StringComparison.Ordinal)) Status.Text = ThemeManager.GetString(error.Message);
        else {
            Status.Text = T("failed");
            Log.Warning(error, "Vocal version operation failed");
        }
    }

    bool Check() {
        if (valid()) return true;
        Status.Text = T("stale");
        return false;
    }

    void OnStore(object? sender, RoutedEventArgs e) {
        if (!SaveVersion.IsEnabled || !Check()) return;
        string name = VersionTitle.Text!.Trim();
        try {
            if (renaming && chosen != null) {
                if (chosen.Name != name) edit("takes.rename", [VocalVersions.Rename(part, chosen.Id, name)]);
                Refresh(Versions.SelectedIndex);
            } else {
                edit("takes.store", [VocalVersions.Store(project, part, selected, name)]);
                Refresh(part.VocalTakes.Length - 1);
            }
        } catch (Exception error) { Warn(error); }
    }

    void OnRename(object? sender, RoutedEventArgs e) {
        if (chosen == null || !Check()) return;
        renaming = true;
        VersionTitle.Text = chosen.Name;
        Buttons();
        VersionTitle.Focus();
        VersionTitle.SelectAll();
    }

    void OnCancelRename(object? sender, RoutedEventArgs e) => ShowSelected();

    void OnRemove(object? sender, RoutedEventArgs e) {
        if (chosen == null || !Check()) return;
        try {
            edit("takes.remove", [VocalVersions.Remove(part, chosen.Id)]);
            Refresh(Versions.SelectedIndex);
        } catch (Exception error) { Warn(error); }
    }

    void OnApply(object? sender, RoutedEventArgs e) {
        if (chosen == null || !UseVersion.IsEnabled || !Check()) return;
        try {
            var plan = VocalVersions.Restore(project, part, chosen.Id, Suggest("backup"));
            if (plan.Commands.IsEmpty) { Status.Text = T("same"); return; }
            edit("takes.use", plan.Commands);
            Restored = plan.Notes;
            Close();
        } catch (Exception error) { Warn(error); }
    }

    async void OnPlayCurrent(object? sender, RoutedEventArgs e) => await Listen(true);
    async void OnPlaySaved(object? sender, RoutedEventArgs e) => await Listen(false);

    internal async Task Listen(bool current) {
        if (listening != null) { listening.Cancel(); return; }
        if (chosen == null || !Check()) return;
        using var stop = new CancellationTokenSource();
        listenCurrent = current;
        listening = stop;
        Buttons();
        Status.Text = T("waiting");
        try {
            bool started = false;
            await PlaybackManager.Inst.AuditionVocalVersionAsync(project, part, chosen, current, tick => {
                if (IsClosed || stop.IsCancellationRequested) return;
                if (!started) Status.Text = T(current ? "playingA" : "playingB");
                started = true;
                Preview.Seek(tick - part.position);
            }, stop.Token);
            if (!IsClosed) Status.Text = T("hint");
        } catch (OperationCanceledException) {
            if (!IsClosed) Status.Text = T("hint");
        } catch (Exception error) {
            if (!IsClosed) Warn(error);
        } finally {
            listening = null;
            if (!IsClosed) { Preview.Seek(double.NaN); Buttons(); }
        }
    }

    void OnClose(object? sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e) {
        listening?.Cancel();
        base.OnClosed(e);
    }
}
