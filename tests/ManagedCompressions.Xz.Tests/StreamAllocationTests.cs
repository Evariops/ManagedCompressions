using System.IO;
using System.IO.Compression;
using ManagedCompressions.Tests;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// A ratchet: a new <see cref="XzStream"/> or <see cref="LzmaStream"/> allocates nothing but itself once the pool holds its codec and the
/// shared array pool its buffers, whatever the content's size, and the bounds below only ever go down.
/// The settings are those whose codec the pool keeps: a codec that holds more than the pool's limit is
/// left to the garbage collector, and the next stream makes its own.
/// </summary>
[Collection(nameof(PoolCollection))]
public sealed class StreamAllocationTests
{
    /// <summary>Bytes a new warm <see cref="XzStream"/> may allocate: the stream object. Never raise it.</summary>
    private const long MaxBytesPerXzStream = 112;

    /// <summary>Bytes a new warm <see cref="LzmaStream"/> may allocate: the stream object. Never raise it.</summary>
    private const long MaxBytesPerLzmaStream = 104;

    /// <summary>
    /// At <see cref="CompressionLevel.Optimal"/>, preset 6, the window and the trees take 9 bytes per byte
    /// of content: those of a content of 1 MiB are more than the pool keeps of the buffers that grow, and
    /// the next stream grows its own. The contents here stay under that.
    /// </summary>
    [Theory]
    [InlineData(CompressionLevel.Fastest, 1 << 10)]
    [InlineData(CompressionLevel.Fastest, 64 << 10)]
    [InlineData(CompressionLevel.Fastest, 4 << 20)]
    [InlineData(CompressionLevel.Optimal, 1 << 10)]
    [InlineData(CompressionLevel.Optimal, 64 << 10)]
    [InlineData(CompressionLevel.Optimal, 256 << 10)]
    public void A_new_compressing_stream_allocates_only_itself(CompressionLevel level, int size)
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        byte[] data = StreamAllocations.Content(size);
        long xz = StreamAllocations.Compressing(s => new XzStream(s, level, leaveOpen: true), s => new XzStream(s, CompressionMode.Decompress, leaveOpen: true), data, 4);
        long lzma = StreamAllocations.Compressing(s => new LzmaStream(s, level, leaveOpen: true), s => new LzmaStream(s, CompressionMode.Decompress, leaveOpen: true), data, 4);
        Assert.True(xz <= MaxBytesPerXzStream && lzma <= MaxBytesPerLzmaStream, $"{level}, {size} bytes: {xz} bytes allocated per XzStream, {lzma} per LzmaStream");
    }

    [Theory]
    [InlineData(CompressionLevel.Fastest, 1 << 10)]
    [InlineData(CompressionLevel.Fastest, 64 << 10)]
    [InlineData(CompressionLevel.Fastest, 4 << 20)]
    [InlineData(CompressionLevel.Optimal, 64 << 10)]
    [InlineData(CompressionLevel.Optimal, 1 << 20)]
    public void A_new_decompressing_stream_allocates_only_itself(CompressionLevel level, int size)
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        byte[] data = StreamAllocations.Content(size);
        byte[] file = StreamAllocations.Compress(s => new XzStream(s, level, leaveOpen: true), data);
        long xz = StreamAllocations.Decompressing(s => new XzStream(s, CompressionMode.Decompress, leaveOpen: true), file, data, 4);
        file = StreamAllocations.Compress(s => new LzmaStream(s, level, leaveOpen: true), data);
        long lzma = StreamAllocations.Decompressing(s => new LzmaStream(s, CompressionMode.Decompress, leaveOpen: true), file, data, 4);
        Assert.True(xz <= MaxBytesPerXzStream && lzma <= MaxBytesPerLzmaStream, $"{level}, {size} bytes: {xz} bytes allocated per XzStream, {lzma} per LzmaStream");
    }
}
