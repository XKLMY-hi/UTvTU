using System;
using System.Collections.Generic;
using System.IO;

namespace OpenUtau.Core.Vst;

// Permanent sound identifiers belong to the project, never to the VST scanner.
// Only these exact keys select managed code. Unknown or absent plug-ins stay missing.
public static class BuiltinInstruments {
    public const string Piano = "utvtu:keys:piano:1";
    public const string Electric = "utvtu:keys:electric:1";
    public const string Bass = "utvtu:bass:1";
    public const string Pad = "utvtu:pad:1";
    public const string Drums = "utvtu:drums:1";

    public static bool Contains(string? uid) => uid is Piano or Electric or Bass or Pad or Drums;

    public static IEnumerable<VstPluginEntry> Sounds {
        get {
            yield return Sound(Piano, "Studio Piano");
            yield return Sound(Electric, "Tine Keys");
            yield return Sound(Bass, "Round Bass");
            yield return Sound(Pad, "Soft Pad");
            yield return Sound(Drums, "Studio Kit");
        }
    }

    static VstPluginEntry Sound(string uid, string name) => new() {
        Uid = uid, Name = name, Vendor = "UTvTU", Role = VstPluginRole.Instrument
    };

    internal static VstPluginEntry Resolve(string uid, string name, bool requireFile = false) {
        if (Contains(uid)) {
            foreach (var sound in Sounds) if (sound.Uid == uid) return sound;
        } else if (VstPluginRegistry.Inst.TryGet(uid) is { Type: VstPluginType.VST3,
                Role: VstPluginRole.Instrument } entry) {
            if (!requireFile || File.Exists(entry.Path) || Directory.Exists(entry.Path)) return entry;
        }
        if (requireFile) throw new FileNotFoundException("Missing VST3 instrument: " + name);
        throw new InvalidOperationException("Missing VST3 instrument: " + name);
    }
}

// All oscillator tables, envelopes and voice slots are private to a prepared device
// or immutable. Process is allocation free and never touches a file or registry.
internal sealed class BuiltinSynth : IVstInstrumentProcessor {
    const int Rate = InstrumentRender.Rate;
    const int Bits = 14;
    const int Size = 1 << Bits;
    const int Shift = 32 - Bits;
    const int Limit = 64;
    static readonly float[] sine = BuildSine();
    readonly Voice[] voices = new Voice[Limit];
    internal InstrumentEnvelope[]? VoiceFades { get; set; }
    readonly Tone[] tones = new Tone[128];
    readonly string uid;
    int count;

    readonly record struct Tone(uint Fundamental, uint Second, uint Third, uint Bell,
        float Body, float Overtones, float Strike, float Detune, float Attack, float Decay, float Damping, float Release);

    struct Voice {
        public int Id, Key, Age;
        public InstrumentEnvelope GainShape;
        public float Level, Envelope, Left, Right, Transient;
        public uint Phase, Second, Third, Bell;
        public bool Released;
    }

    static float[] BuildSine() {
        var table = new float[Size];
        for (int i = 0; i < Size; ++i) table[i] = (float)Math.Sin(2 * Math.PI * i / Size);
        return table;
    }

    static float Fall(double seconds) => (float)Math.Exp(-1 / (seconds * Rate));

    internal BuiltinSynth(string uid) {
        if (!BuiltinInstruments.Contains(uid)) throw new ArgumentException(nameof(uid));
        this.uid = uid;
        if (uid == BuiltinInstruments.Drums) {
            _ = Kit.Samples;
            return;
        }
        for (int key = 0; key < 128; key++) {
            double hz = 440 * Math.Pow(2, (key - 69) / 12d);
            uint Step(double partial) => hz * partial >= Rate * .48 ? 0 :
                (uint)Math.Round(hz * partial * 4294967296d / Rate);
            // Partial frequencies above the band have zero step and begin at zero.
            tones[key] = uid switch {
                BuiltinInstruments.Electric => new(Step(1), Step(2), Step(3.01), Step(6.97),
                    .8f, .14f, .43f, .12f, Fall(.003), Fall(2.5), Fall(.17), Fall(.095)),
                BuiltinInstruments.Bass => new(Step(1), Step(2), Step(3), Step(5.02),
                    .92f, .36f, .19f, .13f, Fall(.002), Fall(1.8), Fall(.09), Fall(.044)),
                BuiltinInstruments.Pad => new(Step(1), Step(.995), Step(1.005), Step(2.004),
                    .52f, .34f, .22f, .34f, Fall(.085), 1, Fall(1.8), Fall(.26)),
                _ => new(Step(1), Step(2.001), Step(1.002), Step(3.006),
                    .66f, .33f, .42f, .26f, Fall(.0016), Fall(1.7 / Math.Clamp(hz / 480, .65, 3.2)),
                    Fall(.28), Fall(.075))
            };
        }
    }

    public void ResetVoices() => count = 0;

    void Trigger(in InstrumentEvent e) {
        bool drum = uid == BuiltinInstruments.Drums;
        if (!e.On) {
            if (drum) return; // A kit hit plays to its natural end.
            for (int i = 0; i < count; i++) if (voices[i].Id == e.Id) voices[i].Released = true;
            return;
        }
        if (drum && e.Key is 42 or 44) {
            for (int i = 0; i < count; i++) if (voices[i].Key == 46) voices[i].Released = true;
        }
        int slot = count;
        if (count < Limit) count++;
        else {
            // Prefer an already decaying tail, then the quietest held note.
            slot = 0;
            for (int i = 1; i < count; i++) {
                ref var a = ref voices[i];
                ref var b = ref voices[slot];
                if (a.Released != b.Released ? a.Released : a.Level < b.Level) slot = i;
            }
        }
        float pan = drum ? e.Key switch { 42 or 44 or 46 => -.16f, 49 or 51 => .18f, _ => 0 }
            : uid == BuiltinInstruments.Bass ? 0 : Math.Clamp((e.Key - 60) * .004f, -.16f, .16f);
        voices[slot] = new Voice {
            GainShape = VoiceFades is { } fades && (uint)e.Id < fades.Length ? fades[e.Id] : default,
            Id = e.Id, Key = e.Key, Level = (drum ? .44f : .16f) * e.Velocity * (.5f + .5f * e.Velocity),
            Transient = e.Velocity, Left = 1 - pan, Right = 1 + pan
        };
    }

    public void Process(long samplePosition, int frames, ReadOnlySpan<InstrumentEvent> events,
            ReadOnlySpan<InstrumentAudioBus> inputs, ReadOnlySpan<InstrumentAudioBus> outputs) {
        var channels = outputs[0].Channels;
        Span<float> l = channels[0].AsSpan(0, frames), r = channels[1].AsSpan(0, frames);
        l.Clear();
        r.Clear();
        int start = 0;
        foreach (ref readonly var e in events) {
            if (e.Offset > start) Mix(l, r, start, e.Offset, (int)samplePosition);
            Trigger(e);
            start = e.Offset;
        }
        if (start < frames) Mix(l, r, start, frames, (int)samplePosition);
    }

    void Mix(Span<float> left, Span<float> right, int start, int end, int position) {
        for (int k = count - 1; k >= 0; k--) {
            ref var v = ref voices[k];
            bool done;
            if (uid == BuiltinInstruments.Drums) {
                var hit = Kit.Samples[v.Key];
                for (int i = start; i < end && v.Age < hit.Length; i++) {
                    float x = hit[v.Age++] * v.Level;
                    if (v.GainShape.Active) x *= v.GainShape.Gain(position + i);
                    left[i] += x * v.Left;
                    right[i] += x * v.Right;
                    if (v.Released) v.Level *= .992f;
                }
                done = v.Age == hit.Length;
            } else {
                ref readonly var t = ref tones[v.Key];
                float fade = v.Released ? t.Release : t.Decay;
                for (int i = start; i < end; i++) {
                    v.Envelope += (1 - v.Envelope) * (1 - t.Attack);
                    float x = (sine[v.Phase >> Shift] * t.Body +
                        sine[v.Second >> Shift] * t.Overtones * (.42f + .58f * v.Transient) +
                        sine[v.Third >> Shift] * t.Detune + sine[v.Bell >> Shift] * t.Strike * v.Transient)
                        * v.Level * v.Envelope;
                    if (v.GainShape.Active) x *= v.GainShape.Gain(position + i);
                    left[i] += x * v.Left;
                    right[i] += x * v.Right;
                    v.Phase += t.Fundamental;
                    v.Second += t.Second;
                    v.Third += t.Third;
                    v.Bell += t.Bell;
                    v.Transient *= t.Damping;
                    v.Level *= fade;
                }
                done = false;
            }
            if (done || v.Level < .000001f) voices[k] = voices[--count];
        }
    }

    // GM-keyed one-shots, synthesized once. No external samples or soundfont.
    static class Kit {
        internal static readonly float[][] Samples = Build();
        static float[][] Build() {
            var kit = new float[128][];
            var rim = Hit(37, 840, .075, .15, .01);
            Array.Fill(kit, rim);
            kit[35] = kit[36] = Hit(36, 53, .49, .075, .008);
            kit[38] = kit[40] = Hit(38, 184, .26, .77, .061);
            kit[39] = Hit(39, 540, .17, .93, .049);
            kit[42] = kit[44] = Hit(42, 8100, .09, 1, .018);
            kit[46] = Hit(46, 7400, .52, 1, .116);
            kit[49] = kit[57] = Hit(49, 5500, 1.35, 1, .28);
            kit[51] = kit[59] = Hit(51, 3200, .85, .79, .21);
            foreach (int note in new[] {41, 43, 45, 47, 48, 50})
                kit[note] = Hit(note, 86 * Math.Pow(2, (note - 41) / 12d), .39, .15, .03);
            kit[56] = Hit(56, 710, .2, .1, .06);
            return kit;
        }

        static float[] Hit(int key, double hz, double length, double noise, double decay) {
            var data = new float[(int)(Rate * length)];
            var random = new Random(key);
            double prev = 0, phase = 0;
            for (int i = 0; i < data.Length; i++) {
                double t = (double)i / Rate;
                phase += Math.Tau * hz * (1 + (key == 36 ? 2.4 : .22) * Math.Exp(-t * 96)) / Rate;
                double tone = Math.Sin(phase) * Math.Exp(-5 * t / length);
                double next = random.NextDouble() * 2 - 1;
                double air = (next - prev * .88) * Math.Exp(-t / decay) * (hz > 1000 ? .33 : .62);
                prev = next;
                data[i] = (float)(((1 - noise) * tone + noise * air) * Math.Min(1, (data.Length - i) / 160d));
            }
            return data;
        }
    }
}
