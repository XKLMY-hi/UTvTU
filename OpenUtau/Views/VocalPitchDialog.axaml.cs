using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.App.Controls;
using OpenUtau.Core;
using OpenUtau.Core.UTVocal;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.App.Views;

public sealed record PitchPhraseRow(string Position, string Lyrics, string Count);

public partial class VocalPitchDialog : WorkspaceToolView {
    readonly CancellationTokenSource lifetime = new();
    readonly Func<bool> valid = () => false;
    FillVocalPitch.Scope? scope;
    bool running;
    internal Task Review { get; private set; } = Task.CompletedTask;
    internal Task Writing { get; private set; } = Task.CompletedTask;

    static string T(string key, params object[] values) =>
        string.Format(ThemeManager.GetString("pitch.scope." + key), values);

    public VocalPitchDialog() => InitializeComponent();

    internal VocalPitchDialog(UProject project, UTVSinger singer, FillVocalPitch edit, Func<bool> valid, bool all) : this() {
        this.valid = valid;
        Voice.Text = $"{singer.Name}  ·  {singer.Capabilities.DisplayName}";
        Opened += (_, _) => Review = ReviewAsync(project, edit, all);
    }

    async Task ReviewAsync(UProject project, FillVocalPitch edit, bool all) {
        var token = lifetime.Token;
        try {
            var result = await Task.Run(() => edit.Analyze(token), token);
            if (IsClosed) return;
            scope = result;
            if (!Current()) return;
            string Place(int tick) {
                project.timeAxis.TickPosToBarBeat(tick, out int bar, out int beat, out int sub);
                return $"{bar + 1}.{beat + 1}.{sub:000}";
            }
            Summary.Text = T(all ? "all" : "summary", result.Ranges.Count, result.Selected);
            Phrases.ItemsSource = result.Ranges.Select(r => new PitchPhraseRow(
                $"{Place(r.Start)} – {Place(r.End)}", r.Lyrics, $"{r.Selected} / {r.Notes}")).ToArray();
            if (result.Problem is { } problem) {
                string reason = problem.Kind switch {
                    UTVProblemKind.MissingVoice => T("voice", problem.Detail),
                    UTVProblemKind.Duration => T("duration", problem.Detail),
                    _ => ThemeManager.GetString("studio.voice.problem.noteHint"),
                };
                Status.Text = $"{Place(problem.ProjectTick)}  ·  {reason}";
                return;
            }
            if (!result.Ready) {
                Status.Text = result.Missing > 0 ? T("missing", result.Missing)
                    : ThemeManager.GetString("utvocal.pitch.wait");
                return;
            }
            Whole.IsVisible = result.Extra > 0;
            Whole.Content = T("whole", result.Extra);
            Whole.IsCheckedChanged += (_, _) => Describe();
            Describe();
            Generate.IsEnabled = true;
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
        } catch (Exception error) { Report(error); }
    }

    void Describe() {
        if (scope == null) return;
        int count = scope.Selected + (Whole.IsChecked == true ? scope.Extra : 0);
        ProgressLabel.Text = T("target", count);
        Status.Text = T("protect");
    }

    bool Current() {
        if (IsClosed) return false;
        if (valid() && scope?.IsCurrent(DocManager.Inst) == true && DocManager.Inst.ActiveUndoGroup == null)
            return true;
        Summary.Text = T("stale");
        ProgressLabel.Text = "";
        Status.Text = T("reopen");
        Whole.IsEnabled = Generate.IsEnabled = false;
        return false;
    }

    void OnGenerate(object? sender, RoutedEventArgs args) {
        if (!running && Generate.IsEnabled) Writing = WriteAsync();
    }

    async Task WriteAsync() {
        if (scope is not { Ready: true } plan || !Current()) return;
        bool entire = Whole.IsChecked == true;
        running = true;
        Whole.IsEnabled = Generate.IsEnabled = false;
        var token = lifetime.Token;
        try {
            ProgressLabel.Text = T("progress", 0, plan.Ranges.Count);
            void ReportProgress(int done, int count) => Dispatcher.UIThread.Post(() => {
                if (!IsClosed && running) ProgressLabel.Text = T("progress", done, count);
            });
            var draft = await Task.Run(() => plan.Generate(entire, ReportProgress, token), token);
            if (!Current()) return;
            if (draft.Apply(DocManager.Inst, token) != null) Close();
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
        } catch (Exception error) {
            if (Current()) {
                Whole.IsEnabled = Generate.IsEnabled = true;
                Report(error);
            }
        } finally {
            running = false;
        }
    }

    void Report(Exception error) {
        Log.Error(error, "UTVocal pitch preview failed");
        if (IsClosed) return;
        ProgressLabel.Text = "";
        Status.Text = T("error", error.GetBaseException().Message);
    }

    void OnDismiss(object? sender, RoutedEventArgs args) => Close();

    protected override void OnClosed(EventArgs e) {
        lifetime.Cancel();
        lifetime.Dispose();
        base.OnClosed(e);
    }
}
