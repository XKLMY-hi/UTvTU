using System;
using System.IO;
using System.Threading;
using System.Diagnostics;
using System.Text.Json;

namespace OpenUtau.Core.UTVocal;

internal sealed record Reply(JsonElement Header, byte[] Samples) {
    public string Id(string name) => Header.GetProperty(name).GetString() ?? throw new InvalidDataException();
    public bool Ok => Header.GetProperty("ok").GetBoolean();
}

// Use from a background renderer. One process owns its model and serves requests serially.
// The channel is only stdin and stdout. No socket, shared file or external program handles.
internal sealed class SingerProcess : IDisposable {
    readonly Process process;
    readonly Stream input;
    readonly BufferedStream output;
    readonly object gate = new();
    bool disposed;
    public JsonElement Ready { get; }
    internal bool IsAlive => !disposed && !process.HasExited;
    public SingerProcess(string python, string worker, string device, CancellationToken token = default) {
        token.ThrowIfCancellationRequested();
        if (device is not ("cpu" or "cuda")) throw new ArgumentException(nameof(device));
        var psi = new ProcessStartInfo(Path.GetFullPath(python)) {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            ArgumentList = { "-I", "-X", "utf8", "-B", "-u", Path.GetFullPath(worker), "--device", device },
        };
        process = Process.Start(psi) ?? throw new IOException("Worker unavailable");
        input = process.StandardInput.BaseStream;
        output = new BufferedStream(process.StandardOutput.BaseStream, 65536);
        try {
            using var cancel = token.Register(Abort);
            using var deadline = new Timer(_=>Abort(),null,120000,Timeout.Infinite);
            var first = Read();
            if (!first.Ok || first.Id("protocol") != "utvocal.local.editor.1"
                || first.Id("device") != device || first.Id("format") != "f32le"
                || first.Header.GetProperty("rate").GetInt32() != 48000
                || first.Header.GetProperty("hop").GetInt32() != 240 || first.Samples.Length != 0)
                throw new InvalidDataException("Unsupported singer protocol");
            Ready = first.Header;
            cancel.Dispose();
            token.ThrowIfCancellationRequested();
        } catch {
            Dispose();
            token.ThrowIfCancellationRequested();
            throw;
        }
    }
    Reply Read() {
        using var buffer = new MemoryStream();
        while (true) {
            var c = output.ReadByte();
            if (c == -1) throw new EndOfStreamException("Singer worker closed early");
            if (c == '\n') break;
            if (buffer.Length >= 8 * 1024 * 1024) throw new InvalidDataException("Response too long");
            buffer.WriteByte((byte)c);
        }
        var h = JsonSerializer.Deserialize<JsonElement>(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        int count = h.GetProperty("nbytes").GetInt32();
        if (count < 0 || count > 61 * 48000 * 4 || count % 4 != 0)
            throw new InvalidDataException("Invalid sample length");
        if (count != 0 && (h.GetProperty("samples").GetInt32() != count/4
            || h.GetProperty("rate").GetInt32() != 48000))
            throw new InvalidDataException("Invalid sample clock");
        var data = new byte[count];
        output.ReadExactly(data);
        return new Reply(h, data);
    }
    public Reply Request(object msg, bool allowRejection = false) {
        var line = JsonSerializer.SerializeToUtf8Bytes(msg);
        if (line.Length >= 8 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(msg));
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            Reply reply;
            try {
                using var deadline = new Timer(_=>Abort(),null,120000,Timeout.Infinite);
                input.Write(line);
                input.WriteByte((byte)'\n');
                input.Flush();
                reply = Read();
            } catch {
                Dispose();
                throw;
            }
            if (!reply.Ok && !allowRejection) throw new InvalidDataException(reply.Id("error"));
            return reply;
        }
    }
    public string Bind(byte[] voice, object? palette = null) =>
        Request(new { op = "bind", voice, palette }).Id("voice");
    public Reply Plan(object score, object? controls = null, object? previous = null) =>
        Request(new { op = "plan", score, controls, @base = previous });
    public Reply Render(Reply plan, string[] voices, object? controls = null, int seed = 421) {
        var id = plan.Id("plan");
        var key = plan.Header.GetProperty("trajectory").GetProperty("score").GetString();
        var r = Request(new { op = "render", plan = id, score_key = key, voices, controls, seed });
        if (r.Id("plan") != id || r.Id("score") != key || r.Samples.Length == 0)
            throw new InvalidDataException("Unexpected phrase");
        return r;
    }
    public void Abort() { try { if (!process.HasExited) process.Kill(entireProcessTree:true); } catch (InvalidOperationException) {} }
    public void Dispose() {
        lock (gate) {
            if (disposed) return;
            disposed = true;
            try {
                input.Close();
                if (!process.WaitForExit(3000)) {
                    process.Kill(entireProcessTree:false);
                    process.WaitForExit();
                }
            } finally {
                output.Dispose();
                process.Dispose();
            }
        }
    }
}
