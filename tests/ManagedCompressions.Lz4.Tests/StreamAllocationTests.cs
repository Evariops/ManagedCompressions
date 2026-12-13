using System.IO;
using System.IO.Compression;
using ManagedCompressions.Tests;
using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// A ratchet: a new <see cref="Lz4Stream"/> allocates nothing but itself once the pool holds its codec and the
/// shared array pool its buffers, whatever the content's size, and the bounds below only ever go down.
/// The settings are those whose codec the pool keeps: a codec that holds more than the pool's limit is
/// left to the garbage collector, and the next stream makes its own.
/// </summary>
[Collection(nameof(PoolCollection))]
public sealed class StreamAllocationTests
{
    /// <summary>Bytes a new warm stream may allocate: the stream object. Never raise it.</summary>
    private const long MaxBytesPerStream = 120;

    [Theory]
    [InlineData(CompressionLevel.NoCompression, 1 << 10)]
    [InlineData(CompressionLevel.Fastest, 1 << 10)]
    [InlineData(CompressionLevel.Fastest, 64 << 10)]
    [InlineData(CompressionLevel.Fastest, 8 << 20)]
    [InlineData(CompressionLevel.SmallestSize, 1 << 10)]
    [InlineData(CompressionLevel.SmallestSize, 64 << 10)]
    [InlineData(CompressionLevel.SmallestSize, 8 << 20)]
    public void A_new_compressing_stream_allocates_only_itself(CompressionLevel level, int size)
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        long perStream = StreamAllocations.Compressing(
            s => new Lz4Stream(s, level, leaveOpen: true),
            s => new Lz4Stream(s, CompressionMode.Decompress, leaveOpen: true),
            StreamAllocations.Content(size),
            level == CompressionLevel.SmallestSize ? 3 : 10);
        Assert.True(perStream <= MaxBytesPerStream, $"{level}, {size} bytes: {perStream} bytes allocated per stream");
    }

    /// <summary>The stream created with a mode alone takes the pool's key without an options object.</summary>
    [Fact]
    public void A_new_compressing_stream_of_a_mode_allocates_only_itself()
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        long perStream = StreamAllocations.Compressing(
            s => new Lz4Stream(s, CompressionMode.Compress, leaveOpen: true),
            s => new Lz4Stream(s, CompressionMode.Decompress, leaveOpen: true),
            StreamAllocations.Content(64 << 10));
        Assert.True(perStream <= MaxBytesPerStream, $"{perStream} bytes allocated per stream");
    }

    [Theory]
    [InlineData(CompressionLevel.Fastest, 1 << 10)]
    [InlineData(CompressionLevel.Fastest, 64 << 10)]
    [InlineData(CompressionLevel.Fastest, 8 << 20)]
    [InlineData(CompressionLevel.SmallestSize, 8 << 20)]
    public void A_new_decompressing_stream_allocates_only_itself(CompressionLevel level, int size)
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        byte[] data = StreamAllocations.Content(size);
        byte[] compressed = StreamAllocations.Compress(s => new Lz4Stream(s, level, leaveOpen: true), data);
        long perStream = StreamAllocations.Decompressing(s => new Lz4Stream(s, CompressionMode.Decompress, leaveOpen: true), compressed, data);
        Assert.True(perStream <= MaxBytesPerStream, $"{level}, {size} bytes: {perStream} bytes allocated per stream");
    }
}
