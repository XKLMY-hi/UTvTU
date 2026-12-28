using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Vst;

// One outstanding request per instrument. Only the serialized control loop uses
// this buffer. MIDI note arrays follow a command on the same stream, never a reply.
internal sealed class InstrumentControlPipe(Stream pipe) {
    const int Header = sizeof(int);
    const int MaxPayload = 64 * 1024 * 1024;
    readonly byte[] frame = new byte[1024];

    // Send small transport requests and acknowledgements in a single write.
    // Large plug-in states keep the original payload and avoid a second large copy.
    (int Length, byte[]? Remaining) Encode<T>(T data) {
        var payload = JsonSerializer.SerializeToUtf8Bytes(data);
        if (payload.Length > MaxPayload) throw new InvalidDataException("Instrument packet is too large.");
        BitConverter.TryWriteBytes(frame, payload.Length);
        if (payload.Length > frame.Length - Header) return (Header, payload);
        payload.CopyTo(frame, Header);
        return (Header + payload.Length, null);
    }

    int PayloadSize() {
        int size = BitConverter.ToInt32(frame);
        if (size is <= 0 or > MaxPayload) throw new InvalidDataException("Invalid instrument packet.");
        return size;
    }

    static T Decode<T>(ReadOnlySpan<byte> payload) where T : class =>
        JsonSerializer.Deserialize<T>(payload) ?? throw new InvalidDataException("Missing instrument data.");

    // Host operations must remain cancellable even if a plug-in hangs.
    internal async Task WriteAsync<T>(T data, CancellationToken token) {
        var (length, rest) = Encode(data);
        await pipe.WriteAsync(frame.AsMemory(0, length), token).ConfigureAwait(false);
        if (rest != null) await pipe.WriteAsync(rest, token).ConfigureAwait(false);
    }

    internal async Task<T> ReadReplyAsync<T>(CancellationToken token) where T : class {
        // The peer never sends unsolicited messages. Read as much of this one
        // reply as is ready, even if the first read only delivered a partial header.
        int received = await pipe.ReadAtLeastAsync(frame, Header, cancellationToken: token).ConfigureAwait(false) - Header;
        int size = PayloadSize();
        if (received > size) throw new InvalidDataException("Unexpected data after instrument reply.");
        if (received == size) return Decode<T>(frame.AsSpan(Header, size));
        var payload = new byte[size];
        frame.AsSpan(Header, received).CopyTo(payload);
        await pipe.ReadExactlyAsync(payload.AsMemory(received), token).ConfigureAwait(false);
        return Decode<T>(payload);
    }

    // The worker already dedicates a thread to commands. Keep it independent
    // of the thread pool, the audio producer and the plug-in's editor thread.
    internal void Write<T>(T data) {
        var (length, rest) = Encode(data);
        pipe.Write(frame, 0, length);
        if (rest != null) pipe.Write(rest);
    }

    internal T Read<T>() where T : class {
        // Do not read ahead here. The next bytes may belong to a binary score.
        pipe.ReadExactly(frame.AsSpan(0, Header));
        int size = PayloadSize();
        Span<byte> payload = size <= frame.Length ? frame.AsSpan(0, size) : new byte[size];
        pipe.ReadExactly(payload);
        return Decode<T>(payload);
    }
}
