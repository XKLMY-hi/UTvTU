using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace OpenUtau.Core.Vst;

// Off-line only. Keep exact samples in small pages so a long silent gap,
// an unused pre-roll or an empty tail costs only a page reference. A very
// quiet reverb is still audio: never gate a page using an amplitude threshold.
internal sealed class InstrumentSnapshot {
    internal const int PageSamples = 16384;
    static readonly float[] Silence = new float[PageSamples];
    readonly float[]?[] pages;
    internal int Count { get; }

    internal InstrumentSnapshot(Stream stream, int samples, int skip, CancellationToken token) {
        if (samples <= 0 || skip < 0) throw new ArgumentOutOfRangeException();
        Count = samples;
        pages = new float[1 + (samples - 1) / PageSamples][];
        skip = Math.Min(skip, samples);
        if (skip > 0) stream.Seek((long)skip * sizeof(float), SeekOrigin.Current);
        float[]? scratch = null;
        for (int i = skip / PageSamples; i < pages.Length; ++i) {
            token.ThrowIfCancellationRequested();
            int first = i * PageSamples;
            int offset = Math.Max(0, skip - first);
            int count = Math.Min(PageSamples, samples - first);
            scratch ??= new float[PageSamples];
            var data = scratch.AsSpan(offset, count - offset);
            stream.ReadExactly(MemoryMarshal.AsBytes(data));
            if (data.ContainsAnyExcept(0f)) {
                pages[i] = scratch;
                scratch = null;
            }
        }
    }

    internal float[] Read(int index, out int offset) {
        offset = index % PageSamples;
        return pages[index / PageSamples] ?? Silence;
    }
}
