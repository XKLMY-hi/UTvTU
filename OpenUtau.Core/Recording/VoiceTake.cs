using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.Wave;
using OpenUtau.Core.SignalChain;

namespace OpenUtau.Core.Recording;

/// <summary>Streams a single dry PCM16 channel to a new file. The device owns
/// Push. Complete or Dispose only after its last callback has drained.</summary>
public sealed class VoiceTake : IDisposable {
    const int Bytes = 2;
    readonly int rate = AudioSettings.SampleRate;
    readonly int shift, limit;
    readonly byte[] pending, silence = new byte[4096];
    readonly string path;
    WaveFileWriter? writer;
    int pendingBytes, frames, meter, clipped, interrupted, nextFlush;
    bool aligned;

    public int Frames => Volatile.Read(ref frames);
    public int SampleRate => rate;
    public bool Clipped => Volatile.Read(ref clipped) != 0;
    public bool Interrupted => Volatile.Read(ref interrupted) != 0;
    public bool Full => Frames >= limit;
    public double ReadPeak() => Interlocked.Exchange(ref meter, 0) / 32768d;

    public VoiceTake(string path, double lengthMs, int advanceMs) {
        if (!double.IsFinite(lengthMs) || lengthMs <= 0 || lengthMs > 3600000)
            throw new ArgumentOutOfRangeException(nameof(lengthMs));
        if (advanceMs is < -500 or > 500) throw new ArgumentOutOfRangeException(nameof(advanceMs));
        this.path = Path.GetFullPath(path);
        limit = Math.Max(1, ToFrames(lengthMs));
        shift = ToFrames(advanceMs);
        pending = new byte[rate / 2 * Bytes];
        nextFlush = rate;
        Directory.CreateDirectory(Path.GetDirectoryName(this.path)!);
        var stream = new FileStream(this.path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 32768);
        try {
            writer = new WaveFileWriter(stream, new WaveFormat(rate, Bytes * 8, 1));
        } catch {
            stream.Dispose();
            File.Delete(this.path);
            throw;
        }
    }

    int ToFrames(double ms) => checked((int)Math.Round(ms * rate / 1000));

    // Use the output clock to find the first audible frame and the input sample
    // count thereafter. Callback scheduling jitter must not cut or repeat samples.
    public void Push(byte[] buffer, int byteCount, double? heardAtEndMs) {
        ObjectDisposedException.ThrowIf(writer == null, this);
        if (byteCount < 0 || byteCount > buffer.Length || byteCount % Bytes != 0)
            throw new ArgumentOutOfRangeException(nameof(byteCount));
        if (byteCount == 0 || Full) return;
        int peak = 0;
        foreach (short value in MemoryMarshal.Cast<byte, short>(buffer.AsSpan(0, byteCount)))
            peak = Math.Max(peak, Math.Abs((int)value));
        if (peak >= 32767) Volatile.Write(ref clipped, 1);
        if (peak > Volatile.Read(ref meter)) Interlocked.Exchange(ref meter, peak);
        if (heardAtEndMs == null) {
            // Before the first poll, retain only a short lookback in memory.
            if (aligned && frames > 0) Volatile.Write(ref interrupted, 1);
            aligned = false;
            int take = Math.Min(pending.Length, byteCount);
            int keepBytes = Math.Min(pendingBytes, pending.Length - take);
            Buffer.BlockCopy(pending, pendingBytes - keepBytes, pending, 0, keepBytes);
            Buffer.BlockCopy(buffer, byteCount - take, pending, keepBytes, take);
            pendingBytes = keepBytes + take;
            return;
        }

        int end = ToFrames(heardAtEndMs.Value) - shift;
        if (!aligned) {
            if (end <= frames) {
                pendingBytes = 0;
                return;
            }
            int start = end - (pendingBytes + byteCount) / Bytes;
            // A missed start is represented by silence, never by moving the
            // first word earlier than the corresponding accompaniment.
            if (start > frames) {
                if (start - frames > rate / 10) Volatile.Write(ref interrupted, 1);
                while (frames < start && !Full)
                    Write(silence, 0, Math.Min(silence.Length / Bytes, start - frames) * Bytes);
            }
            int skip = Math.Max(0, frames - start) * Bytes;
            if (skip < pendingBytes) Write(pending, skip, pendingBytes - skip);
            int offset = Math.Max(0, skip - pendingBytes);
            pendingBytes = 0;
            Write(buffer, offset, byteCount - offset);
            aligned = true;
        } else {
            if (Math.Abs((long)frames + byteCount / Bytes - end) > rate / 4)
                Volatile.Write(ref interrupted, 1);
            Write(buffer, 0, byteCount);
        }
        if (frames >= nextFlush) {
            writer.Flush();
            nextFlush = frames + rate;
        }
    }

    void Write(byte[] data, int offset, int bytes) {
        bytes = Math.Min(bytes, (limit - frames) * Bytes);
        if (bytes <= 0) return;
        writer!.Write(data, offset, bytes);
        Volatile.Write(ref frames, frames + bytes / Bytes);
    }

    // Caller owns a completed take. Discarding a draft never removes any
    // project file, previous take, or input chosen by the user.
    public string Complete() {
        ObjectDisposedException.ThrowIf(writer == null, this);
        if (frames == 0) throw new InvalidOperationException("No input was recorded.");
        writer.Dispose();
        writer = null;
        return path;
    }

    public void Dispose() {
        var file = writer;
        writer = null;
        if (file == null) return;
        try { file.Dispose(); }
        finally { File.Delete(path); }
    }
}
