using System.IO.Compression;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>An underlying stream that fails in the middle of a flush, or of a write (<see cref="ManagedCompressions.Tests.UnderlyingFailures"/>).</summary>
public sealed class UnderlyingFailureTests
{
    [Theory]
    [InlineData(0, null)]
    [InlineData(6, null)]
    [InlineData(1, 1L << 20)]
    public Task A_flush_the_underlying_stream_interrupts_goes_on_only_if_nothing_is_lost(int preset, long? blockSize) =>
        ManagedCompressions.Tests.UnderlyingFailures.CheckAsync(
            s => new XzStream(s, new XzCompressionOptions { Preset = preset, BlockSize = blockSize }, leaveOpen: true),
            s => new XzStream(s, CompressionMode.Decompress),
            $"XzStream, preset {preset}, blocks of {blockSize?.ToString() ?? "any size"}");

    [Theory]
    [InlineData(0, null)]
    [InlineData(4, null)]
    [InlineData(1, 1L << 18)]
    public Task An_output_that_lost_a_write_is_never_ended(int preset, long? blockSize) =>
        ManagedCompressions.Tests.UnderlyingFailures.CheckLostWritesAsync(
            s => new XzStream(s, new XzCompressionOptions { Preset = preset, Check = XzCheck.None, BlockSize = blockSize }, leaveOpen: true),
            s => new XzStream(s, CompressionMode.Decompress),
            $"XzStream, preset {preset}, blocks of {blockSize?.ToString() ?? "any size"}");

    /// <summary><c>.lzma</c> has no checksum, and <see cref="LzmaStream"/> keeps its output until a write takes it: what a large write did not come to compress is lost all the same.</summary>
    [Fact]
    public Task An_lzma_output_that_lost_a_write_is_never_ended() =>
        ManagedCompressions.Tests.UnderlyingFailures.CheckLostWritesAsync(
            s => new LzmaStream(s, CompressionLevel.Fastest, leaveOpen: true), s => new LzmaStream(s, CompressionMode.Decompress), "LzmaStream");

    /// <summary>In one block, in blocks, and with blocks on several threads.</summary>
    [Theory]
    [InlineData(1, null, 1)]
    [InlineData(6, null, 1)]
    [InlineData(1, 1L << 18, 1)]
    [InlineData(1, 1L << 18, 3)]
    public async Task A_codec_lent_to_a_stream_comes_back_at_rest(int preset, long? blockSize, int degree)
    {
        var options = new XzCompressionOptions { Preset = preset, BlockSize = blockSize, MaxDegreeOfParallelism = degree };
        var encoder = new XzEncoder(options);
        var decoder = new XzDecoder(new XzDecompressionOptions { MaxDegreeOfParallelism = degree });
        await ManagedCompressions.Tests.LentCodecs.CheckEncoderAsync(s => new XzStream(s, encoder, leaveOpen: true), s => new XzStream(s, new XzEncoder(options), leaveOpen: true), $"preset {preset}");
        await ManagedCompressions.Tests.LentCodecs.CheckDecoderAsync(s => new XzStream(s, decoder), s => new XzStream(s, options, leaveOpen: true), $"preset {preset}");
    }

    [Fact]
    public async Task An_lzma_codec_lent_to_a_stream_comes_back_at_rest()
    {
        var encoder = new LzmaEncoder(LzmaOptions.FromPreset(1));
        var decoder = new LzmaDecoder();
        await ManagedCompressions.Tests.LentCodecs.CheckEncoderAsync(s => new LzmaStream(s, encoder, leaveOpen: true), s => new LzmaStream(s, new LzmaEncoder(LzmaOptions.FromPreset(1)), leaveOpen: true), "LzmaStream");
        await ManagedCompressions.Tests.LentCodecs.CheckDecoderAsync(s => new LzmaStream(s, decoder), s => new LzmaStream(s, CompressionLevel.Fastest, leaveOpen: true), "LzmaStream");
    }

    [Fact]
    public Task A_cancelled_call_throws_and_does_nothing() => ManagedCompressions.Tests.Cancellations.CheckAsync(
        s => new XzStream(s, CompressionLevel.Fastest, leaveOpen: true), s => new XzStream(s, CompressionMode.Decompress));

    [Fact]
    public Task A_cancelled_call_of_an_lzma_stream_throws_and_does_nothing() => ManagedCompressions.Tests.Cancellations.CheckAsync(
        s => new LzmaStream(s, CompressionLevel.Fastest, leaveOpen: true), s => new LzmaStream(s, CompressionMode.Decompress));

    [Theory]
    [InlineData(0, 1)]
    [InlineData(4, 1)]
    [InlineData(1, 3)]
    public Task A_content_that_met_no_memory_is_not_left_out_of_a_whole_file(int preset, int degree) => ManagedCompressions.Tests.StreamsOutOfMemory.CheckWriterAsync(
        160,
        s => new XzStream(s, new XzCompressionOptions { Preset = preset, MaxDegreeOfParallelism = degree, BlockSize = degree > 1 ? 1L << 18 : null }, leaveOpen: true),
        s => new XzStream(s, CompressionMode.Decompress),
        kibibytes: 40000);

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public Task An_lzma_content_that_met_no_memory_is_not_left_out_of_a_whole_file(int preset) => ManagedCompressions.Tests.StreamsOutOfMemory.CheckWriterAsync(
        160,
        s => new LzmaStream(s, LzmaOptions.FromPreset(preset), leaveOpen: true),
        s => new LzmaStream(s, CompressionMode.Decompress),
        kibibytes: 40000);

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public Task A_read_that_met_no_memory_is_not_read_past(int degree) => ManagedCompressions.Tests.StreamsOutOfMemory.CheckReaderAsync(
        96,
        s => new XzStream(s, new XzCompressionOptions { Preset = 1, BlockSize = degree > 1 ? 1L << 18 : null }, leaveOpen: true),
        s => new XzStream(s, new XzDecompressionOptions { MaxDegreeOfParallelism = degree }),
        kibibytes: 6000);

    [Fact]
    public Task An_lzma_read_that_met_no_memory_is_not_read_past() => ManagedCompressions.Tests.StreamsOutOfMemory.CheckReaderAsync(
        96,
        s => new LzmaStream(s, CompressionLevel.Fastest, leaveOpen: true),
        s => new LzmaStream(s, CompressionMode.Decompress),
        kibibytes: 6000);

    [Fact]
    public void A_stream_over_a_closed_one_neither_reads_nor_writes() => ManagedCompressions.Tests.UnderlyingFailures.CheckClosedUnderlying(
        s => new XzStream(s, CompressionMode.Compress), s => new XzStream(s, CompressionMode.Decompress));

    [Fact]
    public void An_lzma_stream_over_a_closed_one_neither_reads_nor_writes() => ManagedCompressions.Tests.UnderlyingFailures.CheckClosedUnderlying(
        s => new LzmaStream(s, CompressionMode.Compress), s => new LzmaStream(s, CompressionMode.Decompress));
}
