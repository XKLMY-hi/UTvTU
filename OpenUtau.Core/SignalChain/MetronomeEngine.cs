using System;
using System.Collections.Generic;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.SignalChain {
    class MetronomeEngine : ISignalSource {
        private const int MetronomeAttackMs = 5;
        private const int MetronomeBeatReleaseMs = 10;
        private const int MetronomeBarReleaseMs = 10;
        private const double AccentFrequencyOffset = 880;

        private static int SampleRate => AudioSettings.SampleRate;
        private static int Channels => AudioSettings.Channels;

        readonly MetronomeScheduler scheduler = new();
        readonly object lockObj = new();
        TimeAxis? playbackTimeAxis;

        // Render the two familiar sounds before playback. No generators,
        // format objects or params arrays are created on each beat.
        sealed class Click(bool accent) {
            readonly SineGenerator main = new(0, 1, MetronomeAttackMs,
                accent ? MetronomeBarReleaseMs : MetronomeBeatReleaseMs);
            readonly SineGenerator overtone = new(0, 1, MetronomeAttackMs,
                accent ? MetronomeBeatReleaseMs : MetronomeBeatReleaseMs / 2);
            readonly float[] data = new float[2 * (int)Math.Ceiling(
                Math.Max(MetronomeBeatReleaseMs, MetronomeBarReleaseMs) * SampleRate / 1000d)];
            float lastGain = float.NaN;

            internal float[] Samples() {
                double frequency = accent ? Preferences.Default.MetronomeHighFrequency : Preferences.Default.MetronomeLowFrequency;
                float gain = PlaybackManager.GetMetronomeGain();
                if (frequency != main.freq || gain != lastGain) {
                    Array.Clear(data);
                    main.MixImpulse(frequency, gain, data);
                    overtone.MixImpulse(frequency + AccentFrequencyOffset, gain, data);
                    lastGain = gain;
                }
                return data;
            }
        }

        readonly Click bar = new(true), beat = new(false);
        // Include negative offsets so a rounded onset on the last frame of a
        // buffer and any unfinished tail can both continue on the next read.
        readonly List<(float[] Samples, int Cursor)> pending = new(8);

        public bool Enabled { get; private set; }

        public MetronomeEngine() {
            bar.Samples();
            beat.Samples();
        }

        public bool IsReady(int position, int count) => true;

        public int Mix(int position, float[] buffer, int offset, int count) {
            lock (lockObj) {
                if (Enabled && playbackTimeAxis != null) ScheduleBuffer(position, count, playbackTimeAxis);
                int active = 0;
                for (int i = 0; i < pending.Count; ++i) {
                    var (samples, cursor) = pending[i];
                    int end = Math.Min(count, samples.Length - cursor);
                    for (int j = Math.Max(0, -cursor); j < end; ++j)
                        buffer[offset + j] += samples[cursor + j];
                    if (cursor + count < samples.Length) pending[active++] = (samples, cursor + count);
                }
                if (active < pending.Count) pending.RemoveRange(active, pending.Count - active);
            }
            return position + count;
        }

        public void SetEnabled(bool enabled, TimeAxis? timeAxis = null, int tick = -1) {
            lock (lockObj) {
                Enabled = enabled;
                if (!enabled) {
                    Stop();
                    return;
                }
                if (timeAxis != null && tick >= 0) {
                    playbackTimeAxis = timeAxis;
                    scheduler.Reset(timeAxis, tick);
                }
            }
        }

        public void Stop() {
            lock (lockObj) {
                pending.Clear();
                scheduler.Clear();
                playbackTimeAxis = null;
            }
        }

        public void StartPlayback(TimeAxis timeAxis, int tick) {
            ArgumentNullException.ThrowIfNull(timeAxis);
            lock (lockObj) {
                pending.Clear();
                playbackTimeAxis = timeAxis;
                if (Enabled) {
                    scheduler.Reset(timeAxis, tick);
                } else {
                    scheduler.Clear();
                }
            }
        }

        public void UpdateSchedule(TimeAxis timeAxis, int tick) {
            ArgumentNullException.ThrowIfNull(timeAxis);
            lock (lockObj) {
                if (!Enabled) {
                    scheduler.Clear();
                    return;
                }
                playbackTimeAxis = timeAxis;
                scheduler.Reset(timeAxis, tick);
            }
        }

        internal void Wrap(int tick) {
            lock (lockObj) {
                if (Enabled && playbackTimeAxis != null) scheduler.Reset(playbackTimeAxis, tick);
            }
        }

        void ScheduleBuffer(int position, int count, TimeAxis axis) {
            // Compare on the same sample grid as the transport. On a seek,
            // a beat can be a fraction of a sample before the rounded start.
            while (scheduler.IsScheduled) {
                long next = (long)Math.Round(scheduler.NextMs * SampleRate / 1000d) * Channels;
                if (next >= (long)position + count) break;
                if (next >= position) Queue(scheduler.NextBeat == 0, (int)(next - position));
                scheduler.Advance(axis);
            }
        }

        void Queue(bool accent, int offset) => pending.Add(((accent ? bar : beat).Samples(), -offset));

        // Count-in uses its own local clock before any backing audio is read.
        internal void PlayClick(bool accent, int startSampleOffset = 0) {
            lock (lockObj) Queue(accent, Math.Max(0, startSampleOffset) * Channels);
        }
    }
}
