using System;
using System.Threading;
using NAudio.Wave;

namespace OpenUtau.Core.Vst;

public sealed partial class InstrumentAudition {
    // Shared command executor. Only the isolated worker supplies a native controller.
    // The caller serializes requests and owns the device and mapped buffers.
    sealed class Endpoint : IDisposable {
        readonly Setup setup;
        readonly NativeInstrument? native;
        readonly BuiltinSynth? builtin;
        readonly InstrumentPcm? monitor;
        readonly InstrumentStream? stream;
        readonly VstThread? ui;
        readonly Thread? controller;
        readonly InstrumentPreviewSource source;
        readonly WaveOutEvent output = new() { DesiredLatency = 60, NumberOfBuffers = 3 };
        readonly float[]? block;
        bool initialized;
        InstrumentStreamWriter? producer;
        InstrumentPlayer? schedule;

        internal Endpoint(Setup setup, IVstInstrumentProcessor instrument, InstrumentPcm? monitor,
                InstrumentStream? stream, VstThread? ui = null, Thread? controller = null) {
            this.setup = setup;
            this.native = instrument as NativeInstrument;
            builtin = instrument as BuiltinSynth;
            this.monitor = monitor;
            this.stream = stream;
            this.ui = ui;
            this.controller = controller;
            source = new InstrumentPreviewSource(instrument, ui == null ? null : () => ui.Invoke(instrument.ResetVoices), monitor);
            if (setup.Output == InstrumentOutput.SharedMemory) block = new float[InstrumentPcm.SamplesPerBlock];
        }

        void StartAudio() {
            if (block != null || producer != null) return;
            if (!initialized) {
                output.Init(new Audio.DeviceWaveProvider(source));
                initialized = true;
            }
            if (output.PlaybackState != PlaybackState.Playing) output.Play();
        }
        void StopStream() {
            if (producer == null) return;
            producer.Dispose();
            producer = null;
            source.Streaming = false;
            if (builtin != null) builtin.VoiceFades = null;
            native?.SetClock(setup.Clock);
        }
        void StopAudio() {
            StopStream();
            if (initialized) output.Stop();
            source.Stop();
        }
        int ReadLatency() {
            // A plug-in can change latency while stopped. Ask on its own
            // controller every time, even when the MIDI itself is unchanged.
            if (native == null) return 0;
            using var priority = new PrefillPriority(controller!);
            return ui!.Invoke(() => native.LatencyFrames);
        }
        internal Reply Execute(Command command) {
            switch (command.Operation) {
                case Action.Press:
                    source.Press(command.Key, command.Velocity, command.Channel);
                    StartAudio();
                    break;
                case Action.Release:
                    source.Release(command.Key, command.Channel);
                    break;
                case Action.Play:
                    StopStream();
                    double duration = source.Play(command.Score!);
                    StartAudio();
                    return new Reply(Duration: duration);
                case Action.Stop:
                    StopAudio();
                    break;
                case Action.Editor:
                    return new Reply(native != null && ui!.Invoke(native.OpenEditor));
                case Action.Render:
                    if (block == null || monitor == null || command.Frames is < 1 or > InstrumentPcm.FramesPerBlock)
                        return new Reply(false);
                    long previous = monitor.Latest;
                    source.Read(block, 0, command.Frames * 2);
                    return new Reply(Sequence: previous == monitor.Latest ? 0 : monitor.Latest);
                case Action.Stream:
                    if (stream == null || command.Stream is not { } job) return new Reply(false);
                    StopAudio();
                    native?.SetClock(job.Clock);
                    if (builtin != null) builtin.VoiceFades = job.VoiceFades;
                    source.Streaming = true;
                    if (job.ReuseScore) {
                        if (schedule == null || job.Interactive) return new Reply(false);
                    } else {
                        schedule = job.Interactive ? null : new InstrumentPlayer(source, job.Notes, job.Loop,
                            editable: job.Revisable, releaseCapacity: 0);
                    }
                    producer = new InstrumentStreamWriter(stream, source, job, ReadLatency(),
                        monitor, schedule);
                    // Prime the first key with the interactive stream. Issuing
                    // Press afterwards would prefill an entire queue of silence.
                    if (job.Interactive && command.Velocity > 0)
                        source.Press(command.Key, command.Velocity, command.Channel);
                    producer.Start();
                    break;
                case Action.UpdateScore:
                    bool changed = command.Score != null && producer?.UpdateScore(command.Generation, command.Score, command.ScoreEnd) == true;
                    if (!changed && command.RequireUpdate) return new Reply(false);
                    break;
                case Action.Capture:
                    StopStream();
                    if (initialized) output.Stop();
                    var state = native == null ? null : source.Capture(() => ui!.Invoke(native.SaveState),
                        () => ui!.Invoke(native.CloseEditor));
                    source.Stop();
                    return new Reply(State: state is { Length: > 0 } ? Convert.ToBase64String(state) : null);
                default:
                    return new Reply(false);
            }
            return new Reply();
        }

        public void Dispose() {
            output.Dispose();
            producer?.Dispose();
            source.Close();
        }
    }
}
