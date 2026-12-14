using System.IO.Compression;
using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>What an <see cref="Lz4Stream"/> writer flushes is read before it writes on (<see cref="ManagedCompressions.Tests.LiveReads"/>).</summary>
public sealed class LiveReadTests
{
    [Theory]
    [InlineData(CompressionLevel.Fastest)]
    [InlineData(CompressionLevel.Optimal)]
    [InlineData(CompressionLevel.SmallestSize)]
    public void What_a_writer_flushes_is_read_before_it_writes_on(CompressionLevel level) =>
        ManagedCompressions.Tests.LiveReads.Check(
            s => new Lz4Stream(s, level, leaveOpen: true), s => new Lz4Stream(s, CompressionMode.Decompress), $"Lz4Stream, {level}");
}
