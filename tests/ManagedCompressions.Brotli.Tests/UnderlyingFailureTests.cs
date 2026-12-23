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
    public Task A_flush_the_underlying_stream_interrupts_is_finished_by_the_next_call(CompressionLevel level) =>
        ManagedCompressions.Tests.UnderlyingFailures.CheckAsync(
            s => new BrotliCompressionStream(s, level, leaveOpen: true), s => new BrotliCompressionStream(s, CompressionMode.Decompress), $"BrotliCompressionStream, {level}");

    [Theory]
    [InlineData(CompressionLevel.Fastest)]
    [InlineData(CompressionLevel.Optimal)]
    public Task An_output_that_lost_a_write_is_never_ended(CompressionLevel level) =>
        ManagedCompressions.Tests.UnderlyingFailures.CheckLostWritesAsync(
            s => new BrotliCompressionStream(s, level, leaveOpen: true), s => new BrotliCompressionStream(s, CompressionMode.Decompress), $"BrotliCompressionStream, {level}");
}
