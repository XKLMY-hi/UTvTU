using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Vst;

// Absolute project frames. A seek into a swell must not restart its attack.
// A zero release fade lets the instrument's own tail ring freely.
internal readonly record struct InstrumentEnvelope(int Start, int End, int Attack, int Release) {
    internal bool Active => Attack != 0 || Release != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal float Gain(int frame) {
        if (frame < Start || Release > 0 && frame >= End) return 0;
        float gain = Attack > 0 && frame - Start < Attack ? (frame - Start) / (float)Attack : 1;
        if (Release > 0 && End - frame <= Release) gain *= (End - frame - 1) / (float)Release;
        return gain;
    }

    internal static InstrumentEnvelope Capture(TimeAxis axis, int tick, int length,
            int start, int end, NotePerformance performance) {
        int attack = Math.Min(length, performance.FadeInTicks);
        int release = Math.Min(length, performance.FadeOutTicks);
        int a = attack == 0 ? 0 : Math.Max(0, LiveInstrumentPlan.Frame(axis, checked(tick + attack)) - start);
        int r = release == 0 ? 0 : Math.Min(end - start,
            end - LiveInstrumentPlan.Frame(axis, checked(tick + length - release)));
        // Preserve the attack/release ratio on notes shorter than their two fades.
        int frames = end - start;
        if ((long)a + r > frames) {
            a = (int)Math.Round(a * (double)frames / ((long)a + r));
            r = frames - a;
        }
        return new(start, end, a, r);
    }
}

internal sealed partial record LiveInstrumentPlan {
    // Built-ins know their voice IDs. A hosted instrument may supply only a stereo
    // output, so isolate overlapping gain shapes while keeping chords together.
    internal InstrumentEnvelope[]? VoiceFades { get; init; }
    internal InstrumentEnvelope[]? OutputFades { get; init; }

    sealed class Layer {
        internal readonly List<InstrumentNote> Notes = new();
        internal readonly List<InstrumentEnvelope> Shapes = new();
    }

    internal IEnumerable<LiveInstrumentPlan> WithFades(Dictionary<int, InstrumentEnvelope> fades) {
        if (BuiltinInstruments.Contains(Sound.Uid)) {
            var byId = new InstrumentEnvelope[Notes.Length];
            foreach (var (id, shape) in fades) byId[id] = shape;
            yield return this with { VoiceFades = byId };
            yield break;
        }

        // No fade ever touches an unedited overlapping note. Reuse a layer
        // for every following non-overlapping envelope, even across parts.
        var normal = new List<InstrumentNote>();
        var layers = new List<Layer>();
        foreach (var n in Notes.OrderBy(n => n.Start).ThenBy(n => n.End)) {
            if (!fades.TryGetValue(n.Id, out var shape)) {
                normal.Add(n);
                continue;
            }
            var layer = layers.FirstOrDefault(l => l.Shapes[^1] == shape);
            if (layer == null) {
                layer = layers.FirstOrDefault(l => l.Shapes[^1].End <= shape.Start);
                if (layer == null) layers.Add(layer = new());
                layer.Shapes.Add(shape);
            }
            layer.Notes.Add(n);
        }
        // A monophonic passage with occasional fades needs no additional
        // plug-in at all. Unity segments restore full gain after a release.
        if (layers.Count == 1 && normal.Count > 0 && CanShare(normal, layers[0].Shapes)) {
            var shapes = layers[0].Shapes.Concat(normal.Select(n => new InstrumentEnvelope(
                (int)n.Start, (int)n.End, 0, 0))).OrderBy(s => s.Start).ToArray();
            yield return this with { OutputFades = shapes };
            yield break;
        }
        int lane = 0;
        if (normal.Count > 0) {
            yield return this with { Notes = normal.ToArray() };
            lane++;
        }
        foreach (var layer in layers) {
            yield return this with {
                Sound = LiveSound.ForTrack(Sound.Track!, lane++),
                First = layer.Shapes[0].Start,
                End = checked(layer.Shapes[^1].End + InstrumentTiming.TailSeconds * Rate),
                Notes = layer.Notes.ToArray(), OutputFades = layer.Shapes.ToArray()
            };
        }
    }

    static bool CanShare(List<InstrumentNote> notes, List<InstrumentEnvelope> shapes) {
        int i = 0;
        foreach (var note in notes) {
            while (i < shapes.Count && shapes[i].End <= note.Start) i++;
            if (i == shapes.Count) return true;
            if (shapes[i].Start < note.End) return false;
        }
        return true;
    }
}
