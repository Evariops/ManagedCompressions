using System.IO.Compression;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>An underlying stream that fails in the middle of a flush, or of a write (<see cref="ManagedCompressions.Tests.UnderlyingFailures"/>).</summary>
public sealed class UnderlyingFailureTests
{
    [Theory]
    [InlineData(CompressionLevel.Fastest)]
    [InlineData(CompressionLevel.Optimal)]
    public Task A_flush_the_underlying_stream_interrupts_goes_on_only_if_nothing_is_lost(CompressionLevel level) =>
        ManagedCompressions.Tests.UnderlyingFailures.CheckAsync(
            s => new BrotliCompressionStream(s, level, leaveOpen: true), s => new BrotliCompressionStream(s, CompressionMode.Decompress), $"BrotliCompressionStream, {level}");

    [Theory]
    [InlineData(CompressionLevel.Fastest)]
    [InlineData(CompressionLevel.Optimal)]
    public Task An_output_that_lost_a_write_is_never_ended(CompressionLevel level) =>
        ManagedCompressions.Tests.UnderlyingFailures.CheckLostWritesAsync(
            s => new BrotliCompressionStream(s, level, leaveOpen: true), s => new BrotliCompressionStream(s, CompressionMode.Decompress), $"BrotliCompressionStream, {level}");

    [Fact]
    public Task A_cancelled_call_throws_and_does_nothing() => ManagedCompressions.Tests.Cancellations.CheckAsync(
        s => new BrotliCompressionStream(s, CompressionLevel.Optimal, leaveOpen: true), s => new BrotliCompressionStream(s, CompressionMode.Decompress));

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(5)]
    public Task A_content_that_met_no_memory_is_not_left_out_of_a_whole_file(int quality) => ManagedCompressions.Tests.StreamsOutOfMemory.CheckWriterAsync(
        96,
        s => new BrotliCompressionStream(s, quality, leaveOpen: true),
        s => new BrotliCompressionStream(s, CompressionMode.Decompress),
        kibibytes: 16000);

    [Theory]
    [InlineData(4)]
    public Task A_read_that_met_no_memory_is_not_read_past(int quality) => ManagedCompressions.Tests.StreamsOutOfMemory.CheckReaderAsync(
        96,
        s => new BrotliCompressionStream(s, quality, leaveOpen: true),
        s => new BrotliCompressionStream(s, CompressionMode.Decompress),
        kibibytes: 6000);

    [Fact]
    public void A_stream_over_a_closed_one_neither_reads_nor_writes() => ManagedCompressions.Tests.UnderlyingFailures.CheckClosedUnderlying(
        s => new BrotliCompressionStream(s, CompressionMode.Compress), s => new BrotliCompressionStream(s, CompressionMode.Decompress));
}
