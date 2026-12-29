using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Threading;
using OpenUtau.App.Controls;
using OpenUtau.Core;
using OpenUtau.Core.Recording;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.App.Views;

public partial class VoiceRecorderDialog : WorkspaceToolView {
    static string Text(string key) => ThemeManager.GetString("voice.record." + key);
    readonly UProject project;
    readonly UTrack[] targets;
    readonly Func<IReadOnlyList<VoiceInputDevice>> devices;
    readonly Func<RecordClock, int, CancellationToken, Task> play;
    readonly string? storage;
    readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMilliseconds(50) };

    VoiceRecordingPlan? plan;
    CancellationTokenSource? operation;
    VoiceTake? active;
    RecordClock? clock;
    UWavePart? take;
    string? ownedPath;
    bool confirming, loading, clipped;
    double highest;
    string summary = "";
    internal UWavePart? CommittedPart { get; private set; }
    internal Task CurrentOperation { get; private set; } = Task.CompletedTask;

    public VoiceRecorderDialog() : this(DocManager.Inst.Project, null, VoiceInputDevice.List) { }
    internal VoiceRecorderDialog(UProject project, UTrack? target, Func<IReadOnlyList<VoiceInputDevice>> devices,
            string? storage = null, Func<RecordClock, int, CancellationToken, Task>? play = null) {
        InitializeComponent();
        this.project = project;
        this.storage = storage;
        this.devices = devices;
        this.play = play ?? ((clock, end, token) =>
            PlaybackManager.Inst.RecordBackingAsync(project, clock, end, _ => { }, token));
        targets = project.tracks.ToArray();
        Track.ItemsSource = new[] { Text("new") }.Concat(targets.Select((t, i) => $"{i + 1} · {t.TrackName}")).ToArray();
        Track.SelectedIndex = target == null ? 0 : 1 + Array.IndexOf(targets, target);
        Track.SelectionChanged += (_, _) => Prepare();
        Device.SelectionChanged += (_, _) => Prepare();
        Advance.ValueChanged += (_, _) => Prepare();
        Refresh.Click += (_, _) => RefreshDevices();
        Cancel.Click += (_, _) => RequestClose();
        Keep.Click += (_, _) => { confirming = false; Ready(); };
        Discard.Click += (_, _) => DiscardDraft();
        Apply.Click += (_, _) => Commit();
        Record.Click += (_, _) => {
            if (operation != null) operation.Cancel();
            else CurrentOperation = RecordAsync();
        };
        Listen.Click += (_, _) => {
            if (operation != null) operation.Cancel();
            else CurrentOperation = ListenAsync();
        };
        poll.Tick += (_, _) => UpdateMeter();
        RefreshDevices();
    }

    protected override void OnKeyDown(KeyEventArgs e) {
        if (e.Key == Key.Escape && !e.Handled) {
            RequestClose();
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    void RefreshDevices() {
        if (operation != null || take != null) return;
        var previous = Device.SelectedItem as VoiceInputDevice;
        try {
            var items = devices();
            Device.ItemsSource = items;
            Device.SelectedIndex = items.Count == 0 ? -1 : previous == null ? 0 :
                Array.FindIndex(items.ToArray(), item => item.Name == previous.Name);
            Prepare();
        } catch (Exception ex) {
            Device.ItemsSource = null;
            Record.IsEnabled = false;
            Report(ex.Message, true);
        }
    }

    void Prepare() {
        if (operation != null || take != null || IsClosed) return;
        plan = null;
        Record.IsEnabled = false;
        try {
            var doc = DocManager.Inst;
            if (Track.SelectedIndex < 0) return;
            var target = Track.SelectedIndex == 0 ? null : targets[Track.SelectedIndex - 1];
            plan = new VoiceRecordingPlan(project, target, doc.playPosTick, doc.rangeStartTick, doc.rangeEndTick);
            plan.Verify();
            Destination.Text = plan.SpanLabel();
            Record.IsEnabled = Device.SelectedItem != null && Advance.Value.HasValue;
            Report(Text(Device.SelectedItem != null ? "hint" : "nodevice"), Device.SelectedItem == null);
        } catch (Exception ex) {
            plan = null;
            Destination.Text = Text("title");
            Report(ex.Message, true);
        }
    }

    void Report(string value, bool warning = false) {
        Status.Text = value;
        Status[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(warning ? "Next.Warning" : "Next.StudioMuted");
        ToolTip.SetTip(Status, value);
    }

    void UpdateButtons() {
        bool review = take != null;
        bool busy = operation != null;
        Options.IsEnabled = !review && !busy;
        Cancel.IsVisible = !confirming && !busy;
        Cancel.Content = review ? Text("retry") : ThemeManager.GetString("button.cancel");
        Record.IsVisible = !review;
        Record.IsEnabled = !loading && Device.SelectedItem != null && plan != null && Advance.Value.HasValue;
        Record.Content = Text(busy ? "stop" : "start");
        Record.Classes.Set("danger", busy);
        Record.Classes.Set("primary", !busy);
        Apply.IsVisible = review && !confirming && !busy;
        Listen.IsVisible = review && !confirming;
        Listen.Content = Text(busy ? "stoppreview" : "preview");
        Discard.IsVisible = Keep.IsVisible = confirming;
    }

    void UpdateMeter() {
        if (active == null || clock == null) return;
        double peak = active.ReadPeak();
        highest = Math.Max(peak, highest);
        double db = peak > .001 ? 20 * Math.Log10(peak) : -60;
        Level.Value = Math.Max(db, Level.Value - 5);
        if (clipped != active.Clipped) {
            clipped = active.Clipped;
            Level[!ProgressBar.ForegroundProperty] = new DynamicResourceExtension(clipped ? "Next.Warning" : "Next.MeterLevel");
        }
        Peak.Text = highest <= 0 ? "−∞ dBFS" : $"{20 * Math.Log10(highest):0.0} dBFS";
        SetTime(active.Frames / (double)active.SampleRate);
        int beats = clock.BeatsLeft;
        string state = clock.Now == null ? Text("preparing") : beats > 0 ?
            string.Format(Text("countdown"), beats) : Text("recording");
        if (active.Clipped) state += "   " + Text("clipped");
        if (Status.Text != state) Report(state, active.Clipped);
    }

    void SetTime(double seconds) {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        Time.Text = $"{(int)t.TotalMinutes:D2}:{t.Seconds:D2}.{t.Milliseconds / 100}";
    }

    async Task RecordAsync() {
        Prepare();
        if (operation != null || Device.SelectedItem is not VoiceInputDevice device ||
                plan == null || Advance.Value is not decimal correction || take != null || IsClosed) return;
        var request = new CancellationTokenSource();
        operation = request;
        highest = 0;
        Level.Value = -60;
        string? warning = null;
        try {
            plan.Verify();
            if (PlaybackManager.Inst.IsRecording) throw new InvalidOperationException(Text("busy"));
            UpdateButtons();
            string file = Path.Combine(storage ?? plan.Folder, $"Take-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.wav");
            clock = new RecordClock(project, plan.Start, CountIn.IsChecked == true, ClickTrack.IsChecked == true);
            using var sink = new VoiceTake(file, plan.LengthMs, (int)correction);
            active = sink;
            UpdateMeter();
            poll.Start();
            try {
                await VoiceInputSession.RunAsync(device, sink, clock, token => play(clock, plan.End, token), request.Token);
            } catch (OperationCanceledException) when (request.IsCancellationRequested) {
            } catch (Exception ex) {
                warning = ex.Message;
            }
            poll.Stop();
            UpdateMeter();
            if (sink.Frames == 0) {
                if (!IsClosed) Report(warning ?? Text("empty"), true);
                return;
            }
            ownedPath = sink.Complete();
            if (IsClosed) return;
            loading = true;
            UpdateButtons();
            var audio = plan.Draft(ownedPath);
            audio.name = $"{Text("name")} {DateTime.Now:HH-mm-ss}";
            await audio.Peaks;
            if (audio.Missing || audio.Samples is not { Length: > 0 } || audio.Duration <= 0)
                throw new InvalidDataException(Text("incomplete"));
            take = audio;
            summary = warning ?? (sink.Interrupted ? Text("interrupted") : sink.Clipped ? Text("clipped") :
                highest <= .0001 ? Text("quiet") : Text("review"));
            if (!IsClosed) Ready();
        } catch (Exception ex) {
            // Leave any completed WAV recoverable if decoding or session validation failed.
            if (!IsClosed) Report(ex.Message + (ownedPath == null ? "" : "\n" + ownedPath), true);
            ownedPath = null;
        } finally {
            poll.Stop();
            clock = null;
            active = null;
            loading = false;
            operation = null;
            request.Dispose();
            if (!IsClosed) UpdateButtons();
        }
    }

    void Ready() {
        if (take == null) return;
        SetTime(take.fileDurationMs / 1000);
        Report(summary, summary != Text("review"));
        UpdateButtons();
    }

    async Task ListenAsync() {
        if (take == null || plan == null || operation != null || IsClosed) return;
        using var request = new CancellationTokenSource();
        operation = request;
        UpdateButtons();
        Exception? error = null;
        try {
            plan.Verify();
            double start = project.timeAxis.TickPosToMsPos(plan.Start);
            Report(Text("listening"));
            await PlaybackManager.Inst.AuditionTakeAsync(project, take, tick => {
                if (!IsClosed) SetTime((project.timeAxis.TickPosToMsPos((int)tick) - start) / 1000);
            }, request.Token);
        } catch (OperationCanceledException) when (request.IsCancellationRequested) {
        } catch (Exception ex) {
            error = ex;
        } finally {
            operation = null;
            if (!IsClosed) {
                Ready();
                if (error != null) Report(error.Message, true);
            }
        }
    }

    void Commit() {
        if (take == null || plan == null || operation != null || IsClosed || confirming) return;
        try {
            plan.Commit(take, Text("name"));
            CommittedPart = take;
            ownedPath = null;
            Close();
        } catch (Exception ex) {
            Report(ex.Message + "\n" + ownedPath, true);
        }
    }

    void DiscardDraft() {
        if (!confirming || operation != null || ownedPath == null) return;
        try {
            File.Delete(ownedPath);
        } catch (Exception error) {
            Report(error.Message, true);
            return;
        }
        take = null;
        ownedPath = null;
        confirming = false;
        Level.Value = -60;
        Peak.Text = "−∞ dBFS";
        SetTime(0);
        UpdateButtons();
        Prepare();
    }

    internal override void RequestClose() {
        if (operation != null) {
            operation.Cancel();
        } else if (take != null) {
            confirming = !confirming;
            if (confirming) {
                Report(Text("confirm"), true);
                UpdateButtons();
            } else Ready();
        } else Close();
    }

    protected override void OnClosed(EventArgs e) {
        poll.Stop();
        operation?.Cancel();
        // The shell can close before the device drains. Only an explicit discard
        // removes a completed WAV. A forced close leaves it in Recordings.
        if (ownedPath != null) Log.Information("Uncommitted take retained at {Path}", ownedPath);
        base.OnClosed(e);
    }
}
