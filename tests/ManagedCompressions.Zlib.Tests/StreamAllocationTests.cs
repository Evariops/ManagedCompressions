using System.IO;
using System.IO.Compression;
using ManagedCompressions.Tests;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// A ratchet: a new <see cref="ZlibCompressionStream"/> allocates nothing but itself once the pool holds its codec and the
/// shared array pool its buffers, whatever the content's size, and the bounds below only ever go down.
/// The settings are those whose codec the pool keeps: a codec that holds more than the pool's limit is
/// left to the garbage collector, and the next stream makes its own.
/// </summary>
[Collection(nameof(PoolCollection))]
public sealed class StreamAllocationTests
{
    /// <summary>Bytes a new warm stream may allocate: the stream object. Never raise it.</summary>
    private const long MaxBytesPerStream = 88;

    [Theory]
    [InlineData(ZlibFormat.Deflate, CompressionLevel.NoCompression, 1 << 10)]
    [InlineData(ZlibFormat.Zlib, CompressionLevel.Fastest, 1 << 10)]
    [InlineData(ZlibFormat.Gzip, CompressionLevel.Fastest, 64 << 10)]
    [InlineData(ZlibFormat.Deflate, CompressionLevel.Fastest, 8 << 20)]
    [InlineData(ZlibFormat.Gzip, CompressionLevel.Optimal, 1 << 10)]
    [InlineData(ZlibFormat.Zlib, CompressionLevel.Optimal, 64 << 10)]
    [InlineData(ZlibFormat.Gzip, CompressionLevel.Optimal, 8 << 20)]
    [InlineData(ZlibFormat.Deflate, CompressionLevel.SmallestSize, 64 << 10)]
    [InlineData(ZlibFormat.Zlib, CompressionLevel.SmallestSize, 8 << 20)]
    public void A_new_compressing_stream_allocates_only_itself(ZlibFormat format, CompressionLevel level, int size)
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        long perStream = StreamAllocations.Compressing(
            s => new ZlibCompressionStream(s, level, format, leaveOpen: true),
            s => new ZlibCompressionStream(s, CompressionMode.Decompress, format, leaveOpen: true),
            StreamAllocations.Content(size),
            level == CompressionLevel.SmallestSize ? 3 : 10);
        Assert.True(perStream <= MaxBytesPerStream, $"{format}, {level}, {size} bytes: {perStream} bytes allocated per stream");
    }

    [Theory]
    [InlineData(ZlibFormat.Deflate, CompressionLevel.Fastest, 1 << 10)]
    [InlineData(ZlibFormat.Zlib, CompressionLevel.Optimal, 64 << 10)]
    [InlineData(ZlibFormat.Gzip, CompressionLevel.Optimal, 8 << 20)]
    [InlineData(ZlibFormat.Deflate, CompressionLevel.SmallestSize, 8 << 20)]
    public void A_new_decompressing_stream_allocates_only_itself(ZlibFormat format, CompressionLevel level, int size)
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        byte[] data = StreamAllocations.Content(size);
        byte[] compressed = StreamAllocations.Compress(s => new ZlibCompressionStream(s, level, format, leaveOpen: true), data);
        long perStream = StreamAllocations.Decompressing(s => new ZlibCompressionStream(s, CompressionMode.Decompress, format, leaveOpen: true), compressed, data);
        Assert.True(perStream <= MaxBytesPerStream, $"{format}, {level}, {size} bytes: {perStream} bytes allocated per stream");
    }
}
