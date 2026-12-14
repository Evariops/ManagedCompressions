using System.IO.Compression;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>What a <see cref="ZlibCompressionStream"/> writer flushes is read before it writes on (<see cref="ManagedCompressions.Tests.LiveReads"/>).</summary>
public sealed class LiveReadTests
{
    [Theory]
    [InlineData(CompressionLevel.Fastest, ZlibFormat.Zlib)]
    [InlineData(CompressionLevel.Optimal, ZlibFormat.Gzip)]
    [InlineData(CompressionLevel.SmallestSize, ZlibFormat.Deflate)]
    [InlineData(CompressionLevel.NoCompression, ZlibFormat.Zlib)]
    public void What_a_writer_flushes_is_read_before_it_writes_on(CompressionLevel level, ZlibFormat format) =>
        ManagedCompressions.Tests.LiveReads.Check(
            s => new ZlibCompressionStream(s, level, format, leaveOpen: true), s => new ZlibCompressionStream(s, CompressionMode.Decompress, format), $"ZlibCompressionStream, {level}, {format}");
}
