using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using NAudio.Midi;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Vst;
using Serilog;

namespace OpenUtau.App.Views;

public partial class InstrumentDialog {
    MidiIn? midiIn;
    MidiTake? take;
    RecordClock? recordClock;
    bool discardTake, inputFailed;
    double lastInputMs;
    bool Recording => take != null;

    void SetupRecording() {
        RecordView.Click += (_, _) => {
            if (Recording || busy || !CommitGrid()) return;
            bool show = !RecordBar.IsVisible;
            SwitchView(true);
            ShowRecordBar(show);
        };
        RecordInput.DropDownOpened += (_, _) => RefreshInputs();
        RecordStart.Click += (_, _) => {
            if (Recording) EndTake();
            else StartTake();
        };
        DiscardTake.Click += (_, _) => EndTake(discard: true);
    }

    void ShowRecordBar(bool visible) {
        RecordBar.IsVisible = visible;
        FileBar.IsVisible = !visible;
        RecordView.Classes.Set("primary", visible);
        RollView.Classes.Set("primary", !visible && RollSurface.IsVisible);
        ShowHint();
        if (visible) RefreshInputs();
    }

    // Do not enumerate any hardware on startup, or open anything until Record.
    void RefreshInputs() {
        if (Recording) return;
        var selected = RecordInput.SelectedItem as string;
        var names = new List<string> { Text("keyboard") };
        try {
            int count = MidiIn.NumberOfDevices;
            for (int i = 0; i < count; ++i) names.Add(InputName(i));
        } catch (Exception ex) { ShowError(ex); }
        RecordInput.ItemsSource = names;
        RecordInput.SelectedIndex = selected == null ? 0 : Math.Max(0, names.IndexOf(selected));
    }

    static string InputName(int i) => $"{i + 1} · {MidiIn.DeviceInfo(i).ProductName}";

    void OpenInput() {
        int i = RecordInput.SelectedIndex - 1;
        if (i < 0) return;
        if (i >= MidiIn.NumberOfDevices || InputName(i) != RecordInput.SelectedItem as string)
            throw new InvalidOperationException(Text("nodevice"));
        midiIn = new MidiIn(i);
        midiIn.MessageReceived += OnInput;
        midiIn.ErrorReceived += OnInputError;
        midiIn.Start();
    }

    void CloseInput() {
        var device = midiIn;
        midiIn = null;
        if (device == null) return;
        device.MessageReceived -= OnInput;
        device.ErrorReceived -= OnInputError;
        try { device.Stop(); }
        catch (Exception ex) { Log.Warning(ex, "Stopping MIDI input"); }
        try { device.Dispose(); }
        catch (Exception ex) { Log.Warning(ex, "Closing MIDI input"); }
    }

    void OnInputError(object? sender, MidiInMessageEventArgs e) {
        Dispatcher.UIThread.Post(() => {
            if (sender != midiIn || IsClosed) return;
            inputFailed = true;
            EndTake();
        });
    }

    void OnInput(object? sender, MidiInMessageEventArgs e) {
        int message = e.RawMessage;
        if ((message & 0xf0) is not (0x80 or 0x90 or 0xb0)) return;
        long stamp = Stopwatch.GetTimestamp();
        Dispatcher.UIThread.Post(() => {
            if (sender == midiIn && !IsClosed)
                ReceiveKey(stamp, message & 255, (message >> 8) & 127, (message >> 16) & 127);
        }, DispatcherPriority.Input);
    }

    void ReceiveKey(long stamp, int status, int key, int value) {
        if (take == null || mixCancellation is not { IsCancellationRequested: false }) return;
        double? ms = recordClock?.At(stamp);
        if (ms == null && ((status & 0xf0) == 0x90 && value > 0 || take.Count == 0)) return;
        if (ms < 0) return;
        lastInputMs = Math.Max(lastInputMs, ms ?? 0);
        take.Receive(lastInputMs, status, key, value, MonitorKey);
        Piano.InvalidateVisual();
    }

    void EndTake(bool discard = false) {
        if (take == null || mixCancellation is not { IsCancellationRequested: false }) return;
        lastInputMs = Math.Max(lastInputMs, recordClock?.Now ?? 0);
        discardTake = discard;
        mixCancellation.Cancel();
        Piano.ReleaseKeys();
        CloseInput();
    }

    void UpdateRecordingButtons() {
        bool recording = Recording;
        RollView.IsEnabled = ListView.IsEnabled = !recording;
        UndoEdit.IsEnabled = !recording && draft.CanUndo;
        RedoEdit.IsEnabled = !recording && draft.CanRedo;
        RecordStart.IsEnabled = !busy && plugin != null && (mixCancellation == null || recording);
        RecordView.IsEnabled = !recording && !busy && mixCancellation == null;
        RecordStart.Content = Text(recording ? "stoprecord" : "startrecord");
        RecordStart.Classes.Set("danger", recording);
        RecordStart.Classes.Set("primary", !recording);
        DiscardTake.IsVisible = recording;
        RecordInput.IsEnabled = CountIn.IsEnabled = RecordClick.IsEnabled = RecordSnap.IsEnabled =
            Quantize.IsEnabled = !recording;
        if (!recording) return;
        EditPlugin.IsEnabled = ApplyLive.IsEnabled = Freeze.IsEnabled = MixPreview.IsEnabled =
            TargetScope.IsEnabled = false;
    }

    async void StartTake() {
        if (plugin == null || busy || mixCancellation != null || !CommitGrid() || draft.IsEditing) return;
        Piano.ReleaseKeys();
        var revision = DocManager.Inst.Revision;
        var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        mixCancellation = request;
        var token = request.Token;
        discardTake = inputFailed = false;
        lastInputMs = 0;
        ClearTransport();
        int offset = previous?.skip ?? 0;
        int start = origin + offset;
        Exception? error = null;
        InstrumentAudition? worker = null;
        try {
            recordClock = new RecordClock(project, start, CountIn.IsChecked == true, RecordClick.IsChecked == true);
            take = new MidiTake(project.timeAxis, start, RecordSnap.IsChecked == true ? Piano.Snap : 0);
            Piano.Recording = take;
            Piano.RecordingOffset = offset;
            UpdateButtons();
            Piano.Focus();
            SetStatus(Text("preparingmix"));
            await Serialized(async () => {
                worker = await EnsureSession();
                await worker.StopAsync(lifetime.Token);
            });
            token.ThrowIfCancellationRequested();
            if (worker == null || worker != session || !worker.IsAlive)
                throw new InvalidOperationException(Text("loadingfailed"));
            if (!CurrentTarget(revision)) throw new InvalidOperationException(ThemeManager.GetString("instrument.changed"));
            OpenInput();
            var track = destination ?? (revision == initialRevision ? placeholder : null);
            int target = track == null ? project.tracks.Count : project.tracks.IndexOf(track);
            var clip = NewClip();
            clip.Live = true;
            var wave = CreateWave(project, previous, clip, string.Empty, origin, target);
            transport.Start();
            string last = "";
            await PlaybackManager.Inst.AuditionInstrumentAsync(project, previous, wave, tick => {
                Piano.Playhead = tick - origin;
                double? ms = recordClock.Now;
                lastInputMs = Math.Max(lastInputMs, ms ?? 0);
                int seconds = (int)(lastInputMs / 1000);
                string status = !ms.HasValue ? Text("preparingmix") :
                    ms < 0 ? string.Format(Text("preroll"), recordClock.BeatsLeft) :
                    string.Format(Text("recording"), seconds / 60, seconds % 60, take.Count);
                if (last != status) SetStatus(last = status);
            }, token, worker, recording: recordClock);
        } catch (OperationCanceledException) when (token.IsCancellationRequested || IsClosed) { }
        catch (Exception ex) { error = ex; }
        finally {
            CloseInput();
            if (!request.IsCancellationRequested) request.Cancel();
            Piano.ReleaseKeys();
            if (!IsClosed && worker is { IsAlive: true } && worker == session)
                await Serialized(() => worker.StopAsync(lifetime.Token));
            var recorded = take;
            Piano.Recording = take = null;
            recordClock = null;
            mixCancellation = null;
            request.Dispose();
            ClearTransport();
            if (!IsClosed) {
                RefreshDraft();
                TargetScope.IsEnabled = true;
                if (!discardTake && recorded is { Count: > 0 }) {
                    var notes = recorded.Finish(lastInputMs);
                    foreach (var note in notes) note.Tick += offset;
                    draft.Import(notes, InstrumentImportMode.Layer);
                    RefreshDraft();
                    Piano.Fit();
                    SetStatus(string.Format(Text("recorded"), notes.Count));
                } else if (discardTake) ShowHint();
                else SetStatus(Text("nokeys"));
                if (error != null) ShowError(error);
                else if (inputFailed) SetStatus(Text("inputerror"), true);
                Piano.Focus();
            }
        }
    }
}
