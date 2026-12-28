using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

public sealed class InstrumentScorePacketTests {
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(1024)]
    [InlineData(24001)]
    public async Task DenseScoresRoundTripWithoutConsumingTheNextCommand(int count) {
        var notes = Enumerable.Range(0, count).Select(i => new InstrumentNote(i, (long)i << 35,
            ((long)i << 35) + 12345678, i % 128, (i % 127 + 1) / 127f, i % 16, i % 3)).ToArray();
        using var pipe = new MemoryStream();
        await InstrumentScorePacket.WriteAsync(pipe, notes, default);
        Assert.Equal(count * 36L, pipe.Length);
        pipe.WriteByte(42);
        pipe.Position = 0;
        var received = await InstrumentScorePacket.ReadAsync(pipe, count, default);
        Assert.Equal(notes, received);
        Assert.Equal(42, pipe.ReadByte());
    }

    [Fact]
    public async Task RejectsInvalidSizesIncompleteAndCancelledTransfers() {
        using var pipe = new MemoryStream(new byte[35]);
        await Assert.ThrowsAsync<InvalidDataException>(() => InstrumentScorePacket.ReadAsync(pipe, -1, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            InstrumentScorePacket.ReadAsync(pipe, InstrumentScorePacket.Limit + 1, default));
        await Assert.ThrowsAsync<EndOfStreamException>(() => InstrumentScorePacket.ReadAsync(pipe, 1, default));
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => InstrumentScorePacket.ReadAsync(pipe, 1, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            InstrumentScorePacket.WriteAsync(pipe, new InstrumentNote[1], cancelled));
    }
}
