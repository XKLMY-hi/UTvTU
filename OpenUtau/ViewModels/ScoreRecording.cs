using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using NAudio.Midi;
using OpenUtau.Core;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Vst;
using Serilog;

namespace OpenUtau.App.ViewModels;

// One take owns the MIDI input, held keys and a device-synchronised clock.
// The document is unchanged while playing. Stop publishes one additive edit.
internal sealed class ScoreRecording : IDisposable {
    readonly Dictionary<(int, int), IDisposable> sounding = new();
    readonly CancellationTokenSource request = new();
    readonly int device;
    readonly string? deviceName;
    MidiIn? input;
    bool discard;
    double lastMs;

    internal InstrumentEditTarget Target { get; }
    internal MidiTake Take { get; }
    internal RecordClock Clock { get; }
    internal int Offset { get; }
    internal int CurrentTick => Offset + Take.TickAt(lastMs);
    internal bool FailedInput { get; private set; }
    internal bool Local => device < 0;
    internal bool Discarded => discard;
    internal bool Stopping => request.IsCancellationRequested;
    internal int Written { get; private set; }

    internal static string InputName(int index) => $"{index + 1} · {MidiIn.DeviceInfo(index).ProductName}";

    internal ScoreRecording(InstrumentEditTarget target, int start, int device, string? deviceName,
            bool countIn, bool click, int quantize) {
        Target = target;
        this.device = device;
        this.deviceName = deviceName;
        if (start < target.Part.position || start >= target.Part.End) start = target.Part.position;
        Offset = start - target.Part.position;
        Clock = new RecordClock(target.Project, start, countIn, click);
        Take = new MidiTake(target.Project.timeAxis, start, quantize);
    }

    void OpenInput() {
        if (device < 0) return;
        if (device >= MidiIn.NumberOfDevices || InputName(device) != deviceName)
            throw new InvalidOperationException(ThemeManager.GetString("instrument.panel.nodevice"));
        input = new MidiIn(device);
        input.MessageReceived += OnInput;
        input.ErrorReceived += InputError;
        input.Start();
    }

    void OnInput(object? sender, MidiInMessageEventArgs args) {
        var message = args.RawMessage;
        if ((message & 0xf0) is not (0x80 or 0x90 or 0xb0)) return;
        long stamp = Stopwatch.GetTimestamp();
        Dispatcher.UIThread.Post(() => {
            if (input != null && input == sender) Receive(stamp, message & 255, (message >> 8) & 127, (message >> 16) & 127);
        }, DispatcherPriority.Input);
    }

    void InputError(object? sender, MidiInMessageEventArgs args) => Dispatcher.UIThread.Post(() => {
        if (input == null || input != sender) return;
        FailedInput = true;
        Stop();
    });

    void CloseInput() {
        var port = input;
        input = null;
        if (port == null) return;
        port.MessageReceived -= OnInput;
        port.ErrorReceived -= InputError;
        try { port.Stop(); } catch (Exception error) { Log.Warning(error, "Stopping MIDI input"); }
        try { port.Dispose(); } catch (Exception error) { Log.Warning(error, "Closing MIDI input"); }
    }

    internal void Receive(long stamp, int status, int key, int velocity) {
        if (Stopping || !Target.Current) return;
        double? ms = Clock.At(stamp);
        if (ms < 0 || ms == null && (Take.Count == 0 || (status & 0xf0) == 0x90 && velocity > 0)) return;
        lastMs = Math.Max(lastMs, ms ?? 0);
        Take.Receive(lastMs, status, key, velocity, Monitor);
    }

    void Monitor(PlayedKey note) {
        var id = (note.Key, note.Channel);
        if (sounding.Remove(id, out var previous)) previous.Dispose();
        if (note.Velocity > 0 && PlaybackManager.Inst.PressInstrumentKey(Target.Project, Target.Track,
                note.Key, note.Velocity, note.Channel) is { } key) sounding.Add(id, key);
    }

    void UpdateTime() => lastMs = Math.Max(lastMs, Clock.Now ?? 0);

    internal void Stop(bool discard = false) {
        this.discard |= discard;
        if (Stopping) return;
        UpdateTime();
        request.Cancel();
    }

    internal async Task Run(Action update) {
        if (!Target.Current) return;
        try {
            OpenInput();
            await PlaybackManager.Inst.RecordInstrumentAsync(Target.Project, Target.Track, Clock, _ => {
                UpdateTime();
                update();
            }, request.Token);
        } catch (OperationCanceledException) when (Stopping) { }
        finally {
            CloseInput();
            foreach (var key in sounding.Values) key.Dispose();
            sounding.Clear();
        }
        if (discard) return;
        if (!Target.Current) throw new InvalidOperationException(ThemeManager.GetString("instrument.changed"));
        var recorded = Take.Finish(lastMs);
        if (recorded.Count == 0) return;
        var notes = recorded.Select(n => {
            var note = n.Copy();
            note.Tick = checked(note.Tick + Offset);
            return note;
        }).ToArray();
        if (Target.Write(notes, InstrumentImportMode.Layer, "score.record")) Written = notes.Length;
    }

    public void Dispose() {
        request.Dispose();
        CloseInput();
    }
}
