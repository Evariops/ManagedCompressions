using System.IO.Compression;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>An underlying stream that fails in the middle of a flush, or of a write (<see cref="ManagedCompressions.Tests.UnderlyingFailures"/>).</summary>
public sealed class UnderlyingFailureTests
{
    [Theory]
    [InlineData(CompressionLevel.Fastest)]
    [InlineData(CompressionLevel.Optimal)]
    public Task A_flush_the_underlying_stream_interrupts_goes_on_only_if_nothing_is_lost(CompressionLevel level) =>
        ManagedCompressions.Tests.UnderlyingFailures.CheckAsync(
            s => new Lz4Stream(s, level, leaveOpen: true), s => new Lz4Stream(s, CompressionMode.Decompress), $"Lz4Stream, {level}");

    [Theory]
    [InlineData(CompressionLevel.Fastest)]
    [InlineData(CompressionLevel.Optimal)]
    public Task An_output_that_lost_a_write_is_never_ended(CompressionLevel level) =>
        ManagedCompressions.Tests.UnderlyingFailures.CheckLostWritesAsync(
            s => new Lz4Stream(s, level, leaveOpen: true), s => new Lz4Stream(s, CompressionMode.Decompress), $"Lz4Stream, {level}");

    /// <summary>Blocks linked to the ones before and not, held to a whole block or not, on one thread and several.</summary>
    [Theory]
    [InlineData(0, false, 1)]
    [InlineData(0, true, 4)]
    [InlineData(9, false, 1)]
    public async Task A_codec_lent_to_a_stream_comes_back_at_rest(int level, bool independentBlocks, int degree)
    {
        var options = new Lz4FrameCompressionOptions { Level = level, IndependentBlocks = independentBlocks, MaxDegreeOfParallelism = degree };
        var encoder = new Lz4FrameEncoder(options);
        var decoder = new Lz4FrameDecoder();
        await ManagedCompressions.Tests.LentCodecs.CheckEncoderAsync(s => new Lz4Stream(s, encoder, leaveOpen: true), s => new Lz4Stream(s, new Lz4FrameEncoder(options), leaveOpen: true), $"L{level}");
        await ManagedCompressions.Tests.LentCodecs.CheckDecoderAsync(s => new Lz4Stream(s, decoder), s => new Lz4Stream(s, options, leaveOpen: true), $"L{level}");
    }

    [Fact]
    public Task A_cancelled_call_throws_and_does_nothing() => ManagedCompressions.Tests.Cancellations.CheckAsync(
        s => new Lz4Stream(s, CompressionLevel.Optimal, leaveOpen: true), s => new Lz4Stream(s, CompressionMode.Decompress));

    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    public Task A_content_that_met_no_memory_is_not_left_out_of_a_whole_file(int level) => ManagedCompressions.Tests.StreamsOutOfMemory.CheckWriterAsync(
        64,
        s => new Lz4Stream(s, new Lz4FrameEncoder(level), leaveOpen: true),
        s => new Lz4Stream(s, CompressionMode.Decompress),
        kibibytes: 1500);

    [Theory]
    [InlineData(0)]
    public Task A_read_that_met_no_memory_is_not_read_past(int level) => ManagedCompressions.Tests.StreamsOutOfMemory.CheckReaderAsync(
        64,
        s => new Lz4Stream(s, new Lz4FrameEncoder(level), leaveOpen: true),
        s => new Lz4Stream(s, new Lz4FrameDecoder()),
        kibibytes: 1500);

    [Fact]
    public void A_stream_over_a_closed_one_neither_reads_nor_writes() => ManagedCompressions.Tests.UnderlyingFailures.CheckClosedUnderlying(
        s => new Lz4Stream(s, CompressionMode.Compress), s => new Lz4Stream(s, CompressionMode.Decompress));
}
