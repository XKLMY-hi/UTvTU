using System;
using System.Collections.Generic;
using System.Linq;
using NAudio.Wave;

namespace OpenUtau.Core.Vst;

// Preview is independent of the project's audio transport. Only this worker owns its native synth.
// Commands are serialized with one audio block, never across a full phrase or a disk operation.
internal sealed class InstrumentPreviewSource : ISampleProvider, IVstInstrumentProcessor {
    const int Rate = InstrumentRender.Rate;
    const int Block = InstrumentRender.Block;
    const int MaxEvents = 4096;
    const int MaxKeys = 128 * 16;
    const int FirstLiveId = int.MaxValue - MaxKeys;
    readonly object sync = new();
    readonly IVstInstrumentProcessor instrument;
    readonly InstrumentPcm? monitor;
    readonly Action resetVoices;
    readonly InstrumentAudioBus[] outputs = { new(new[] { new float[Block], new float[Block] }) };
    readonly InstrumentEvent[] events = new InstrumentEvent[MaxEvents];
    readonly KeyState[] keys = new KeyState[MaxKeys];
    // Visit only active keys on each callback, including pedal-held notes.
    readonly int[] active = new int[MaxKeys];
    int activeCount;
    readonly Dictionary<int, InstrumentEvent> held = new(MaxEvents);
    readonly InstrumentPlayer empty;
    InstrumentPlayer timeline;
    bool needsReset;
    bool noteOffSinceReset;
    long cursor;
    long keyCursor;
    long end;
    bool closed;

    struct KeyState {
        public bool Active;
        public float Trigger;
        public long EarliestRelease;
        public long ReleaseAt;
    }

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2);
    public InstrumentPreviewSource(IVstInstrumentProcessor instrument, Action? resetVoices = null,
            InstrumentPcm? monitor = null) {
        this.instrument = instrument;
        this.monitor = monitor;
        this.resetVoices = resetVoices ?? instrument.ResetVoices;
        timeline = empty = new InstrumentPlayer(this, Array.Empty<InstrumentNote>());
    }

    public void Press(int key, int velocity, int channel = 1) {
        if (key is < 0 or > 127 || velocity is < 1 or > 127 || channel is < 1 or > 16)
            throw new ArgumentOutOfRangeException();
        lock (sync) {
            int id = key + 128 * (channel - 1);
            ref var state = ref keys[id];
            if (!state.Active && state.Trigger == 0) active[activeCount++] = id;
            state.Trigger = velocity / 127f;
            // Very short clicks can arrive together while a plug-in is loading.
            state.EarliestRelease = keyCursor + Rate / 8;
            state.ReleaseAt = keyCursor + Rate * 30; // Failsafe for a lost key-up or inactive UI.
        }
    }

    public void Release(int key, int channel = 1) {
        if (key is < 0 or > 127 || channel is < 1 or > 16) throw new ArgumentOutOfRangeException();
        lock (sync) {
            ref var state = ref keys[key + 128 * (channel - 1)];
            state.ReleaseAt = Math.Max(state.EarliestRelease, keyCursor);
        }
    }

    public double Play(InstrumentNote[] notes) {
        var player = new InstrumentPlayer(this, notes);
        long length = checked(notes.Max(n => n.End) + Rate * 2);
        if (length <= 0 || length > 3600L * Rate) throw new ArgumentOutOfRangeException(nameof(notes));
        lock (sync) {
            Reset(startPreview: true);
            timeline = player;
            end = length;
        }
        return length / (double)Rate;
    }

    public void Stop() {
        lock (sync) {
            Reset(startPreview: false);
            empty.Rewind();
            timeline = empty;
        }
    }

    void Reset(bool startPreview) {
        monitor?.Reset();
        // The arrangement producer normally released its own voices on stop.
        // Do not cycle an already idle (or newly loaded) native processor again.
        if (startPreview || needsReset) ReleaseVoices();
        Array.Clear(keys);
        activeCount = 0;
        cursor = end = keyCursor = 0;
    }

    // Wait out a callback already in progress and prevent any later callback touching the DLL.
    public void Close() {
        lock (sync) closed = true;
    }

    // One final processing block delivers any controller changes made while no keys were sounding.
    public byte[]? Capture(Func<byte[]?> save, Action? finishEditing = null) {
        lock (sync) {
            // Some controllers commit their last gesture when the native view detaches.
            finishEditing?.Invoke();
            needsReset = true;
            instrument.Process(cursor, Block, default, default, outputs);
            return save();
        }
    }

    public int Read(float[] buffer, int offset, int count) {
        if (count % 2 != 0) throw new ArgumentException("Stereo output must contain complete frames.");
        for (int start = 0; start < count; start += 2 * Block) {
            int frames = Math.Min(Block, (count - start) / 2);
            lock (sync) {
                if (closed) return 0;
                if (cursor >= end && !AnyKeys()) {
                    Array.Clear(buffer, offset + start, frames * 2);
                    continue;
                }
                timeline.Process(cursor, frames, default, outputs);
                var channels = outputs[0].Channels;
                for (int i = 0; i < frames; i++) {
                    buffer[offset + start + i * 2] = PreviewSample(channels[0][i]);
                    buffer[offset + start + i * 2 + 1] = PreviewSample(channels[1][i]);
                }
                monitor?.Write(cursor, buffer, offset + start, frames);
                cursor += frames;
            }
        }
        return count;
    }

    static float PreviewSample(float sample) =>
        float.IsFinite(sample) ? Math.Clamp(sample * .5f, -1f, 1f) : 0;

    bool AnyKeys() => activeCount > 0;

    // The standalone device and the project producer are mutually exclusive.
    // When streaming, share key state with the editor without opening a second audio device.
    internal bool Streaming { get; set; }
    void IVstInstrumentProcessor.ResetVoices() {
        lock (sync) ReleaseVoices();
    }

    void ReleaseVoices() {
        // setActive(false) alone can leave held voices in a resident synth.
        // End the exact IDs (including overlapping keys) and discard a bounded
        // amount of release before starting the next transport generation.
        int count = 0;
        foreach (var note in held.Values) {
            events[count++] = note with { Offset = 0, On = false, Velocity = 0 };
            if (count == MaxEvents) {
                instrument.Process(cursor, Block, events, default, outputs);
                cursor += Block;
                count = 0;
            }
        }
        // Prefetch may already have sent the last NoteOff just before
        // retirement. The plug-in can still have a release envelope even
        // with no held IDs. Drain it without sending duplicate NoteOffs.
        if (held.Count > 0 || noteOffSinceReset) {
            held.Clear();
            for (int i = 0; i < 16; i++) {
                instrument.Process(cursor, Block, events.AsSpan(0, count), default, outputs);
                cursor += Block;
                count = 0;
                if (outputs[0].Channels[0].AsSpan().IndexOfAnyExceptInRange(-.000001f, .000001f) < 0 &&
                        outputs[0].Channels[1].AsSpan().IndexOfAnyExceptInRange(-.000001f, .000001f) < 0) break;
            }
        }
        resetVoices();
        needsReset = false;
        noteOffSinceReset = false;
    }

    void IVstInstrumentProcessor.Process(long position, int frames, ReadOnlySpan<InstrumentEvent> scheduled,
            ReadOnlySpan<InstrumentAudioBus> inputs, ReadOnlySpan<InstrumentAudioBus> buses) {
        if (Streaming) {
            lock (sync) {
                cursor = position + frames;
                Dispatch(position, frames, scheduled, inputs, buses);
            }
        } else Dispatch(position, frames, scheduled, inputs, buses);
    }

    void Dispatch(long position, int frames, ReadOnlySpan<InstrumentEvent> scheduled,
            ReadOnlySpan<InstrumentAudioBus> inputs, ReadOnlySpan<InstrumentAudioBus> buses) {
        int count = 0;
        // Live edges are always at offset zero. Each key has its own ID outside the score ID range.
        int kept = 0;
        for (int index = 0; index < activeCount; ++index) {
            int i = active[index];
            ref var key = ref keys[i];
            if (key.Active && (key.Trigger > 0 || keyCursor >= key.ReleaseAt)) {
                events[count++] = new InstrumentEvent(0, FirstLiveId + i, false, i % 128, 0, i / 128, 0);
                key.Active = false;
                end = Math.Max(end, position + 2 * Rate);
            }
            if (key.Trigger > 0) {
                events[count++] = new InstrumentEvent(0, FirstLiveId + i, true, i % 128, key.Trigger, i / 128, 0);
                key.Active = true;
                key.Trigger = 0;
            }
            if (key.Active) active[kept++] = i;
        }
        activeCount = kept;
        if (scheduled.Length > events.Length - count) throw new InvalidOperationException("Too many events in one block.");
        scheduled.CopyTo(events.AsSpan(count));
        var block = events.AsSpan(0, count + scheduled.Length);
        needsReset = true;
        instrument.Process(position, frames, block, inputs, buses);
        // A physical key can span many repetitions of a short selection.
        keyCursor += frames;
        foreach (var e in block) {
            if (e.On) held[e.Id] = e;
            else {
                held.Remove(e.Id);
                noteOffSinceReset = true;
            }
        }
    }
}
