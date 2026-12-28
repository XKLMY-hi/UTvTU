using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

public sealed class InstrumentControlPipeTests {
    sealed record Message(int Generation, string State);

    sealed class FragmentedStream(int limit) : MemoryStream {
        public int AsyncReads { get; private set; }
        public int AsyncWrites { get; private set; }
        public int SyncWrites { get; private set; }

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(limit, buffer.Length)]);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
            AsyncReads++;
            return base.ReadAsync(buffer[..Math.Min(limit, buffer.Length)], cancellationToken);
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) {
            AsyncWrites++;
            return base.WriteAsync(buffer, cancellationToken);
        }
        public override void Write(byte[] buffer, int offset, int count) {
            SyncWrites++;
            base.Write(buffer, offset, count);
        }
    }

    [Fact]
    public async Task ShortTransportMessagesUseOneWriteAndReadWhenAvailable() {
        using var pipe = new FragmentedStream(4096);
        var channel = new InstrumentControlPipe(pipe);
        var message = new Message(3, "play");
        await channel.WriteAsync(message, default);
        Assert.Equal(1, pipe.AsyncWrites);
        pipe.Position = 0;
        Assert.Equal(message, channel.Read<Message>());
        pipe.SetLength(0);
        int previous = pipe.SyncWrites;
        channel.Write(message);
        Assert.Equal(previous + 1, pipe.SyncWrites);
        pipe.Position = 0;
        Assert.Equal(message, await channel.ReadReplyAsync<Message>(default));
        Assert.Equal(1, pipe.AsyncReads);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(7, 128)]
    [InlineData(65, 1020)]
    [InlineData(128, 65536)]
    [InlineData(1024, 17001)]
    public async Task FragmentedCommandsLeaveScoresIntactAndLargeRepliesRoundTrip(int readLimit, int stateSize) {
        using var pipe = new FragmentedStream(readLimit);
        var channel = new InstrumentControlPipe(pipe);
        var message = new Message(51, new string('x', stateSize));
        await channel.WriteAsync(message, default);
        pipe.WriteByte(37);
        pipe.Position = 0;
        Assert.Equal(message, channel.Read<Message>());
        Assert.Equal(37, pipe.ReadByte());

        pipe.SetLength(0);
        channel.Write(message);
        pipe.Position = 0;
        Assert.Equal(message, await channel.ReadReplyAsync<Message>(default));
        Assert.Equal(pipe.Length, pipe.Position);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(64 * 1024 * 1024 + 1)]
    public async Task RejectsInvalidFrameLengthsBeforeAllocation(int size) {
        using var pipe = new MemoryStream(BitConverter.GetBytes(size));
        var channel = new InstrumentControlPipe(pipe);
        Assert.Throws<InvalidDataException>(() => channel.Read<Message>());
        pipe.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => channel.ReadReplyAsync<Message>(default));
    }

    [Fact]
    public async Task ShortFrameAndUnsolicitedReplyFailInsteadOfDesynchronizingTheSession() {
        using var pipe = new MemoryStream();
        var channel = new InstrumentControlPipe(pipe);
        channel.Write(new Message(1, "a"));
        long end = pipe.Length;
        channel.Write(new Message(2, "b"));
        pipe.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => channel.ReadReplyAsync<Message>(default));
        pipe.SetLength(end - 1);
        pipe.Position = 0;
        await Assert.ThrowsAsync<EndOfStreamException>(() => channel.ReadReplyAsync<Message>(default));
        pipe.Position = 0;
        Assert.Throws<EndOfStreamException>(() => channel.Read<Message>());
    }

    [Fact]
    public async Task HostCancelsWhenAWorkerStallsMidReply() {
        var name = "utv-instrument-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Task.WhenAll(server.WaitForConnectionAsync(timeout.Token), client.ConnectAsync(timeout.Token));
        using var cancel = new CancellationTokenSource();
        var read = new InstrumentControlPipe(server).ReadReplyAsync<Message>(cancel.Token);
        // An unbuffered synchronous client needs a pending read before it writes.
        client.Write(BitConverter.GetBytes(1024));
        Assert.False(read.IsCompleted);
        cancel.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(timeout.Token));
        Assert.False(timeout.IsCancellationRequested);
        Assert.Equal(cancel.Token, error.CancellationToken);
    }

    [Fact]
    public async Task HostCanCancelWithoutReadingOrWritingAFrame() {
        using var pipe = new MemoryStream();
        var channel = new InstrumentControlPipe(pipe);
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            channel.WriteAsync(new Message(1, "open"), cancelled));
        Assert.Equal(0, pipe.Length);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.ReadReplyAsync<Message>(cancelled));
    }
}
