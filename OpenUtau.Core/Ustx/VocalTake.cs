using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;

namespace OpenUtau.Core.Ustx;

// The same immutable performance can be named differently, moved with a clip or
// retained only by undo. All data inside an image is relative to the phrase.
internal sealed record TakeNote(int Tick, int Length, int Tone, string Lyric, string Yaml);
internal sealed record TakeCurve(string Key, int[] X, int[] Y);
internal sealed record TakeMask(string Key, int[] X, float[] Y);
internal sealed record TakeImage(Guid Id, int Length, TakeNote[] Notes, TakeCurve[] Curves, TakeMask[] Masks) {
    internal bool Same(TakeImage other) => Length == other.Length && Notes.SequenceEqual(other.Notes) &&
        Curves.Length == other.Curves.Length && Curves.Zip(other.Curves).All(pair =>
            pair.First.Key == pair.Second.Key && pair.First.X.SequenceEqual(pair.Second.X) &&
            pair.First.Y.SequenceEqual(pair.Second.Y)) &&
        Masks.Length == other.Masks.Length && Masks.Zip(other.Masks).All(pair =>
            pair.First.Key == pair.Second.Key && pair.First.X.SequenceEqual(pair.Second.X) &&
            pair.First.Y.SequenceEqual(pair.Second.Y));

    internal void Validate() {
        if (Id == Guid.Empty || Length < 10 || Notes is not { Length: > 0 } || Curves == null || Masks == null)
            throw new InvalidDataException("Incomplete vocal take.");
        int end = 0;
        foreach (var note in Notes) {
            if (note == null || note.Tick < end || note.Length < 10 || note.Length > Length - note.Tick ||
                    note.Tone is < 0 or > 127 || note.Lyric == null || string.IsNullOrEmpty(note.Yaml))
                throw new InvalidDataException("Invalid note in a vocal take.");
            end = note.Tick + note.Length;
        }
        var seen = new HashSet<string>();
        void Check(string key, int[] x, int count) {
            if (string.IsNullOrEmpty(key) || !seen.Add(key) || x == null || count == 0 || count != x.Length)
                throw new InvalidDataException("Incomplete vocal take curve.");
            int last = -1;
            foreach (int tick in x) {
                if (tick <= last || tick >= Length) throw new InvalidDataException("Invalid vocal take curve.");
                last = tick;
            }
        }
        foreach (var lane in Curves) Check(lane.Key, lane.X, lane.Y?.Length ?? 0);
        seen.Clear();
        foreach (var lane in Masks) {
            Check(lane.Key, lane.X, lane.Y?.Length ?? 0);
            if (lane.Y!.Any(v => !float.IsFinite(v))) throw new InvalidDataException("Invalid masked value.");
        }
    }
}

public readonly record struct VocalTakeNote(int Start, int Length, int Tone, string Lyric);

public sealed class VocalTake {
    internal TakeImage Image { get; }
    public Guid Id => Image.Id;
    public string Name { get; }
    public int Start { get; }
    public int End => Start + Image.Length;
    public int Count => Image.Notes.Length;
    public IEnumerable<VocalTakeNote> Notes => Image.Notes.Select(n => new VocalTakeNote(Start + n.Tick, n.Length, n.Tone, n.Lyric));

    internal VocalTake(TakeImage image, string name, int start) {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80 || name.Any(char.IsControl) ||
                (long)start + image.Length > int.MaxValue)
            throw new ArgumentException("takes.name.invalid");
        Image = image;
        Name = name.Trim();
        Start = start;
    }

    internal VocalTake Move(int delta) => new(Image, Name, checked(Start + delta));
    internal static ImmutableArray<VocalTake> Shift(ImmutableArray<VocalTake> versions, int delta) =>
        versions.IsEmpty || delta == 0 ? versions : versions.Select(t => t.Move(delta)).ToImmutableArray();
}
