using System;
using System.Diagnostics;
using System.Threading;
using NAudio.Wave;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.SignalChain;

// The device position is expressed as float bytes per channel by IAudioOutput.
// Bind each incoming timestamp to the audible sample position. This keeps MIDI
// independent of the dispatcher and avoids counting silence while rendering.
public sealed class RecordClock {
    internal readonly int Rate = AudioSettings.SampleRate;
    internal readonly int Channels = AudioSettings.Channels;
    internal readonly int LeadFrames;
    internal readonly double BeatFrames;
    internal readonly bool Click;
    internal readonly TimeAxis Axis;
    internal readonly int Start;
    // The transport polls on the editor thread while the capture driver reads
    // on a worker. Publish time and position together, outside the audio callback.
    sealed record Sync(long Timestamp, double Milliseconds);
    volatile Sync? sync;
    int rendered;

    public RecordClock(UProject project, int start, bool countIn, bool click) {
        if (start < 0) throw new ArgumentOutOfRangeException(nameof(start));
        Start = start;
        Axis = project.timeAxis;
        Click = click;
        var signature = Axis.TimeSignatureAtTick(start);
        BeatFrames = Rate * 60d * 4 / (Axis.GetBpmAtTick(start) * signature.beatUnit);
        if (!double.IsFinite(BeatFrames) || BeatFrames < 1) throw new ArgumentException(nameof(project));
        LeadFrames = countIn ? checked((int)Math.Round(signature.beatPerBar * BeatFrames)) : 0;
    }

    internal int LimitTick => Axis.MsPosToTickPos(Math.Min(Axis.TickPosToMsPos(Start) + 3600000,
        (int.MaxValue / Channels - LeadFrames - Rate) * 1000d / Rate));

    internal void Produced(int frames) => Volatile.Write(ref rendered, frames);
    internal void Synchronize(long bytes, int waitingSamples, bool isWaiting) {
        double position = Math.Max(0, bytes / sizeof(float) - waitingSamples / Channels);
        sync = isWaiting ? null :
            new Sync(Stopwatch.GetTimestamp(), (position - LeadFrames) * 1000d / Rate);
    }

    // Use the timestamp from the input callback, independent of dispatcher latency.
    public double? At(long timestamp) {
        var current = sync;
        if (current == null) return null;
        double limit = (Volatile.Read(ref rendered) - LeadFrames) * 1000d / Rate;
        return Math.Min(limit, current.Milliseconds + Stopwatch.GetElapsedTime(current.Timestamp, timestamp).TotalMilliseconds);
    }

    public double? Now => At(Stopwatch.GetTimestamp());
    public int BeatsLeft => Now is { } current && current < 0
        ? (int)Math.Ceiling(-current * Rate / (BeatFrames * 1000)) : 0;
}

// A local overlay for a single take. It never toggles the project metronome or
// advances project time during the count-in. No backing audio is read early.
internal sealed class RecordOutput : ISampleProvider {
    readonly ISampleProvider music;
    readonly MasterAdapter master;
    readonly RecordClock clock;
    readonly MetronomeEngine lead = new();
    readonly MetronomeEngine click = new();
    readonly int first;
    int leadSamples, preWait, position, nextBeat;

    internal RecordOutput(ISampleProvider music, MasterAdapter master, RecordClock clock) {
        this.music = music;
        this.master = master;
        this.clock = clock;
        first = checked((int)(clock.Axis.TickPosToMsPos(clock.Start) * clock.Rate / 1000d) * clock.Channels);
        click.SetEnabled(clock.Click, clock.Axis, clock.Start);
    }

    public WaveFormat WaveFormat => music.WaveFormat;
    internal void Poll(long bytes) => clock.Synchronize(bytes, master.Waited + Volatile.Read(ref preWait),
        master.IsWaiting || Volatile.Read(ref position) == 0);

    public int Read(float[] buffer, int offset, int count) {
        int channels = clock.Channels;
        int prefix = Math.Min(count, clock.LeadFrames * channels - leadSamples);
        if (prefix > 0) {
            if (leadSamples == 0 && !master.ReadyForPlayback(count)) {
                Array.Clear(buffer, offset, count);
                Volatile.Write(ref preWait, preWait + count);
                return count;
            }
            Array.Clear(buffer, offset, prefix);
            while ((int)Math.Round(clock.BeatFrames * nextBeat) * channels < leadSamples + prefix) {
                int frame = (int)Math.Round(clock.BeatFrames * nextBeat);
                lead.PlayClick(nextBeat == 0, frame - leadSamples / channels);
                nextBeat++;
            }
            lead.Mix(leadSamples, buffer, offset, prefix);
            leadSamples += prefix;
            offset += prefix;
            count -= prefix;
        }
        int n = count == 0 ? 0 : music.Read(buffer, offset, count);
        int consumed = prefix + (master.IsWaiting ? 0 : n);
        if (clock.Click && n > 0 && !master.IsWaiting)
            click.Mix(first + (position + prefix - leadSamples), buffer, offset, n);
        Volatile.Write(ref position, position + consumed);
        clock.Produced(position / channels);
        return prefix + n;
    }
}
