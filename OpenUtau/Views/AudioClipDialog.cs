using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using OpenUtau.App.Controls;
using OpenUtau.Core;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Views;

internal sealed class AudioClipDialog : WorkspaceToolView {
    internal (double GainDb, bool Reverse)? Result { get; private set; }
    internal UWavePart? Prepared { get; private set; }
    internal NumericUpDown Gain { get; }
    internal NumericUpDown Duration { get; }
    internal NumericUpDown Pitch { get; }
    internal CheckBox Reverse { get; }
    internal Button Apply { get; }
    internal Button Reset { get; }
    internal Button Fit { get; }
    internal Button Listen { get; }
    internal Task Pending { get; private set; } = Task.CompletedTask;

    readonly UWavePart source;
    readonly UProject project;
    readonly UAudioEdit? baseline;
    readonly (int Position, int Skip, int Trim, int FadeIn, int FadeOut, string? File) origin;
    internal UWavePart SourceClip => source;
    internal bool Docked { get; set; }
    internal bool HasPendingEdits => operation != null || Gain.Value != (decimal)(baseline?.GainDb ?? 0) ||
        Duration.Value != initialDuration || Pitch.Value != (decimal)(baseline?.Warp?.Semitones ?? 0) ||
        Reverse.IsChecked != (baseline?.Reverse ?? false);
    internal bool StillValid => ReferenceEquals(project, DocManager.Inst.Project) && project.parts.Contains(source) &&
        !DocManager.Inst.HasOpenUndoGroup && baseline == source.audio && !source.Missing &&
        origin == (source.position, source.skip, source.trim, source.fadein, source.fadeout, source.FilePath);
    bool confirming;
    internal void StopAudition() {
        if (auditioning) operation?.Cancel();
    }
    bool auditioning;

    readonly decimal initialDuration;
    readonly double rawMs;
    readonly TextBlock info = new() { TextWrapping = TextWrapping.Wrap, Opacity = .78 };
    readonly StackPanel fields = new() { Spacing = 9 };
    CancellationTokenSource? operation;
    UWavePart? lastDraft;
    (double Gain, bool Reverse, decimal Length, decimal Pitch)? lastSettings;
    static string Text(string key) => ThemeManager.GetString(key);

    internal AudioClipDialog(UWavePart part) {
        source = part;
        var doc = DocManager.Inst;
        project = doc.Project;
        baseline = source.audio;
        origin = (source.position, source.skip, source.trim, source.fadein, source.fadeout, source.FilePath);
        Title = Text("studio.audio.edit");
        Width = 452;
        var warp = part.audio?.Warp;
        initialDuration = warp == null ? 100 : Math.Clamp(100m * warp.OutputFrames / warp.InputFrames, 50, 200);
        double ms = part.audio is { } edit ? edit.Frames * (1000d / AudioSettings.SampleRate) :
            Math.Max(0, part.fileDurationMs - part.GetSkipMs(project) - part.GetTrimMs(project));
        rawMs = ms * 100 / (double)initialDuration;
        decimal value = (decimal)(part.audio?.GainDb ?? 0);
        Gain = Field((decimal)UAudioEdit.MinGainDb, (decimal)UAudioEdit.MaxGainDb, value, .5m);
        Duration = Field(50, 200, initialDuration, 1, "0.##");
        Pitch = Field(-12, 12, (decimal)(warp?.Semitones ?? 0), .1m);
        var fader = new Slider {
            Minimum = UAudioEdit.MinGainDb, Maximum = UAudioEdit.MaxGainDb,
            Value = (double)value, SmallChange = .5, LargeChange = 3, TickFrequency = .5,
            IsSnapToTickEnabled = true, HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        Reverse = new CheckBox { IsChecked = part.audio?.Reverse ?? false, Content = Text("studio.audio.reverse") };
        var cancel = new Button { Content = Text("button.cancel"), Classes = { "dialogAction", "text" } };
        Reset = new Button { Content = Text("button.reset"), Classes = { "dialogAction", "tonal" } };
        Apply = new Button { Content = Text("button.apply"), Classes = { "dialogAction", "primary" } };
        Fit = new Button { Content = Text("studio.audio.match"), Classes = { "dialogAction", "tonal" } };
        Listen = new Button { Content = Text("studio.audio.preview"), Classes = { "dialogAction", "tonal" } };
        double rangeMs = doc.rangeEndTick > doc.rangeStartTick && doc.rangeStartTick >= 0
            ? project.timeAxis.MsBetweenTickPos(doc.rangeStartTick, doc.rangeEndTick) : 0;
        double match = rawMs > 0 ? rangeMs * 100 / rawMs : 0;
        Fit.IsEnabled = match is >= 50 and <= 200;
        ToolTip.SetTip(Fit, Text("studio.audio.match.hint"));
        Fit.Click += (_, _) => { if (Fit.IsEnabled) Duration.Value = (decimal)match; };
        Gain.ValueChanged += (_, _) => {
            if (Gain.Value is { } db && Math.Abs((double)db - fader.Value) > .001) fader.Value = (double)db;
            Refresh();
        };
        Duration.ValueChanged += (_, _) => Refresh();
        Pitch.ValueChanged += (_, _) => Refresh();
        fader.ValueChanged += (_, _) => Gain.Value = (decimal)Math.Round(fader.Value, 1);
        cancel.Click += (_, _) => RequestClose();
        Reset.Click += (_, _) => {
            Gain.Value = Pitch.Value = 0;
            Duration.Value = 100;
            Reverse.IsChecked = false;
        };
        Listen.Click += (_, _) => {
            if (operation == null) Pending = Prepare(true);
            else operation.Cancel();
        };
        Apply.Click += (_, _) => { if (operation == null) Pending = Prepare(false); };
        fields.Children.Add(new TextBlock { Text = part.DisplayName, TextTrimming = TextTrimming.CharacterEllipsis, Opacity = .75 });
        fields.Children.Add(Row("studio.audio.gain", Gain));
        fields.Children.Add(fader);
        fields.Children.Add(Row("studio.audio.duration", Duration));
        fields.Children.Add(Row("studio.audio.pitch", Pitch));
        Grid.SetColumn(Fit, 1);
        fields.Children.Add(new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { Reverse, Fit } });
        fields.Children.Add(new TextBlock { Text = Text("studio.audio.explain"), TextWrapping = TextWrapping.Wrap, Opacity = .75 });
        Content = new ScrollViewer {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content = new StackPanel {
                Spacing = 10,
                Children = {
                    fields, info,
                    new WrapPanel { ItemSpacing = 8, LineSpacing = 6, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, Reset, Listen, Apply } },
                },
            },
        };
        Refresh();
    }

    static NumericUpDown Field(decimal min, decimal max, decimal value, decimal step, string format = "0.0") =>
        new() { Minimum = min, Maximum = max, Value = value, Increment = step, FormatString = format, Width = 126 };
    static Grid Row(string label, NumericUpDown field) {
        var title = new TextBlock { Text = Text(label), VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold };
        Grid.SetColumn(field, 1);
        return new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { title, field } };
    }

    internal override async void RequestClose() {
        if (confirming || IsClosed) return;
        if (operation != null) {
            operation.Cancel();
            return;
        }
        if (!Docked || !HasPendingEdits) {
            Close();
            return;
        }
        confirming = true;
        try {
            if (await MessageBox.Show(WindowHost, Text("studio.dock.discard"), Title ?? "",
                    MessageBox.MessageBoxButtons.YesNo) == MessageBox.MessageBoxResult.Yes && !IsClosed) Close();
        } finally {
            confirming = false;
        }
    }

    void Refresh(string? message = null) {
        bool ready = Gain.Value.HasValue && Duration.Value.HasValue && Pitch.Value.HasValue;
        fields.IsEnabled = Reset.IsEnabled = operation == null;
        Apply.IsEnabled = ready && operation == null;
        Listen.IsEnabled = ready || operation != null;
        Listen.Content = Text(operation == null ? "studio.audio.preview" : "studio.audio.stop");
        info.Text = message ?? (ready ? string.Format(Text("studio.audio.length"), rawMs / 1000,
            rawMs * (double)Duration.Value!.Value / 100000) : "");
    }

    async Task Prepare(bool audition) {
        if (Gain.Value is not { } db || Duration.Value is not { } length || Pitch.Value is not { } pitch ||
                db < Gain.Minimum || db > Gain.Maximum || length is < 50 or > 200 || pitch is < -12 or > 12) return;
        var settings = ((double)db, Reverse.IsChecked == true, length, pitch);
        bool timing = length != initialDuration || pitch != (decimal)(source.audio?.Warp?.Semitones ?? 0);
        if (Docked && !StillValid) { Refresh(Text("studio.audio.changed")); return; }
        if (!audition && !timing) {
            Result = (settings.Item1, settings.Item2);
            Close();
            return;
        }
        if (IsClosed || !StillValid) { Refresh(Text("studio.audio.changed")); return; }
        var revision = DocManager.Inst.Revision;
        if (PlaybackManager.Inst.IsRecording) { Refresh(Text("studio.audio.busy")); return; }
        using var request = new CancellationTokenSource();
        operation = request;
        auditioning = audition;
        Refresh(Text("studio.audio.processing"));
        string? error = null;
        try {
            if (lastDraft == null || lastSettings != settings) {
                lastDraft = await source.PrepareAudioEditAsync(project, settings.Item1, settings.Item2,
                    (double)length / 100, (double)pitch, request.Token);
                lastSettings = settings;
            }
            request.Token.ThrowIfCancellationRequested();
            if (IsClosed || !StillValid || revision != DocManager.Inst.Revision) {
                error = Text("studio.audio.changed");
                lastDraft = null;
                return;
            }
            if (audition) {
                info.Text = Text("voice.record.listening");
                await PlaybackManager.Inst.AuditionAudioEditAsync(project, source, lastDraft, request.Token);
            } else {
                Prepared = lastDraft;
                Result = (settings.Item1, settings.Item2);
                Close();
            }
        } catch (OperationCanceledException) when (request.IsCancellationRequested) {
        } catch (Exception ex) {
            error = ex.Message;
        } finally {
            operation = null;
            auditioning = false;
            if (!IsClosed) Refresh(error);
        }
    }

    protected override void OnClosed(EventArgs e) {
        operation?.Cancel();
        base.OnClosed(e);
    }
}
