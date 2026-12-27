using System;
using System.IO.Compression;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Zstd.Tests.Streaming;

/// <summary>An underlying stream that fails in the middle of a flush, or of a write (<see cref="ManagedCompressions.Tests.UnderlyingFailures"/>).</summary>
public sealed class UnderlyingFailureTests
{
    [Theory]
    [InlineData(CompressionLevel.Fastest)]
    [InlineData(CompressionLevel.Optimal)]
    public Task A_flush_the_underlying_stream_interrupts_goes_on_only_if_nothing_is_lost(CompressionLevel level) =>
        ManagedCompressions.Tests.UnderlyingFailures.CheckAsync(
            s => new ZstdStream(s, level, leaveOpen: true), s => new ZstdStream(s, CompressionMode.Decompress), $"ZstdStream, {level}");

    [Theory]
    [InlineData(CompressionLevel.Fastest)]
    [InlineData(CompressionLevel.Optimal)]
    public Task An_output_that_lost_a_write_is_never_ended(CompressionLevel level) =>
        ManagedCompressions.Tests.UnderlyingFailures.CheckLostWritesAsync(
            s => new ZstdStream(s, level, leaveOpen: true), s => new ZstdStream(s, CompressionMode.Decompress), $"ZstdStream, {level}");

    /// <summary>With a dictionary too: the encoder keeps its own from one stream to the next.</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    [InlineData(9, true)]
    public async Task A_codec_lent_to_a_stream_comes_back_at_rest(int level, bool withDictionary)
    {
        byte[] dictionary = withDictionary ? new byte[5000] : [];
        new Random(4).NextBytes(dictionary);
        var options = new ZstdCompressionOptions { Level = level, Dictionary = dictionary, AppendChecksum = true };
        var decompression = new ZstdDecompressionOptions { Dictionary = dictionary };
        var encoder = new ZstdEncoder(options);
        var decoder = new ZstdDecoder(decompression);
        await ManagedCompressions.Tests.LentCodecs.CheckEncoderAsync(s => new ZstdStream(s, encoder, leaveOpen: true), s => new ZstdStream(s, new ZstdEncoder(options), leaveOpen: true), $"L{level}");
        await ManagedCompressions.Tests.LentCodecs.CheckDecoderAsync(s => new ZstdStream(s, decoder), s => new ZstdStream(s, options, leaveOpen: true), $"L{level}");
    }

    [Fact]
    public Task A_cancelled_call_throws_and_does_nothing() => ManagedCompressions.Tests.Cancellations.CheckAsync(
        s => new ZstdStream(s, CompressionLevel.Optimal, leaveOpen: true), s => new ZstdStream(s, CompressionMode.Decompress));

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(9)]
    public Task A_content_that_met_no_memory_is_not_left_out_of_a_whole_file(int level) => ManagedCompressions.Tests.StreamsOutOfMemory.CheckWriterAsync(
        96,
        s => new ZstdStream(s, new ZstdEncoder(level), leaveOpen: true),
        s => new ZstdStream(s, CompressionMode.Decompress),
        kibibytes: 8000);

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public Task A_read_that_met_no_memory_is_not_read_past(int level) => ManagedCompressions.Tests.StreamsOutOfMemory.CheckReaderAsync(
        96,
        s => new ZstdStream(s, new ZstdEncoder(level), leaveOpen: true),
        s => new ZstdStream(s, new ZstdDecoder()),
        kibibytes: 4000);

    [Fact]
    public void A_stream_over_a_closed_one_neither_reads_nor_writes() => ManagedCompressions.Tests.UnderlyingFailures.CheckClosedUnderlying(
        s => new ZstdStream(s, CompressionMode.Compress), s => new ZstdStream(s, CompressionMode.Decompress));
}
