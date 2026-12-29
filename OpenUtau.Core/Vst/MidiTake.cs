using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Vst;

// Channels are one-based like UInstrumentNote. A zero velocity is a release.
// The editor can monitor these edges immediately, before committing a complete take.
public readonly record struct PlayedKey(int Key, int Velocity, int Channel);

public sealed class MidiTake {
    readonly TimeAxis axis;
    readonly int origin, snap;
    readonly double startMs;
    readonly List<UInstrumentNote> notes = new();
    readonly Dictionary<(int Channel, int Key), UInstrumentNote> held = new();
    readonly HashSet<(int Channel, int Key)> sustained = new();
    readonly bool[] pedal = new bool[17];
    bool finished;
    int lastTick;

    public int Count => notes.Count + held.Count;
    public IReadOnlyList<UInstrumentNote> Completed => notes;
    public IReadOnlyCollection<UInstrumentNote> Active => held.Values;

    public MidiTake(TimeAxis axis, int origin, int snap = 0) {
        ArgumentNullException.ThrowIfNull(axis);
        if (snap < 0) throw new ArgumentOutOfRangeException(nameof(snap));
        this.axis = axis;
        this.origin = origin;
        this.snap = snap;
        startMs = axis.TickPosToMsPos(origin);
    }

    // Input time is relative to the first recorded sample, excluding preroll,
    // waiting for synthesis, and any backend buffering. Never quantize duration.
    public int TickAt(double milliseconds) {
        if (!double.IsFinite(milliseconds)) throw new ArgumentOutOfRangeException(nameof(milliseconds));
        return checked(axis.MsPosToTickPos(startMs + Math.Max(0, milliseconds)) - origin);
    }

    void End((int Channel, int Key) id, int tick, Action<PlayedKey>? monitor) {
        sustained.Remove(id);
        if (!held.Remove(id, out var note)) return;
        note.Length = Math.Max(1, tick - note.Tick);
        if (snap > 0) note.Tick = checked((int)Math.Round((double)note.Tick / snap, MidpointRounding.AwayFromZero) * snap);
        if (!note.IsValid()) throw new OverflowException();
        notes.Add(note);
        monitor?.Invoke(new PlayedKey(id.Key, 0, id.Channel));
    }

    // Short MIDI messages only. Pedal is baked into note lengths so that every
    // playback path, including frozen audio, hears exactly what was performed.
    public void Receive(double milliseconds, int status, int data1, int data2, Action<PlayedKey>? monitor = null) {
        if (finished || milliseconds < 0 || !double.IsFinite(milliseconds) ||
            status is < 0x80 or > 0xef || data1 is < 0 or > 127 || data2 is < 0 or > 127) return;
        int channel = 1 + (status & 15);
        int tick = lastTick = Math.Max(lastTick, TickAt(milliseconds));
        var id = (channel, data1);
        switch (status & 0xf0) {
            case 0x90 when data2 > 0:
                End(id, tick, monitor);
                held[id] = new UInstrumentNote { Tick = tick, Key = data1, Velocity = data2, Channel = channel };
                monitor?.Invoke(new PlayedKey(data1, data2, channel));
                break;
            case 0x90:
            case 0x80:
                if (pedal[channel] && held.ContainsKey(id)) sustained.Add(id);
                else End(id, tick, monitor);
                break;
            case 0xb0 when data1 == 64 || data1 == 121:
                pedal[channel] = data1 == 64 && data2 >= 64;
                if (!pedal[channel]) {
                    foreach (var key in sustained.Where(k => k.Channel == channel).ToArray())
                        End(key, tick, monitor);
                }
                break;
            case 0xb0 when data1 is 120 or 123:
                pedal[channel] = false;
                foreach (var key in held.Keys.Where(k => k.Channel == channel).ToArray())
                    End(key, tick, monitor);
                break;
        }
    }

    public IReadOnlyList<UInstrumentNote> Finish(double milliseconds) {
        if (!finished) {
            int end = Math.Max(lastTick, TickAt(milliseconds));
            foreach (var key in held.Keys.ToArray()) End(key, end, null);
            finished = true;
        }
        return notes.OrderBy(n => n.Tick).ThenBy(n => n.Channel).ThenBy(n => n.Key).ToArray();
    }
}
