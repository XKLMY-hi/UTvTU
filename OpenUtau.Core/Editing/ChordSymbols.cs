using System;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Editing;

// Pitch classes are stored as numbers. Keep the spelling consistent across
// the chord strip, the text editor, the MIDI preview and the vocal assistant.
public static class ChordSymbols {
    static readonly string[] Flats = ["C", "Db", "D", "Eb", "E", "F", "Gb", "G", "Ab", "A", "Bb", "B"];

    public static bool PreferFlats(int key, UScaleMode mode) =>
        (mode == UScaleMode.Major ? key : (key + 3) % 12) is 1 or 3 or 5 or 6 or 8 or 10;
    public static string Pitch(int pitch, bool flats) => flats ? Flats[pitch] : MusicMath.KeysInOctave[pitch].Item1;
    public static string Name(UChord chord, bool flats = false) => Name(chord.Root, chord.Quality, chord.Bass, flats);
    public static string Name(int root, UChordQuality quality, int? bass, bool flats) =>
        Pitch(root, flats) + Suffix(quality) + (bass is int b ? "/" + Pitch(b, flats) : "");

    public static ReadOnlySpan<int> Scale(UScaleMode mode) => mode switch {
        UScaleMode.Major => [0, 2, 4, 5, 7, 9, 11],
        UScaleMode.NaturalMinor => [0, 2, 3, 5, 7, 8, 10],
        UScaleMode.HarmonicMinor => [0, 2, 3, 5, 7, 8, 11],
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    public static string Suffix(UChordQuality quality) => quality switch {
        UChordQuality.Major => "", UChordQuality.Minor => "m", UChordQuality.Diminished => "dim",
        UChordQuality.Augmented => "aug", UChordQuality.Suspended2 => "sus2", UChordQuality.Suspended4 => "sus4",
        UChordQuality.Seventh => "7", UChordQuality.Major7 => "maj7", UChordQuality.Minor7 => "m7",
        UChordQuality.HalfDiminished7 => "m7b5", UChordQuality.Diminished7 => "dim7",
        UChordQuality.Sixth => "6", UChordQuality.Minor6 => "m6", UChordQuality.Add9 => "add9",
        UChordQuality.Power => "5", UChordQuality.MinorMajor7 => "mMaj7", UChordQuality.AugmentedMajor7 => "augMaj7",
        _ => throw new ArgumentOutOfRangeException(nameof(quality))
    };

    public static ReadOnlySpan<int> Intervals(UChordQuality quality) => quality switch {
        UChordQuality.Major => [0, 4, 7], UChordQuality.Minor => [0, 3, 7],
        UChordQuality.Diminished => [0, 3, 6], UChordQuality.Augmented => [0, 4, 8],
        UChordQuality.Suspended2 => [0, 2, 7], UChordQuality.Suspended4 => [0, 5, 7],
        UChordQuality.Seventh => [0, 4, 7, 10], UChordQuality.Major7 => [0, 4, 7, 11],
        UChordQuality.Minor7 => [0, 3, 7, 10], UChordQuality.HalfDiminished7 => [0, 3, 6, 10],
        UChordQuality.Diminished7 => [0, 3, 6, 9], UChordQuality.Sixth => [0, 4, 7, 9],
        UChordQuality.Minor6 => [0, 3, 7, 9], UChordQuality.Add9 => [0, 4, 7, 14],
        UChordQuality.Power => [0, 7], UChordQuality.MinorMajor7 => [0, 3, 7, 11],
        UChordQuality.AugmentedMajor7 => [0, 4, 8, 11],
        _ => throw new ArgumentOutOfRangeException(nameof(quality))
    };

    static readonly UChordQuality[] qualities = Enum.GetValues<UChordQuality>();

    // Derive the palette from the actual scale, including the raised seventh
    // of harmonic minor. No canned progressions.
    public static string Degree(int key, UScaleMode mode, int degree, bool seventh) {
        var scale = Scale(mode);
        Span<int> intervals = stackalloc int[seventh ? 4 : 3];
        for (int i = 0; i < intervals.Length; ++i) {
            int step = degree + 2 * i;
            intervals[i] = scale[step % 7] + (step / 7) * 12 - scale[degree];
        }
        foreach (var q in qualities)
            if (Intervals(q).SequenceEqual(intervals))
                return Name((key + scale[degree]) % 12, q, null, PreferFlats(key, mode));
        throw new InvalidOperationException("Missing diatonic chord quality.");
    }

    static bool ReadPitch(ref ReadOnlySpan<char> token, out int note) {
        note = -1;
        if (token.IsEmpty) return false;
        note = char.ToUpperInvariant(token[0]) switch {
            'C' => 0, 'D' => 2, 'E' => 4, 'F' => 5, 'G' => 7, 'A' => 9, 'B' => 11, _ => -1
        };
        if (note == -1) return false;
        token = token[1..];
        if (token.Length > 0 && token[0] is '#' or 'b') {
            note = (note + (token[0] == '#' ? 1 : 11)) % 12;
            token = token[1..];
        }
        return true;
    }

    public static bool TryRead(string text, out int root, out UChordQuality quality, out int? bass) {
        var token = text.Trim().Replace('♯', '#').Replace('♭', 'b').AsSpan();
        quality = 0;
        bass = null;
        if (!ReadPitch(ref token, out root)) return false;
        int slash = token.IndexOf('/');
        if (slash >= 0) {
            var tail = token[(slash + 1)..];
            if (!ReadPitch(ref tail, out int b) || !tail.IsEmpty) return false;
            bass = b;
            token = token[..slash];
        }
        if (token is "M7" or "Δ7") quality = UChordQuality.Major7;
        else if (token is "M" or "maj") quality = UChordQuality.Major;
        else if (token is "-" or "min") quality = UChordQuality.Minor;
        else if (token is "sus") quality = UChordQuality.Suspended4;
        else if (token is "ø7" or "ø") quality = UChordQuality.HalfDiminished7;
        else if (token is "+") quality = UChordQuality.Augmented;
        else if (token is "°") quality = UChordQuality.Diminished;
        else foreach (var q in qualities) {
            if (token.Equals(Suffix(q), StringComparison.OrdinalIgnoreCase)) {
                quality = q;
                break;
            }
        }
        return quality != 0;
    }
}
