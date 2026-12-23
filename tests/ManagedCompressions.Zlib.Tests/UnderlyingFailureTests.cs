using System.IO.Compression;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>An underlying stream that fails in the middle of a flush, or of a write (<see cref="ManagedCompressions.Tests.UnderlyingFailures"/>).</summary>
public sealed class UnderlyingFailureTests
{
    [Theory]
    [InlineData(CompressionLevel.Fastest, ZlibFormat.Gzip)]
    [InlineData(CompressionLevel.Optimal, ZlibFormat.Zlib)]
    public Task A_flush_the_underlying_stream_interrupts_is_finished_by_the_next_call(CompressionLevel level, ZlibFormat format) =>
        ManagedCompressions.Tests.UnderlyingFailures.CheckAsync(
            s => new ZlibCompressionStream(s, level, format, leaveOpen: true), s => new ZlibCompressionStream(s, CompressionMode.Decompress, format), $"ZlibCompressionStream, {level}, {format}");

    /// <summary>Raw DEFLATE, which has no checksum to betray what is missing, above all.</summary>
    [Theory]
    [InlineData(CompressionLevel.Fastest, ZlibFormat.Deflate)]
    [InlineData(CompressionLevel.Optimal, ZlibFormat.Deflate)]
    [InlineData(CompressionLevel.Optimal, ZlibFormat.Gzip)]
    [InlineData(CompressionLevel.Fastest, ZlibFormat.Zlib)]
    public Task An_output_that_lost_a_write_is_never_ended(CompressionLevel level, ZlibFormat format) =>
        ManagedCompressions.Tests.UnderlyingFailures.CheckLostWritesAsync(
            s => new ZlibCompressionStream(s, level, format, leaveOpen: true), s => new ZlibCompressionStream(s, CompressionMode.Decompress, format), $"ZlibCompressionStream, {level}, {format}");
}
