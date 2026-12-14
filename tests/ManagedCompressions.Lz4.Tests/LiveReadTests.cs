using System.IO.Compression;
using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// What an <see cref="Lz4Stream"/> writer flushes is read before it writes on (<see cref="ManagedCompressions.Tests.LiveReads"/>),
/// on several threads too: they only hash the content of the reads that take 4 MiB and more, and the
/// blocks decode on the reading thread.
/// </summary>
public sealed class LiveReadTests
{
    [Theory]
    [InlineData(CompressionLevel.Fastest)]
    [InlineData(CompressionLevel.Optimal)]
    [InlineData(CompressionLevel.SmallestSize)]
    public void What_a_writer_flushes_is_read_before_it_writes_on(CompressionLevel level) =>
        ManagedCompressions.Tests.LiveReads.Check(
            s => new Lz4Stream(s, level, leaveOpen: true), s => new Lz4Stream(s, CompressionMode.Decompress), $"Lz4Stream, {level}");

    [Fact]
    public void What_a_writer_flushes_is_read_before_it_writes_on_several_threads() =>
        ManagedCompressions.Tests.LiveReads.Check(
            s => new Lz4Stream(s, new Lz4FrameCompressionOptions { ContentChecksum = true }, leaveOpen: true),
            s => new Lz4Stream(s, new Lz4FrameDecompressionOptions { MaxDegreeOfParallelism = 4 }),
            "Lz4Stream with a content checksum, read on 4 threads",
            [1, 1000, 6 << 20, 70_000, 5 << 20, 7]);
}
