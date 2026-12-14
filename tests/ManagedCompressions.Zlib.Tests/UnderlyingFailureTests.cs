using System.IO.Compression;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>An underlying stream that fails in the middle of a flush (<see cref="ManagedCompressions.Tests.UnderlyingFailures"/>).</summary>
public sealed class UnderlyingFailureTests
{
    [Theory]
    [InlineData(CompressionLevel.Fastest, ZlibFormat.Gzip)]
    [InlineData(CompressionLevel.Optimal, ZlibFormat.Zlib)]
    public Task A_flush_the_underlying_stream_interrupts_is_finished_by_the_next_call(CompressionLevel level, ZlibFormat format) =>
        ManagedCompressions.Tests.UnderlyingFailures.CheckAsync(
            s => new ZlibCompressionStream(s, level, format, leaveOpen: true), s => new ZlibCompressionStream(s, CompressionMode.Decompress, format), $"ZlibCompressionStream, {level}, {format}");
}
