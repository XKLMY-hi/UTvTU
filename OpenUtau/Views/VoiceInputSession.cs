using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using OpenUtau.Core.Recording;
using OpenUtau.Core.SignalChain;

namespace OpenUtau.App.Views;

internal sealed record VoiceInputDevice(string Name, Func<IWaveIn> Open) {
    public override string ToString() => Name;

    // Enumeration never opens an input. Recheck the identity on the record
    // gesture so unplugging an interface cannot silently select another mic.
    internal static IReadOnlyList<VoiceInputDevice> List() {
        var inputs = new List<VoiceInputDevice>();
        string changed = ThemeManager.GetString("voice.record.changed");
        for (int i = 0; i < WaveInEvent.DeviceCount; i++) {
            int number = i;
            var device = WaveInEvent.GetCapabilities(number);
            inputs.Add(new($"{i + 1} · {device.ProductName}", () => {
                if (number >= WaveInEvent.DeviceCount || !device.Equals(WaveInEvent.GetCapabilities(number)))
                    throw new InvalidOperationException(changed);
                return new WaveInEvent {
                    DeviceNumber = number,
                    BufferMilliseconds = 20,
                    NumberOfBuffers = 8,
                    WaveFormat = new WaveFormat(AudioSettings.SampleRate, 16, 1),
                };
            }));
        }
        return inputs;
    }
}

internal static class VoiceInputSession {
    // Start the reader before the transport. A late first output poll can then
    // be aligned using the in-memory lookback, including when count-in is off.
    internal static async Task RunAsync(VoiceInputDevice device, VoiceTake take, RecordClock clock,
            Func<CancellationToken, Task> backing, CancellationToken cancellation) {
        cancellation.ThrowIfCancellationRequested();
        var interrupted = ThemeManager.GetString("voice.record.interrupted");
        using var input = await Task.Run(device.Open, cancellation);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        if (input.WaveFormat.Channels != 1 || input.WaveFormat.BitsPerSample != 16 ||
            input.WaveFormat.SampleRate != take.SampleRate || input.WaveFormat.Encoding != WaveFormatEncoding.Pcm)
            throw new InvalidDataException("Expected mono 16-bit PCM input.");
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new object();
        Exception? failure = null;
        bool started = false, closing = false;
        void Data(object? sender, WaveInEventArgs args) {
            long stamp = Stopwatch.GetTimestamp();
            lock (gate) {
                if (closing || complete.Task.IsCompleted) return;
                try {
                    take.Push(args.Buffer, args.BytesRecorded, clock.At(stamp));
                    if (take.Full) complete.TrySetResult();
                } catch (Exception ex) {
                    failure = ex;
                    complete.TrySetResult();
                }
            }
        }
        void Stopped(object? sender, StoppedEventArgs args) {
            lock (gate) {
                failure ??= args.Exception;
                if (!closing && !take.Full)
                    failure ??= new IOException(interrupted);
            }
            stopped.TrySetResult();
            complete.TrySetResult();
        }
        input.DataAvailable += Data;
        input.RecordingStopped += Stopped;
        try {
            await Task.Run(input.StartRecording, cancellation);
            started = true;
            cancellation.ThrowIfCancellationRequested();
            var transport = backing(lifetime.Token);
            if (await Task.WhenAny(transport, complete.Task) == complete.Task) lifetime.Cancel();
            try {
                await transport;
                // Let the final driver block and any positive input correction
                // arrive after the last backing sample. Manual stops are immediate.
                if (!complete.Task.IsCompleted && !cancellation.IsCancellationRequested)
                    await Task.WhenAny(complete.Task, Task.Delay(600, cancellation));
            } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        } finally {
            // Do not close the WAV until the input callback has left its writer.
            lock (gate) closing = true;
            try {
                if (started && !stopped.Task.IsCompleted) {
                    await Task.Run(input.StopRecording);
                    await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));
                }
            } finally {
                input.DataAvailable -= Data;
                input.RecordingStopped -= Stopped;
            }
        }
        if (failure != null) throw new IOException(failure.Message, failure);
    }
}
