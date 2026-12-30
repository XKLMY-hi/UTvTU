using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Vst;

// Drafts can transfer a running process to a project. Only registry entries select executable code.
// The control channel carries notes and snapshots, never streaming audio or project objects.
public sealed partial class InstrumentAudition : IAsyncDisposable {
    internal sealed record Setup(int Parent, string Path, string Uid, string? State, InstrumentClock Clock,
        InstrumentOutput Output = InstrumentOutput.Device);
    enum Action { Press, Release, Play, Stop, Editor, Capture, Render, Stream, UpdateScore }
    sealed record Command(Action Operation, int Key = 0, int Velocity = 0, InstrumentNote[]? Score = null, int Frames = 0,
        InstrumentStreamRequest? Stream = null, int Generation = 0, int NoteCount = 0, int Channel = 1,
        bool RequireUpdate = false, int ScoreEnd = 0);
    sealed record Reply(bool Success = true, string? State = null, double Duration = 0, long Sequence = 0);

    readonly string name = "utvtu-midi-" + Guid.NewGuid().ToString("N");
    NamedPipeServerStream? pipe;
    InstrumentControlPipe? control;
    Endpoint? local;
    InstrumentPcm? localMonitor;
    readonly Process child = new();
    readonly CancellationTokenSource lifetime = new();
    readonly SemaphoreSlim commands = new(1);
    bool started;
    int closed;
    int generation;
    InstrumentStreamRequest? cachedSchedule;
    internal int ScoreUploads { get; private set; }

    InstrumentAudition() { }

    internal int ProcessId => local != null ? Environment.ProcessId : child.Id;
    public bool IsAlive => started && Volatile.Read(ref closed) == 0 && !lifetime.IsCancellationRequested;
    public InstrumentPcm? Monitor { get; private set; }
    internal InstrumentStream? Stream { get; private set; }
    InstrumentOutput output;

    public static Task<InstrumentAudition> OpenAsync(UInstrumentClip clip, UProject project, int origin,
            CancellationToken token, InstrumentOutput output = InstrumentOutput.Device) {
        var entry = BuiltinInstruments.Resolve(clip.PluginUid, clip.PluginName);
        var clock = InstrumentClock.Capture(project.timeAxis, origin, InstrumentRender.Rate, project.resolution);
        var setup = new Setup(Environment.ProcessId, entry.Path, entry.Uid, clip.StateBase64, clock, output);
        return Task.Run(() => LaunchAsync(setup, token), token);
    }

    internal static async Task<InstrumentAudition> LaunchAsync(Setup setup, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        var session = new InstrumentAudition();
        try {
            await session.ConnectAsync(setup, token).ConfigureAwait(false);
            return session;
        } catch {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    static InstrumentPcm? OpenMonitor(string name, InstrumentOutput output, bool writer) {
        if (output == InstrumentOutput.Device) return null;
        try { return new InstrumentPcm(name, writer); }
        catch (Exception ex) when (output == InstrumentOutput.DeviceWithMeter &&
                ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) {
            // The visual meter is optional. Keep the existing device audition available.
            Serilog.Log.Warning(ex, "Instrument preview meter unavailable");
            return null;
        }
    }

    async Task ConnectAsync(Setup setup, CancellationToken token) {
        output = setup.Output;
        if (setup.Output == InstrumentOutput.Resident) Stream = new InstrumentStream(name, producer: false);
        Monitor = OpenMonitor(name, output, writer: false);
        if (Monitor == null) setup = setup with { Output = InstrumentOutput.Device };
        if (BuiltinInstruments.Contains(setup.Uid)) {
            localMonitor = Monitor == null ? null : OpenMonitor(name, output, writer: true);
            local = new Endpoint(setup, new BuiltinSynth(setup.Uid), localMonitor, Stream);
            started = true;
            return;
        }
        pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        control = new InstrumentControlPipe(pipe);
        child.StartInfo = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"OpenUtau.exe")) {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardInput = true, StandardInputEncoding = new UTF8Encoding(false),
        };
        child.StartInfo.ArgumentList.Add("--instrument-audition-worker");
        child.Exited += (_, _) => lifetime.Cancel();
        child.EnableRaisingEvents = true;
        started = child.Start();
        if (!started) throw new IOException("Unable to start instrument worker.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try {
            await child.StandardInput.WriteLineAsync(name.AsMemory(), deadline.Token).ConfigureAwait(false);
            child.StandardInput.Close();
            await pipe.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
            await control!.WriteAsync(setup, deadline.Token).ConfigureAwait(false);
            var result = await control!.ReadReplyAsync<Reply>(deadline.Token).ConfigureAwait(false);
            if (!result.Success) throw new InvalidOperationException("The VST3 instrument could not be loaded.");
        } catch (OperationCanceledException) when (!token.IsCancellationRequested) {
            throw child.HasExited ? new IOException("Instrument worker exited.") :
                new TimeoutException("Instrument startup timed out.");
        }
    }

    public Task PressAsync(int key, int velocity, CancellationToken token, int channel = 1) =>
        SendAsync(new Command(Action.Press, key, velocity, Channel: channel), token);
    public Task ReleaseAsync(int key, CancellationToken token, int channel = 1) =>
        SendAsync(new Command(Action.Release, key, Channel: channel), token);
    public Task StopAsync(CancellationToken token) => SendAsync(new Command(Action.Stop), token);
    public async Task<double> PlayAsync(UInstrumentClip clip, TimeAxis axis, int origin, CancellationToken token) {
        var score = clip.Schedule(axis, origin, InstrumentRender.Rate);
        var response = await SendAsync(new Command(Action.Play, Score: score), token).ConfigureAwait(false);
        return response.Duration;
    }
    public async Task<bool> OpenEditorAsync(CancellationToken token) =>
        (await SendAsync(new Command(Action.Editor), token).ConfigureAwait(false)).Success;
    public async Task<string?> CaptureAsync(CancellationToken token) =>
        (await SendAsync(new Command(Action.Capture), token).ConfigureAwait(false)).State;

    // A device-free client can request blocks on a background queue. This is control-plane
    // IPC, never called inside the audio callback. Zero indicates no active sound.
    public async Task<long> RenderBlockAsync(int frames, CancellationToken token) {
        if (output != InstrumentOutput.SharedMemory)
            throw new InvalidOperationException("Manual rendering requires a device-free session.");
        if (frames is < 1 or > InstrumentPcm.FramesPerBlock) throw new ArgumentOutOfRangeException(nameof(frames));
        return (await SendAsync(new Command(Action.Render, Frames: frames), token).ConfigureAwait(false)).Sequence;
    }

    internal Task StartStreamAsync(InstrumentStreamRequest request, CancellationToken token,
            int key = 0, int velocity = 0, int channel = 1) {
        if (Stream == null) throw new InvalidOperationException("A resident instrument is required.");
        return SendAsync(new Command(Action.Stream, key, velocity, Stream: request, Channel: channel), token);
    }

    // The editor keeps the audition range fixed for a pass. Replace future MIDI
    // without reopening the controller or interrupting the master audio graph.
    public Task UpdateDraftAsync(UProject project, UWavePart draft, IEnumerable<UInstrumentNote> notes,
            CancellationToken token) {
        int ticket = Volatile.Read(ref generation);
        if (ticket == 0 || !draft.IsLiveInstrument) return Task.CompletedTask;
        return SendAsync(new Command(Action.UpdateScore,
            Score: LiveInstrumentPlan.EditedScore(project.timeAxis, draft, notes), Generation: ticket), token);
    }

    internal Task ReviseAsync(int ticket, InstrumentNote[] notes, CancellationToken token, int end = 0) {
        if (ticket == 0 || ticket != Volatile.Read(ref generation))
            return Task.FromException(new InvalidOperationException("The active instrument stream changed."));
        return SendAsync(new Command(Action.UpdateScore, Score: notes, Generation: ticket,
            RequireUpdate: true, ScoreEnd: end), token);
    }

    internal async Task<LiveInstrumentSource> PrepareAsync(LiveInstrumentPlan plan, int start, CancellationToken token,
            int key = 0, int velocity = 0, int channel = 1) {
        if (Stream == null) throw new InvalidOperationException("A resident instrument is required.");
        token.ThrowIfCancellationRequested();
        int ticket = Interlocked.Increment(ref generation);
        int first = plan.Loop.HasValue ? start : Math.Max(plan.First, start);
        var source = new LiveInstrumentSource(plan, Stream, ticket, first);
        await StartStreamAsync(new(ticket, first, plan.Loop?.End ?? plan.End, plan.Notes, plan.Clock,
            Ahead: velocity > 0 ? 1024 : plan.Draft ? 2048 : 4096, Loop: plan.Loop, Interactive: plan.Draft, Revisable: plan.Revisable) {
                VoiceFades = plan.VoiceFades
            }, token, key, velocity, channel)
            .ConfigureAwait(false);
        // The render lease is retained by the transport until stop/replacement.
        // Registration also runs immediately if cancellation raced the prefill.
        token.Register(static state => ((LiveInstrumentSource)state!).Retire(), source);
        token.ThrowIfCancellationRequested();
        return source;
    }

    async Task<Reply> SendAsync(Command command, CancellationToken token) {
        await commands.WaitAsync(token).ConfigureAwait(false);
        try {
            if (!IsAlive) throw new IOException("Instrument worker disconnected.");
            // Cancel a queued seek immediately. Once a packet is in flight always
            // finish that exchange so a transport stop never tears down the synth.
            token.ThrowIfCancellationRequested();
            if (local is { } device) {
                // Never prime or join a producer on the UI thread. Once started,
                // an operation owns the device until it has acknowledged the request.
                var response = await Task.Run(() => device.Execute(command), token).ConfigureAwait(false);
                if (!response.Success && command.Operation != Action.Editor)
                    throw new InvalidOperationException("Instrument command failed.");
                return response;
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
                command.Operation is Action.Stream or Action.UpdateScore ? CancellationToken.None : token, lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            Reply reply;
            try {
                // The control queue serializes both the cache and the peer. Reuse
                // only an acknowledged schedule and compare every event, including
                // channel/velocity and note length. A change always replaces it.
                var packet = command;
                bool reuse = command.Stream is { Interactive: false } job && cachedSchedule != null &&
                    job.Revisable == cachedSchedule.Revisable && job.Loop == cachedSchedule.Loop &&
                    job.Notes.AsSpan().SequenceEqual(cachedSchedule.Notes);
                if (reuse) packet = command with {
                    Stream = command.Stream! with { Notes = Array.Empty<InstrumentNote>(), ReuseScore = true }
                };
                await WriteCommand(packet, deadline.Token).ConfigureAwait(false);
                reply = await control!.ReadReplyAsync<Reply>(deadline.Token).ConfigureAwait(false);
                if (command.Stream is { } sent && !reuse) {
                    ScoreUploads++;
                    cachedSchedule = reply.Success && !sent.Interactive
                        ? sent with { Notes = (InstrumentNote[])sent.Notes.Clone() } : null;
                }
            } catch (Exception ex) {
                // Abandon a partial packet. Retrying on this connection could misapply a stale state.
                lifetime.Cancel();
                pipe?.Dispose();
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                if (ex is OperationCanceledException && !token.IsCancellationRequested)
                    throw new TimeoutException("Instrument command timed out.", ex);
                throw;
            }
            if (!reply.Success && command.Operation != Action.Editor)
                throw new InvalidOperationException("Instrument command failed.");
            return reply;
        } finally {
            commands.Release();
        }
    }

    public async ValueTask DisposeAsync() {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        lifetime.Cancel();
        await commands.WaitAsync().ConfigureAwait(false);
        try {
            local?.Dispose();
            pipe?.Dispose(); // EOF normally releases the native editor, output device and synth.
            if (started && local == null) {
                using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try {
                    await child.WaitForExitAsync(grace.Token).ConfigureAwait(false);
                } catch (OperationCanceledException) {
                    if (!child.HasExited) child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync().ConfigureAwait(false);
                }
            }
        } finally {
            localMonitor?.Dispose();
            Stream?.Dispose();
            Monitor?.Dispose();
            child.Dispose();
            commands.Release();
        }
    }

    async Task WriteCommand(Command command, CancellationToken token) {
        var notes = command.Stream?.Notes ?? command.Score;
        if (notes is not { Length: > 0 }) {
            await control!.WriteAsync(command, token).ConfigureAwait(false);
            return;
        }
        if (notes.Length > InstrumentScorePacket.Limit) throw new InvalidDataException("Instrument score is too large.");
        var header = command with {
            NoteCount = notes.Length, Score = null,
            Stream = command.Stream is { } job ? job with { Notes = Array.Empty<InstrumentNote>() } : null
        };
        await control!.WriteAsync(header, token).ConfigureAwait(false);
        await InstrumentScorePacket.WriteAsync(pipe!, notes, token).ConfigureAwait(false);
    }

    static Command ReadCommand(InstrumentControlPipe channel, Stream pipe) {
        var command = channel.Read<Command>();
        if (command.NoteCount == 0) return command;
        var notes = InstrumentScorePacket.Read(pipe, command.NoteCount);
        return command.Stream is { } job
            ? command with { Stream = job with { Notes = notes } }
            : command with { Score = notes };
    }

    // The producer starts at AboveNormal. While it primes, a saturated machine
    // can strand its normal-priority controller or its reply for several quanta.
    // Only boost our own normal-priority threads during these short operations.
    internal readonly struct PrefillPriority : IDisposable {
        readonly Thread? boosted;

        internal PrefillPriority(Thread thread) {
            if (thread.Priority == ThreadPriority.Normal) {
                thread.Priority = ThreadPriority.AboveNormal;
                boosted = thread;
            }
        }

        public void Dispose() {
            if (boosted != null) boosted.Priority = ThreadPriority.Normal;
        }
    }

    // The helper deliberately runs before single-instance handling and desktop initialization.
    public static int WorkerMain() {
        try {
            string? address = Console.ReadLine();
            if (address == null || !address.StartsWith("utvtu-midi-", StringComparison.Ordinal) ||
                    !Guid.TryParseExact(address["utvtu-midi-".Length..], "N", out _)) return 2;
            using var pipe = new NamedPipeClientStream(".", address, PipeDirection.InOut, PipeOptions.None);
            pipe.Connect(10000);
            var channel = new InstrumentControlPipe(pipe);
            var setup = channel.Read<Setup>();
            using var parent = Process.GetProcessById(setup.Parent);
            parent.Exited += (_, _) => Environment.Exit(2);
            parent.EnableRaisingEvents = true;
            if (parent.HasExited) return 2;
            using var monitor = OpenMonitor(address, setup.Output, writer: true);
            using var stream = setup.Output == InstrumentOutput.Resident ? new InstrumentStream(address, producer: true) : null;
            using var ui = new VstThread("Instrument controller");
            var (controller, instrument) = ui.Invoke(() => (Thread.CurrentThread,
                new NativeInstrument(setup.Path, setup.Uid, InstrumentRender.Rate, InstrumentRender.Block,
                    setup.State == null ? null : Convert.FromBase64String(setup.State), false, setup.Clock)));
            try {
                using var endpoint = new Endpoint(setup, instrument, monitor, stream, ui, controller);
                channel.Write(new Reply());
                while (true) {
                    Command command;
                    try { command = ReadCommand(channel, pipe); }
                    catch (EndOfStreamException) { return 0; }
                    // Acknowledged scores skip parsing/sorting. Limit the priority
                    // change to resuming them and sending the ready notification.
                    using var priority = command.Stream is { ReuseScore: true }
                        ? new PrefillPriority(Thread.CurrentThread) : default;
                    Reply reply;
                    try { reply = endpoint.Execute(command); }
                    catch (Exception) { reply = new Reply(false); }
                    channel.Write(reply);
                }
            } finally {
                ui.Invoke(instrument.Dispose);
            }
        } catch (Exception) { return 1; }
    }
}
