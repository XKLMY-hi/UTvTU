using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using Serilog;

namespace OpenUtau.App.Views;

// The native editor owns a private synth until Apply. Closing it or cancelling
// cannot change what the transport, undo history or an export sees.
public partial class InstrumentPatchDialog : WorkspaceToolView {
    readonly CancellationTokenSource lifetime = new();
    readonly TrackPatchTarget target;
    readonly UVoicePart? part;
    InstrumentAudition? session;
    CancellationTokenSource? preview;
    Task playback = Task.CompletedTask;
    bool busy, opened;

    internal InstrumentPatchDialog(TrackPatchTarget target, UVoicePart? part) {
        InitializeComponent();
        this.target = target;
        this.part = part;
        InstrumentName.Text = target.Sound.Name;
        Listen.IsVisible = part != null;
        Opened += (_, _) => StartEditor(false);
        UpdateButtons();
    }

    static string Text(string key) => ThemeManager.GetString(key);

    void UpdateButtons() {
        ShowPlugin.IsEnabled = !busy;
        Listen.IsEnabled = !busy && session?.IsAlive == true;
        Listen.Content = Text(preview == null ? "instrument.panel.mix" : "instrument.panel.stopmix");
        ResetPlugin.IsEnabled = !busy && (opened || target.Sound.StateBase64 != null);
        ApplyPatch.IsEnabled = !busy && opened && session?.IsAlive == true;
    }

    void CheckTarget() {
        if (IsClosed || !target.Current) throw new InvalidOperationException(Text("instrument.changed"));
    }

    void OpenEditor(object? sender, RoutedEventArgs e) => StartEditor(false);
    void ResetClicked(object? sender, RoutedEventArgs e) => StartEditor(true);
    void CancelClicked(object? sender, RoutedEventArgs e) => Close();

    async void StartEditor(bool reset) {
        if (busy || IsClosed) return;
        busy = true;
        UpdateButtons();
        Status.Text = Text("instrument.panel.loading");
        try {
            CheckTarget();
            if (reset || session is not { IsAlive: true }) {
                preview?.Cancel();
                await playback;
                var old = session;
                session = null;
                opened = false;
                if (old != null) await old.DisposeAsync();
                CheckTarget();
                var clip = new UInstrumentClip {
                    Live = true, PluginUid = target.Sound.PluginUid!, PluginName = target.Sound.Name!,
                    StateBase64 = reset ? null : target.Sound.StateBase64
                };
                var worker = await InstrumentAudition.OpenAsync(clip, target.Project, part?.position ?? 0,
                    lifetime.Token, InstrumentOutput.Resident);
                if (IsClosed) { await worker.DisposeAsync(); return; }
                session = worker;
            }
            CheckTarget();
            opened = await session.OpenEditorAsync(lifetime.Token);
            Status.Text = Text(opened ? "score.patch.ready" : "instrument.panel.noveditor");
        } catch (Exception error) {
            if (!IsClosed) Status.Text = error.Message;
        } finally {
            busy = false;
            if (!IsClosed) UpdateButtons();
        }
    }

    void ListenClicked(object? sender, RoutedEventArgs e) {
        if (busy || IsClosed || part == null || session == null) return;
        if (preview != null) { preview.Cancel(); return; }
        playback = Play(session, part);
    }

    async Task Play(InstrumentAudition worker, UVoicePart score) {
        using var request = preview = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        UpdateButtons();
        Status.Text = Text("instrument.panel.playingmix");
        try {
            CheckTarget();
            await PlaybackManager.Inst.AuditionPatchAsync(target.Project, target.Track, score, worker, request.Token);
        } catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) {
            if (!IsClosed) Status.Text = error.Message;
            return;
        } finally {
            preview = null;
            if (!IsClosed) UpdateButtons();
        }
        if (!IsClosed) Status.Text = Text("score.patch.ready");
    }

    async void ApplyClicked(object? sender, RoutedEventArgs e) {
        if (busy || !opened || session is not { IsAlive: true } worker || IsClosed) return;
        busy = true;
        UpdateButtons();
        try {
            preview?.Cancel();
            await playback;
            CheckTarget();
            string? state = await worker.CaptureAsync(lifetime.Token);
            opened = false;
            CheckTarget();
            if (string.IsNullOrEmpty(state)) {
                Status.Text = Text("score.patch.unavailable");
                return;
            }
            if (!target.Apply(state)) throw new InvalidOperationException(Text("instrument.changed"));
            if (PlaybackManager.Inst.AttachInstrument(target.Project, target.Track, worker)) session = null;
            Close();
        } catch (Exception error) {
            if (!IsClosed) Status.Text = error.Message;
        } finally {
            busy = false;
            if (!IsClosed) UpdateButtons();
        }
    }

    protected override void OnClosed(EventArgs e) {
        lifetime.Cancel();
        _ = Shutdown();
        base.OnClosed(e);
    }

    async Task Shutdown() {
        try {
            await playback;
            if (session != null) await session.DisposeAsync();
        } catch (Exception error) { Log.Warning(error, "Could not release patch preview"); }
        finally { lifetime.Dispose(); }
    }
}
