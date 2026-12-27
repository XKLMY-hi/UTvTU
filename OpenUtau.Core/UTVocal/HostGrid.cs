// Conversion only. This file depends on public host render types, not test data.
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenUtau.Core.Render;

namespace OpenUtau.Core.UTVocal;

internal sealed class HostGrid {
    const int Rate = 48000, Hop = 240, Interval = 5;
    readonly RenderPhrase phrase;
    public readonly long Origin;
    public readonly int Length;
    public readonly JsonObject Score;

    static long Native(double ms) => checked((long)Math.Round(ms * (Rate/1000)));
    public static long Output(long sample, int rate) =>
        checked((long)Math.Round((decimal)sample * rate / Rate));

    // Editor diagnostics and the worker input share one validation path. Inspect never starts a worker.
    internal static UTVPhraseProblem? Inspect(RenderPhrase phrase,
            out IGrouping<int, RenderPhone>[] groups, out RenderNote[] notes) {
        groups = phrase.phones.GroupBy(p => p.noteIndex).ToArray();
        var ids = groups.Select(g => g.Key).ToHashSet();
        notes = phrase.notes.Where(n => ids.Contains(n.noteIndex)).ToArray();
        UTVPhraseProblem At(UTVProblemKind kind, RenderNote? note, int detail = 0) =>
            new(kind, note?.noteIndex ?? -1, phrase.position + (note?.position ?? 0), detail);
        if (notes.Length == 0 || notes.Length != groups.Length)
            return At(UTVProblemKind.NoteGroup, notes.FirstOrDefault() ?? phrase.notes.FirstOrDefault());
        for (int i = 0; i < notes.Length; i++) {
            var note = notes[i];
            if (note.noteIndex < 0 || note.noteIndex != groups[i].Key ||
                note.extends >= 0 || note.lyric.StartsWith("+", StringComparison.Ordinal))
                return At(UTVProblemKind.NoteGroup, note);
        }
        if (phrase.singer is UTVSinger bank) {
            long length = Native(phrase.endMs) - Native(phrase.positionMs);
            if (length <= 0 || length > (long)bank.Capabilities.MaxPhraseSeconds * Rate)
                return At(UTVProblemKind.Duration, notes[0], bank.Capabilities.MaxPhraseSeconds);
            foreach (var note in notes) {
                if ((uint)note.vocal.Voice >= bank.Voices.Length)
                    return At(UTVProblemKind.MissingVoice, note, note.vocal.Voice + 1);
            }
        }
        return null;
    }

    public HostGrid(RenderPhrase source) {
        phrase = source;
        // Use the group's phone offsets for duration, but retain the owning note's pitch and lyric.
        if (Inspect(phrase, out var groups, out var notes) is { } issue) {
            throw issue.Kind switch {
                UTVProblemKind.Duration => new InvalidDataException(
                    $"UTVocal 2.1: phrases must be 1–{issue.Detail * 1000} ms. Split this phrase with a rest."),
                UTVProblemKind.MissingVoice => new InvalidDataException(
                    $"Unknown UTVocal voice {issue.Detail} for {source.singer.Name}. Select an installed voice on the note."),
                _ => new ArgumentException("UTVocal 2.1 requires ordered note groups without slurs"),
            };
        }
        Origin = Native(phrase.positionMs);
        Length = checked((int)(Native(phrase.endMs) - Origin));
        Score = JsonSerializer.SerializeToNode(new {
            samples = Length,
            notes = notes.Select((n,i) => new {
                lyric = n.lyric, midi = n.tone,
                start = Native(groups[i].First().positionMs) - Origin,
                end = Native(groups[i].Last().endMs) - Origin
            })
        }).AsObject();
    }

    double Tick(int i, int lead) {
        double ms = (Origin - lead + (i+.5)*Hop)*1000.0/Rate;
        return phrase.timeAxis.MsPosToNonExactTickPos(ms) - phrase.position;
    }

    double[] Values(JsonObject plan, out int lead) {
        lead = plan["lead"].GetValue<int>();
        var data = plan["cents_from_A4"].Deserialize<double[]>();
        if (plan["rate"].GetValue<int>() != Rate || plan["hop"].GetValue<int>() != Hop
            || plan["samples"].GetValue<int>() != Length || lead < 0
            || data.Length != (Length + lead + Hop - 1)/Hop || data.Any(v => !double.IsFinite(v)))
            throw new InvalidDataException("Different score or pitch clock");
        return data;
    }

    public RenderPitchResult Preview(JsonObject doc) {
        var values = Values(doc["plan"].AsObject(), out int lead);
        bool[] mask = doc["editable"].Deserialize<bool[]>();
        if (mask.Length != values.Length) throw new InvalidDataException("Wrong validity length");
        return new RenderPitchResult {
            ticks = Enumerable.Range(0, values.Length).Select(i => (float)Tick(i, lead)).ToArray(),
            tones = values.Select(v => (float)(69+v/100)).ToArray(), voiced = mask
        };
    }

    // An edited host curve is already absolute MIDI cents, including PITD.
    public JsonObject Final(JsonObject plan) {
        var values = Values(plan, out int lead);
        var pitches = phrase.pitches;
        for (int i = 0; i < values.Length; ++i) {
            double pos = Math.Clamp((Tick(i, lead)+phrase.leading)/Interval, 0, pitches.Length-1);
            int lo = (int)pos, hi = Math.Min(lo+1, pitches.Length-1);
            values[i] = pitches[lo] + (pos-lo)*(pitches[hi]-pitches[lo]) - 6900;
        }
        var result = plan.DeepClone().AsObject();
        result["cents_from_A4"] = JsonSerializer.SerializeToNode(values);
        return result;
    }

    public RenderResult Audio(JsonObject header, float[] audio, int rate, int lead) {
        long first = Output(Origin-lead, rate), stop = Output(Origin+Length, rate);
        long zero = Output(Origin, rate);
        if (header["rate"].GetValue<int>() != rate || header["origin"].GetValue<long>() != first
            || header["lead"].GetValue<long>() != zero-first || header["native_lead"].GetValue<int>() != lead
            || header["native_samples"].GetValue<int>() != Length+lead || audio.Length != stop-first
            || audio.Any(v => !float.IsFinite(v)) || !audio.Any(v => v != 0))
            throw new InvalidDataException("Misaligned or invalid render");
        return new RenderResult {
            positionMs = zero * 1000.0 / rate, leadingMs = (zero-first) * 1000.0 / rate,
            estimatedLengthMs = audio.Length * 1000.0 / rate, samples = audio
        };
    }
}
