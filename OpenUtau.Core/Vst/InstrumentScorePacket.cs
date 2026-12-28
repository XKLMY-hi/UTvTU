using System;
using System.Buffers;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Vst;

// Private, same-build pipe only. The command header carries the number of
// notes. Keep project files, offline job files and plug-in state independent
// of this encoding. No JSON property names or temporary arrays per MIDI note.
internal static class InstrumentScorePacket {
    const int Chunk = 1024;
    static readonly int Size = Unsafe.SizeOf<InstrumentNote>();
    internal static readonly int Limit = (64 * 1024 * 1024) / Size;

    internal static async Task WriteAsync(Stream stream, InstrumentNote[] notes, CancellationToken token) {
        if (notes.Length > Limit) throw new InvalidDataException("Instrument score is too large.");
        if (notes.Length == 0) return;
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(Chunk, notes.Length) * Size);
        try {
            for (int start = 0; start < notes.Length; start += Chunk) {
                int n = Math.Min(notes.Length - start, Chunk);
                MemoryMarshal.AsBytes(notes.AsSpan(start, n)).CopyTo(buffer);
                await stream.WriteAsync(buffer.AsMemory(0, n * Size), token).ConfigureAwait(false);
            }
        } finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static async Task<InstrumentNote[]> ReadAsync(Stream stream, int count, CancellationToken token) {
        if (count < 0 || count > Limit) throw new InvalidDataException("Invalid instrument score length.");
        if (count == 0) return Array.Empty<InstrumentNote>();
        var notes = new InstrumentNote[count];
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(Chunk, count) * Size);
        try {
            for (int start = 0; start < count; start += Chunk) {
                int n = Math.Min(count - start, Chunk);
                await stream.ReadExactlyAsync(buffer.AsMemory(0, n * Size), token).ConfigureAwait(false);
                buffer.AsSpan(0, n * Size).CopyTo(MemoryMarshal.AsBytes(notes.AsSpan(start, n)));
            }
            return notes;
        } finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
