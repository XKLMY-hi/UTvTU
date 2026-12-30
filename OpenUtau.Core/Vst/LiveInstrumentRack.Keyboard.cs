using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.Vst;

internal sealed partial class LiveInstrumentRack {
    // Stopped: audition through the track's existing resident instance.
    // Playing: an additional interactive stream is needed because the scheduled
    // audio is prefetched. It is connected before the same channel's inserts.
    const int MonitorLane = -2;
    Keyboard? keyboard;

    internal ISignalSource KeyInput(UTrack? track) => new KeyTap(this, track);

    sealed class KeyTap(LiveInstrumentRack owner, UTrack? track) : ISignalSource {
        public bool IsReady(int position, int count) => true;
        public int Mix(int position, float[] buffer, int index, int count) {
            var keys = Volatile.Read(ref owner.keyboard);
            if (keys == null || !ReferenceEquals(keys.Route, track)) return 0;
            return keys.Render(position, buffer, index, count);
        }
    }

    sealed class Key(LiveInstrumentRack owner, Keyboard target, int number, int channel) : IDisposable {
        int released;
        internal void Release() {
            lock (owner.gate) {
                if (owner.keyboard == target) target.Release(number, channel, this);
            }
        }
        public void Dispose() {
            if (Interlocked.Exchange(ref released, 1) == 0) Release();
        }
    }

    // All key events, including an early key-up while a plug-in is loading,
    // are serialized off the audio thread. The reader sees one immutable
    // source and owns its own sample cursor, independent of transport seeks.
    sealed class Keyboard {
        internal readonly LiveInstrumentPlan Plan;
        internal readonly UTrack? Route;
        readonly LiveInstrumentRack owner;
        readonly Slot slot;
        readonly CancellationTokenSource lifetime = new();
        readonly CancellationToken token;
        readonly Dictionary<(int, int), Key> pressed = new();
        readonly Timer idle;
        long retireAt;
        Task pending = Task.CompletedTask;
        readonly float gain;
        readonly bool recording;
        bool started;
        InstrumentAudition? session;
        ISignalSource? source;
        int cursor;

        internal Keyboard(LiveInstrumentRack owner, Slot slot, LiveInstrumentPlan plan, float gain, bool recording) {
            this.recording = recording;
            this.owner = owner;
            this.slot = slot;
            Plan = plan;
            Route = plan.Sound.ScoreLane == MonitorLane ? plan.Sound.Track : null;
            token = lifetime.Token;
            idle = new Timer(Expire);
            this.gain = gain;
        }

        async Task Connect(int key, int velocity, int channel) {
            try {
                session = await slot.Instrument.WaitAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                // A transport start replaces this stream, never the process.
                ISignalSource input = await session.PrepareAsync(Plan, 0, token, key, velocity, channel).ConfigureAwait(false);
                if (Route == null) {
                    var track = Plan.Sound.Track!;
                    var fader = new Fader(input) {
                        Scale = gain * PlaybackManager.DecibelToVolume(track.Muted ? -24 : track.Volume),
                        Pan = (float)track.Pan,
                    };
                    fader.SetScaleToTarget();
                    input = fader;
                }
                if (!token.IsCancellationRequested) Volatile.Write(ref source, input);
            } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) { Log.Warning(error, "Could not start keyboard monitoring for {Name}", Plan.Name); }
        }

        void Expire(object? state) {
            lock (owner.gate) {
                if (owner.keyboard != this) return;
                long remaining = retireAt - Environment.TickCount64;
                if (remaining > 0) idle.Change(remaining, Timeout.Infinite);
                else owner.EndKeys();
            }
        }

        void ScheduleExpiry(int ms) {
            if (recording) return;
            retireAt = Environment.TickCount64 + ms;
            idle.Change(ms, Timeout.Infinite);
        }

        internal int Render(int position, float[] buffer, int index, int count) {
            var current = Volatile.Read(ref source);
            if (token.IsCancellationRequested || cursor > int.MaxValue - count) return 0;
            // An armed input is a live source even through an initial rest.
            // TakeRange may otherwise stop polling the silent backing forever.
            // The standalone device can issue the first read while the
            // instrument is still loading. Silence here is not end of stream.
            if (current == null) return recording || Route == null ? position + count : 0;
            current.Mix(cursor, buffer, index, count);
            cursor += count;
            return position + count;
        }

        internal IDisposable Press(int key, int velocity, int channel) {
            var handle = new Key(owner, this, key, channel);
            pressed[(key, channel)] = handle;
            pending = started ? Send(pending, key, velocity, channel) : Connect(key, velocity, channel);
            started = true;
            ScheduleExpiry(33000);
            return handle;
        }

        internal void Release(int key, int channel, Key handle) {
            if (!pressed.TryGetValue((key, channel), out var current) || current != handle) return;
            pressed.Remove((key, channel));
            pending = Send(pending, key, 0, channel);
            if (pressed.Count == 0) ScheduleExpiry(2500);
        }

        async Task Send(Task previous, int key, int velocity, int channel) {
            await previous.ConfigureAwait(false);
            if (token.IsCancellationRequested || session == null || source == null) return;
            try {
                if (velocity > 0) await session.PressAsync(key, velocity, token, channel).ConfigureAwait(false);
                else await session.ReleaseAsync(key, token, channel).ConfigureAwait(false);
            } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) { Log.Warning(error, "Instrument keyboard input failed for {Name}", Plan.Name); }
        }

        internal Task Pending => pending;

        internal void Stop() {
            idle.Dispose();
            lifetime.Cancel();
            lifetime.Dispose();
        }
    }

    Keyboard GetKeyboard(UProject project, UTrack track, bool playing, bool recording) {
        var sound = LiveSound.ForTrack(track, playing ? MonitorLane : 0);
        if (keyboard != null && (keyboard.Plan.Sound != sound || !slots.TryGetValue(sound, out var current) || current.Lost))
            EndKeys();
        if (keyboard == null) {
            var plan = LiveInstrumentPlan.ForAssignment(project, track) with {
                Sound = sound, Draft = true, End = int.MaxValue / 2 - 1
            };
            var slot = Get(plan, CancellationToken.None);
            Volatile.Write(ref keyboard, new Keyboard(this, slot, plan, (float)project.Master.Gain, recording));
        }
        return keyboard;
    }

    // Wait for plug-in startup before the first count-in beat. Keep the
    // auxiliary synth warm through rests until the recording transport ends.
    internal async Task ArmKeyboard(UProject project, UTrack track, CancellationToken token) {
        Task<InstrumentAudition> ready;
        lock (gate) {
            token.ThrowIfCancellationRequested();
            var keys = GetKeyboard(project, track, playing: true, recording: true);
            ready = slots[keys.Plan.Sound].Instrument;
        }
        await ready.WaitAsync(token).ConfigureAwait(false);
    }

    internal IDisposable Press(UProject project, UTrack track, bool playing, int key, int velocity, int channel) {
        if (key is < 0 or > 127 || velocity is < 1 or > 127 || channel is < 1 or > 16)
            throw new ArgumentOutOfRangeException();
        lock (gate) return GetKeyboard(project, track, playing, recording: false).Press(key, velocity, channel);
    }

    internal Task PendingKeys { get { lock (gate) return keyboard?.Pending ?? Task.CompletedTask; } }

    internal void EndKeys() {
        lock (gate) {
            var active = Interlocked.Exchange(ref keyboard, null);
            if (active == null) return;
            active.Stop();
            if (active.Route != null && slots.Remove(active.Plan.Sound, out var extra)) _ = Task.Run(extra.Release);
        }
    }
}
