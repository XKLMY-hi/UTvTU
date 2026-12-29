using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using OpenUtau.Core.SignalChain.Effects;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.SignalChain;

/// <summary>
/// Mix one block per instrument/insert chain, then fan out its samples. There
/// is no second render of a stateful track when it has one or more sends.
/// All topology changes are prepared by the command thread. Only the audio
/// thread touches a bus's processing memory.
/// </summary>
internal sealed class TrackBusMix : ISignalSource {
    internal readonly record struct Input(UTrack Owner, ISignalSource Source, TrackRouting Routing);
    readonly record struct Tap(BusState Return, float Gain);
    readonly record struct Path(ISignalSource Source, BusState? Group, bool Audible, Tap[] Taps);
    sealed record Bus(UMixBus Definition, BusState State, float Left, float Right, bool ToMaster);
    sealed record Plan(Path[] Paths, Bus[] Groups, Bus[] Returns, bool Direct);
    readonly Input[] inputs;
    readonly bool effects;
    Plan plan;
    readonly float[] channel = new float[MixBuffer.Capacity];

    internal TrackBusMix(IEnumerable<Input> inputs, MixBusBank bank, bool effects = true) {
        this.inputs = inputs.ToArray();
        this.effects = effects;
        plan = Compile(bank, null, false);
    }

    internal void Reconfigure(MixBusBank bank, SetMixRoutingCommand? preview = null) {
        var next = Compile(bank, Volatile.Read(ref plan), true, preview);
        Volatile.Write(ref plan, next);
    }

    static float Gain(double db) => db <= -60 ? 0 : (float)Math.Pow(10, db / 20);
    Plan Compile(MixBusBank bank, Plan? previous, bool live, SetMixRoutingCommand? preview = null) {
        var nodes = bank.Buses.Where(b => effects || b.Kind == MixBusKind.Group).ToArray();
        bool soloGroups = nodes.Any(b => b.Solo && b.Kind == MixBusKind.Group);
        bool soloReturns = nodes.Any(b => b.Solo && b.Kind != MixBusKind.Group);
        var map = new Dictionary<Guid, Bus>();
        var prior = previous?.Groups.Concat(previous.Returns).ToDictionary(x => x.Definition.Id);
        foreach (var b in nodes) {
            // A stereo bus uses balance, not a second equal-power mono pan law.
            float gain = b.Muted ? 0 : Gain(b.GainDb);
            float left = gain * (float)Math.Cos(Math.Max(0, b.Pan) * Math.PI / 200);
            float right = gain * (float)Math.Cos(Math.Min(0, b.Pan) * Math.PI / 200);
            bool group = b.Kind == MixBusKind.Group;
            bool audible = group ? soloGroups ? b.Solo : !soloReturns : !soloReturns || b.Solo;
            var old = prior?.GetValueOrDefault(b.Id);
            var state = old != null && old.State.CanReuse(b) ? old.State : new BusState(b, left, right);
            map.Add(b.Id, new Bus(b, state, left, right, audible));
        }
        var paths = new Path[inputs.Length];
        for (int i = 0; i < inputs.Length; ++i) {
            var input = inputs[i];
            var routing = live ? preview?.Feeds.FirstOrDefault(f => ReferenceEquals(f.Track, input.Owner))?.After
                ?? input.Owner.Routing : input.Routing;
            // An active playback graph can outlive a deleted track until transport restarts.
            var group = routing.Group is { } id ? map.GetValueOrDefault(id) : null;
            bool direct = group == null;
            bool feed = !soloGroups || group?.Definition.Solo == true;
            var taps = effects && feed ? routing.Sends.Where(s => map.ContainsKey(s.Bus))
                .Select(s => new Tap(map[s.Bus].State, Gain(s.LevelDb))).ToArray() : [];
            paths[i] = new Path(input.Source, group?.State, feed && (!direct || !soloReturns), taps);
        }
        return new Plan(paths, map.Values.Where(b => b.Definition.Kind == MixBusKind.Group).ToArray(),
            map.Values.Where(b => b.Definition.Kind != MixBusKind.Group).ToArray(), nodes.Length == 0);
    }

    StereoPeaks? Meter(Guid id) {
        var current = Volatile.Read(ref plan);
        foreach (var bus in current.Groups) if (bus.Definition.Id == id) return bus.State.Peaks;
        foreach (var bus in current.Returns) if (bus.Definition.Id == id) return bus.State.Peaks;
        return null;
    }

    internal float ReadAndResetPeakDb(Guid id) => Meter(id)?.TakeMaximum(12) ?? -60f;
    internal (float Left, float Right) ReadAndResetChannels(Guid id) => Meter(id)?.Take() ?? (-60f, -60f);

    public bool IsReady(int position, int count) {
        foreach (var input in inputs) if (!input.Source.IsReady(position, count)) return false;
        return true;
    }

    public void Reset() {
        var current = Volatile.Read(ref plan);
        foreach (var input in inputs) input.Source.Reset();
        foreach (var bus in current.Groups) bus.State.Reset();
        foreach (var bus in current.Returns) bus.State.Reset();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public int Mix(int position, float[] buffer, int index, int count) {
        var current = Volatile.Read(ref plan);
        int end = 0;
        if (current.Direct) {
            foreach (var input in inputs) end = Math.Max(end, input.Source.Mix(position, buffer, index, count));
            return end;
        }
        // Bound working memory even for a large offline request.
        for (int n = 0; n < count; n += channel.Length) {
            int take = Math.Min(channel.Length, count - n);
            end = Math.Max(end, MixBlock(current, position + n, buffer, index + n, take));
        }
        return end;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    int MixBlock(Plan current, int position, float[] destination, int index, int count) {
        int end = 0;
        foreach (var bus in current.Groups) bus.State.Begin(bus, position, count);
        foreach (var bus in current.Returns) bus.State.Begin(bus, position, count);
        foreach (var path in current.Paths) {
            if (path.Group == null && path.Taps.Length == 0 && path.Audible) {
                end = Math.Max(end, path.Source.Mix(position, destination, index, count));
                continue;
            }
            Array.Clear(channel, 0, count);
            end = Math.Max(end, path.Source.Mix(position, channel, 0, count));
            if (path.Group != null) {
                if (!path.Audible) continue;
                path.Group.Apply(channel, position, count);
                MixBuffer.Sum(channel, 0, path.Group.Data, 0, count);
            } else if (path.Audible) MixBuffer.Sum(channel, 0, destination, index, count);
            foreach (var tap in path.Taps)
                MixBuffer.Send(channel, tap.Gain, tap.Return.Data, count);
        }
        foreach (var bus in current.Groups) bus.State.Finish(bus, position, destination, index, count);
        foreach (var bus in current.Returns) {
            var state = bus.State;
            int wetCount = state.Process(count);
            state.Apply(state.Data, position, count);
            state.Finish(bus, position, destination, index, count);
            if (bus.ToMaster && !bus.Definition.Muted && wetCount > 0)
                end = Math.Max(end, position + wetCount);
        }
        return end;
    }

    sealed class BusState {
        internal readonly float[] Data = new float[MixBuffer.Capacity];
        readonly UMixBus settings;
        readonly Freeverb? room;
        readonly float[]? delay;
        readonly int tail;
        internal readonly StereoPeaks Peaks = new();
        int cursor, remaining;
        float left, right, stepLeft, stepRight, targetLeft, targetRight;
        int ramp;
        Vector<float> stereo;

        internal BusState(UMixBus settings, float left, float right) {
            this.settings = settings;
            this.left = left;
            this.right = right;
            int rate = AudioSettings.SampleRate;
            if (settings.Kind == MixBusKind.Reverb) {
                room = new Freeverb(rate, 2);
                room.Configure(settings.RoomSize, .45, 1, 1, 0);
                tail = 2 * (int)Math.Ceiling(rate * Math.Min(30, Freeverb.DecaySeconds(settings.RoomSize, .45).low + .1));
            } else if (settings.Kind == MixBusKind.Delay) {
                delay = new float[2 * (int)Math.Max(1, Math.Round(rate * settings.DelayMs / 1000))];
                int repeats = settings.Feedback > 0 ? 1 + (int)Math.Ceiling(-4 / Math.Log10(settings.Feedback)) : 1;
                tail = Math.Min(rate * 2 * 30, delay.Length * repeats);
            }
        }

        internal bool CanReuse(UMixBus next) => next.Kind == settings.Kind && next.RoomSize == settings.RoomSize &&
            next.DelayMs == settings.DelayMs && next.Feedback == settings.Feedback;

        internal void Reset() {
            room?.Reset();
            if (delay != null) Array.Clear(delay);
            remaining = cursor = 0;
            Peaks.Clear();
        }

        internal void Begin(Bus bus, int position, int count) {
            Array.Clear(Data, 0, count);
            if (bus.Left != targetLeft || bus.Right != targetRight) {
                targetLeft = bus.Left;
                targetRight = bus.Right;
                Span<float> levels = stackalloc float[Vector<float>.Count];
                for (int i = 0; i < levels.Length; i += 2) {
                    levels[i] = targetLeft;
                    levels[i + 1] = targetRight;
                }
                stereo = new Vector<float>(levels);
            }
            ramp = left == bus.Left && right == bus.Right ? 0 : Math.Min((count + (position & 1) + 1) / 2, 128);
            if (ramp > 0) {
                stepLeft = (bus.Left - left) / ramp;
                stepRight = (bus.Right - right) / ramp;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal void Apply(float[] samples, int position, int count) {
            int i = 0;
            // One ramp step per stereo frame; both sides reach the target together.
            for (; i < count; ++i) {
                int frame = ((i + (position & 1)) >> 1) + 1;
                if (frame >= ramp) break;
                samples[i] *= ((position + i) & 1) == 0 ? left + stepLeft * frame : right + stepRight * frame;
            }
            if (targetLeft == 1 && targetRight == 1) return;
            if (Vector.IsHardwareAccelerated) {
                if (i < count && ((position + i) & 1) != 0) samples[i++] *= targetRight;
                for (; i <= count - Vector<float>.Count; i += Vector<float>.Count)
                    (new Vector<float>(samples, i) * stereo).CopyTo(samples, i);
            }
            for (; i < count; ++i) samples[i] *= ((position + i) & 1) == 0 ? targetLeft : targetRight;
        }

        internal void Finish(Bus bus, int position, float[] destination, int index, int count) {
            left = bus.Left;
            right = bus.Right;
            var (first, second) = MixBuffer.StereoPeak(Data, 0, count, bus.ToMaster ? destination : null, index);
            Peaks.Push(position, first, second);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal int Process(int count) {
            // Account only for audible input. Silence between clips and a stopped
            // instrument must not restart a new tail on every callback.
            for (int j = count - 1; j >= 0; --j) {
                if (Math.Abs(Data[j]) <= 1e-8f) continue;
                remaining = tail + ((j / 2) + 1) * 2;
                break;
            }
            if (remaining <= 0) {
                // The detector treats sub-threshold input as silence. Never leak
                // that unprocessed dry input from a wet-only return.
                Array.Clear(Data, 0, count);
                return 0;
            }
            int n = Math.Min(count, remaining);
            if (room != null) {
                room.Process(Data, 0, count);
                if ((count & 1) != 0) Data[count - 1] = 0;
            }
            else if (delay != null) {
                float feedback = (float)settings.Feedback;
                for (int i = 0; i < count; ++i) {
                    float wet = delay[cursor];
                    delay[cursor] = Data[i] + feedback * wet;
                    Data[i] = wet;
                    if (++cursor == delay.Length) cursor = 0;
                }
            }
            remaining -= n;
            if (remaining == 0) {
                if (n < count) Array.Clear(Data, n, count - n);
                room?.Reset();
                if (delay != null && settings.Feedback != 0) Array.Clear(delay);
                cursor = 0;
            }
            return n;
        }
    }
}
