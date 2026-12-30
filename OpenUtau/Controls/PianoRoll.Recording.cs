using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reactive.Disposables;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using OpenUtau.Core.Util;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Vst;

namespace OpenUtau.App.Controls;

public partial class PianoRoll {
    static readonly Key[] TakeKeyboard = [Key.A, Key.W, Key.S, Key.E, Key.D, Key.F, Key.T,
        Key.G, Key.Y, Key.H, Key.U, Key.J, Key.K];
    readonly Dictionary<Key, IDisposable> takeKeys = new();
    ScoreRecording? scoreTake;
    internal bool IsTaking => scoreTake != null;
    static string RecordingText(string name) => ThemeManager.GetString("instrument.panel." + name);

    void ToggleScoreRecorder(object? sender, RoutedEventArgs args) {
        args.Handled = true;
        if (ScoreRecordBar.IsVisible) { CloseScoreRecorder(); return; }
        if (!ViewModel.NotesViewModel.IsInstrument) return;
        HideSteps();
        ScoreRecord.Classes.Set("active", true);
        ScoreRecordBar.IsVisible = true;
        ScoreTakeStatus.Text = ThemeManager.GetString("score.record.hint");
        var prefs = Preferences.Default;
        ScoreCountIn.IsChecked = prefs.ScoreCountIn;
        ScoreClick.IsChecked = prefs.ScoreClick;
        ScoreQuantize.IsChecked = prefs.ScoreQuantize;
        SetDevices(prefs.MidiInput);
        ScoreInput.DropDownOpened += RefreshDevices;
    }

    void RefreshDevices(object? sender = null, EventArgs? e = null) {
        if (IsTaking) return;
        SetDevices(ScoreInput.SelectedItem as string);
    }

    void SetDevices(string? selected) {
        var devices = PerformanceDefaults.Inputs(out var error);
        int index = PerformanceDefaults.FindInput(devices, selected);
        ScoreInput.ItemsSource = devices;
        ScoreInput.SelectedIndex = index;
        if (error != null) ScoreTakeStatus.Text = error;
        else if (index == 0 && !string.IsNullOrEmpty(selected) && selected != devices[0])
            ScoreTakeStatus.Text = ThemeManager.GetString("prefs.midi.fallback");
    }

    void CloseScoreRecorder() {
        if (ScoreRecordBar?.IsVisible != true) return;
        StopScoreTake(discard: true);
        ScoreInput.DropDownOpened -= RefreshDevices;
        ScoreRecordBar.IsVisible = false;
        ScoreRecord.Classes.Set("active", false);
    }

    void UpdateRecordingUi() {
        bool active = IsTaking;
        ScoreTakeLayer.Recording = scoreTake;
        ScoreTakeLayer.IsVisible = ScoreTakeDiscard.IsVisible = active;
        ScoreInputOptions.IsVisible = EditorToolbar.IsEnabled = ToolRailLayer.IsEnabled = VelocityEditor.IsEnabled = !active;
        ScoreTakeStart.Content = RecordingText(active ? "stoprecord" : "startrecord");
        ScoreTakeStart.Classes.Set("danger", active);
        ScoreTakeStart.Classes.Set("primary", !active);
    }

    async void ToggleScoreTake(object? sender, RoutedEventArgs e) {
        e.Handled = true;
        if (IsTaking) { StopScoreTake(); return; }
        CancelActiveInput();
        var vm = ViewModel.NotesViewModel;
        if (disposed || PlaybackManager.Inst.IsRecording || InstrumentEditTarget.Capture(vm) is not { } target) return;
        var owner = RootWindow;
        try {
            int snap = ScoreQuantize.IsChecked == true ? target.Project.resolution * 4 / Math.Max(1, vm.SnapDiv) : 0;
            using var recording = new ScoreRecording(target, DocManager.Inst.playPosTick, ScoreInput.SelectedIndex - 1,
                ScoreInput.SelectedItem as string, ScoreCountIn.IsChecked == true, ScoreClick.IsChecked == true, snap);
            scoreTake = recording;
            ScoreTakeStatus.Text = ThemeManager.GetString("score.record.ready");
            UpdateRecordingUi();
            Focus();
            owner.AddHandler(KeyDownEvent, RecordKeyDown, RoutingStrategies.Tunnel);
            owner.AddHandler(KeyUpEvent, RecordKeyUp, RoutingStrategies.Tunnel);
            await recording.Run(() => RefreshTake(recording));
            if (!disposed && ScoreRecordBar.IsVisible) {
                ScoreTakeStatus.Text = recording.FailedInput ? RecordingText("inputerror") :
                    recording.Discarded ? ThemeManager.GetString("score.record.discarded") :
                    recording.Written == 0 ? RecordingText("nokeys") :
                    string.Format(RecordingText("recorded"), recording.Written);
            }
        } catch (Exception error) {
            if (!disposed) ScoreTakeStatus.Text = error.Message;
        } finally {
            owner.RemoveHandler(KeyDownEvent, RecordKeyDown);
            owner.RemoveHandler(KeyUpEvent, RecordKeyUp);
            scoreTake = null;
            ReleaseTakeKeys();
            FinishKeyboardPlay();
            UpdateRecordingUi();
        }
    }

    void RefreshTake(ScoreRecording recording) {
        if (disposed || recording != scoreTake || recording.Stopping) return;
        double? time = recording.Clock.Now;
        if (!time.HasValue) return;
        int seconds = Math.Max(0, (int)(time.Value / 1000));
        var text = time < 0 ? string.Format(RecordingText("preroll"), recording.Clock.BeatsLeft)
            : string.Format(RecordingText("recording"), seconds / 60, seconds % 60, recording.Take.Count);
        if (ScoreTakeStatus.Text != text) ScoreTakeStatus.Text = text;
        var vm = recording.Target.Roll;
        double x = recording.CurrentTick;
        if (vm.ViewportTicks > 0 && (x < vm.TickOffset || x > vm.TickOffset + vm.ViewportTicks * .93))
            vm.TickOffset = vm.ClampTickOffset(x - vm.ViewportTicks * .15);
        ScoreTakeLayer.InvalidateVisual();
    }

    void DiscardScoreTake(object? sender, RoutedEventArgs e) => StopScoreTake(discard: true);

    void StopScoreTake(bool discard = false) {
        if (scoreTake == null) return;
        ReleaseTakeKeys();
        FinishKeyboardPlay();
        scoreTake.Stop(discard);
    }

    IDisposable? PressTakeKey(int key) {
        if (scoreTake is not { Local: true, Stopping: false } take) return null;
        var playing = PerformanceDefaults.NewNote;
        int channel = playing.Channel - 1;
        take.Receive(Stopwatch.GetTimestamp(), 0x90 | channel, key, playing.Velocity);
        return Disposable.Create(() => {
            if (scoreTake == take) take.Receive(Stopwatch.GetTimestamp(), 0x80 | channel, key, 0);
        });
    }

    void RecordKeyDown(object? sender, KeyEventArgs e) {
        if (scoreTake == null || e.Handled) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt) && e.Key == Key.F4) return;
        e.Handled = true;
        if (e.Key is Key.Space or Key.Escape) { StopScoreTake(e.Key == Key.Escape); return; }
        int index = Array.IndexOf(TakeKeyboard, e.Key);
        if (e.KeyModifiers != KeyModifiers.None || index < 0 || takeKeys.ContainsKey(e.Key)) return;
        int start = scoreTake.Target.Sound.PluginUid == BuiltinInstruments.Drums ? 36 : 60;
        if (PressTakeKey(start + index) is { } released) takeKeys.Add(e.Key, released);
    }

    void RecordKeyUp(object? sender, KeyEventArgs e) {
        if (takeKeys.Remove(e.Key, out var released)) {
            e.Handled = true;
            released.Dispose();
        }
    }

    void ReleaseTakeKeys() {
        foreach (var released in takeKeys.Values) released.Dispose();
        takeKeys.Clear();
    }
}
