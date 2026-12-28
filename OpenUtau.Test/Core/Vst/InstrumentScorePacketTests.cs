using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

public sealed class InstrumentScorePacketTests {
    sealed class FragmentedStream : MemoryStream {
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(7, buffer.Length)]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(1024)]
    [InlineData(24001)]
    public async Task DenseScoresRoundTripWithoutConsumingTheNextCommand(int count) {
        var notes = Enumerable.Range(0, count).Select(i => new InstrumentNote(i, (long)i << 35,
            ((long)i << 35) + 12345678, i % 128, (i % 127 + 1) / 127f, i % 16, i % 3)).ToArray();
        using var pipe = new FragmentedStream();
        await InstrumentScorePacket.WriteAsync(pipe, notes, default);
        Assert.Equal(count * 36L, pipe.Length);
        pipe.WriteByte(42);
        pipe.Position = 0;
        var received = InstrumentScorePacket.Read(pipe, count, default);
        Assert.Equal(notes, received);
        Assert.Equal(42, pipe.ReadByte());
    }

    [Fact]
    public async Task RejectsInvalidSizesIncompleteAndCancelledTransfers() {
        using var pipe = new MemoryStream(new byte[35]);
        Assert.Throws<InvalidDataException>(() => InstrumentScorePacket.Read(pipe, -1, default));
        Assert.Throws<InvalidDataException>(() =>
            InstrumentScorePacket.Read(pipe, InstrumentScorePacket.Limit + 1, default));
        Assert.Throws<EndOfStreamException>(() => InstrumentScorePacket.Read(pipe, 1, default));
        var cancelled = new CancellationToken(true);
        Assert.ThrowsAny<OperationCanceledException>(() => InstrumentScorePacket.Read(pipe, 1, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            InstrumentScorePacket.WriteAsync(pipe, new InstrumentNote[1], cancelled));
    }
}
