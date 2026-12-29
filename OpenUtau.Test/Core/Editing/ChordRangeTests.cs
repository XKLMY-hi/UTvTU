using System;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.Core.Editing;

public class ChordRangeTests {
    [Fact]
    public void ScalePaletteAndAllInversionsRoundTrip() {
        foreach (int key in Enumerable.Range(0, 12)) {
            foreach (var scale in Enum.GetValues<UScaleMode>()) {
                foreach (int degree in Enumerable.Range(0, 7)) {
                    foreach (bool seventh in new[] { false, true }) {
                        string text = ChordSymbols.Degree(key, scale, degree, seventh);
                        Assert.True(ChordSymbols.TryRead(text, out int root, out var quality, out var bass), text);
                        Assert.Null(bass);
                        var pitches = ChordSymbols.Scale(scale).ToArray();
                        Assert.Equal((key + pitches[degree]) % 12, root);
                        var tones = ChordSymbols.Intervals(quality).ToArray();
                        Assert.Equal(seventh ? 4 : 3, tones.Length);
                        for (int i = 0; i < tones.Length; i++)
                            Assert.Equal((key + pitches[(degree + 2 * i) % 7]) % 12, (root + tones[i]) % 12);
                    }
                }
            }
            foreach (var quality in Enum.GetValues<UChordQuality>()) {
                var chord = UChord.Create(54, 678, key, quality, (key + 7) % 12);
                foreach (bool flats in new[] { true, false }) {
                    var name = ChordSymbols.Name(chord, flats);
                    Assert.True(ChordSymbols.TryRead(name, out int root, out var actual, out var bass));
                    Assert.Equal((key, quality, chord.Bass), (root, actual, bass));
                }
                var chart = new UChordChart(UScaleMode.Major, [chord]);
                var notes = new ChordRange(100, 200).ToMidi(chart);
                Assert.All(notes, n => Assert.True(n.IsValid() && n.Tick == 0 && n.Length == 100));
                Assert.Equal(chord.Bass, notes.Min(n => n.Key) % 12);
                Assert.Equal(ChordSymbols.Intervals(quality).ToArray().Select(i => (key + i) % 12).Order(),
                    notes.Skip(1).Select(n => n.Key % 12).Order());
            }
        }
    }

    [Theory]
    [InlineData("B♭M7/D", 10, UChordQuality.Major7, 2)]
    [InlineData("g♯ø7", 8, UChordQuality.HalfDiminished7, null)]
    [InlineData("C#5", 1, UChordQuality.Power, null)]
    [InlineData("FmMaj7/Ab", 5, UChordQuality.MinorMajor7, 8)]
    public void ParseCommonSpellings(string input, int root, UChordQuality quality, int? bass) {
        Assert.True(ChordSymbols.TryRead(input, out var r, out var q, out var b));
        Assert.Equal((root, quality, bass), (r, q, b));
    }

    [Fact]
    public void FillKeepsGapsExactEndAndOutsideMaterialEvenWhenTicksAreIndivisible() {
        var a = UChord.Create(40, 99, 0, UChordQuality.Minor);
        var b = UChord.Create(1100, 1814, 0, UChordQuality.Minor);
        var chart = new UChordChart(UScaleMode.HarmonicMinor, [a, b]);
        var project = OpenUtau.Core.Format.Ustx.Create();
        new SetHarmonyCommand(project, 0, chart).Execute();
        Assert.Equal(new ChordRange(40, 99), ChordRange.At(project, 98));
        Assert.Equal(new ChordRange(0, 40), ChordRange.At(project, -10));
        Assert.Equal(new ChordRange(1814, 1920), ChordRange.At(project, 1814));
        Assert.Equal(new ChordRange(120, 520), ChordRange.At(project, 98, 120, 520));
        var range = ChordRange.At(project, 99);
        Assert.Equal(new ChordRange(99, 1100), range);
        Assert.True(range.TryFill(chart, "Cm   -\nCm", out var filled, out _));
        Assert.Equal(432, filled.At(99)!.End);
        Assert.Null(filled.At(432));
        Assert.Equal(766, filled.At(1099)!.Start);
        Assert.Equal(1100, filled.At(1099)!.End);
        Assert.Equal(b, filled.At(1100));
        Assert.True(range.TryFill(filled, "Cm - Cm", out var same, out _));
        Assert.Same(filled, same);
        var notes = range.ToMidi(filled);
        Assert.Equal(8, notes.Count);
        Assert.Equal(new[] { 0, 667 }, notes.Select(n => n.Tick).Distinct());
        Assert.Equal(1001, notes.Max(n => n.Tick + n.Length));
        foreach (var text in new[] { "", "  ", "Cm x", "C/", "F/Eb/D", "C7*", "/", "C##", new string(' ', 2048),
                string.Join(' ', Enumerable.Repeat("Cm", ChordRange.MaxSlots + 1)) }) {
            Assert.False(range.TryFill(chart, text, out var invalid, out _));
            Assert.Same(chart, invalid);
        }
        Assert.False(new ChordRange(1, 2).TryFill(chart, "C C", out _, out _));
    }
}
