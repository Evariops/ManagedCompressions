using System.IO;
using System.IO.Compression;
using ManagedCompressions.Tests;
using Xunit;

namespace ManagedCompressions.Zstd.Tests.Streaming;

/// <summary>
/// A ratchet: a new <see cref="ZstdStream"/> allocates nothing but itself once the pool holds its codec and the
/// shared array pool its buffers, whatever the content's size, and the bounds below only ever go down.
/// The settings are those whose codec the pool keeps: a codec that holds more than the pool's limit is
/// left to the garbage collector, and the next stream makes its own.
/// </summary>
[Collection(nameof(PoolCollection))]
public sealed class StreamAllocationTests
{
    /// <summary>Bytes a new warm stream may allocate: the stream object. Never raise it.</summary>
    private const long MaxBytesPerStream = 144;

    [Theory]
    [InlineData(CompressionLevel.NoCompression, 1 << 10)]
    [InlineData(CompressionLevel.Fastest, 1 << 10)]
    [InlineData(CompressionLevel.Fastest, 64 << 10)]
    [InlineData(CompressionLevel.Fastest, 4 << 20)]
    [InlineData(CompressionLevel.Optimal, 1 << 10)]
    [InlineData(CompressionLevel.Optimal, 64 << 10)]
    [InlineData(CompressionLevel.Optimal, 4 << 20)]
    public void A_new_compressing_stream_allocates_only_itself(CompressionLevel level, int size)
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        long perStream = StreamAllocations.Compressing(
            s => new ZstdStream(s, level, leaveOpen: true),
            s => new ZstdStream(s, CompressionMode.Decompress, leaveOpen: true),
            StreamAllocations.Content(size));
        Assert.True(perStream <= MaxBytesPerStream, $"{level}, {size} bytes: {perStream} bytes allocated per stream");
    }

    [Theory]
    [InlineData(CompressionLevel.Fastest, 1 << 10)]
    [InlineData(CompressionLevel.Fastest, 4 << 20)]
    [InlineData(CompressionLevel.Optimal, 64 << 10)]
    [InlineData(CompressionLevel.Optimal, 4 << 20)]
    [InlineData(CompressionLevel.SmallestSize, 1000)] // a window of 128 MiB declared, and little of it needed
    public void A_new_decompressing_stream_allocates_only_itself(CompressionLevel level, int size)
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        byte[] data = StreamAllocations.Content(size);
        byte[] compressed = StreamAllocations.Compress(s => new ZstdStream(s, level, leaveOpen: true), data);
        long perStream = StreamAllocations.Decompressing(s => new ZstdStream(s, CompressionMode.Decompress, leaveOpen: true), compressed, data);
        Assert.True(perStream <= MaxBytesPerStream, $"{level}, {size} bytes: {perStream} bytes allocated per stream");
    }
}
