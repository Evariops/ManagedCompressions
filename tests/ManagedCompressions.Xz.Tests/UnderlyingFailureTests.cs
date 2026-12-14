using System.IO.Compression;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>An underlying stream that fails in the middle of a flush (<see cref="ManagedCompressions.Tests.UnderlyingFailures"/>).</summary>
public sealed class UnderlyingFailureTests
{
    [Theory]
    [InlineData(0, null)]
    [InlineData(6, null)]
    [InlineData(1, 1L << 20)]
    public Task A_flush_the_underlying_stream_interrupts_is_finished_by_the_next_call(int preset, long? blockSize) =>
        ManagedCompressions.Tests.UnderlyingFailures.CheckAsync(
            s => new XzStream(s, new XzCompressionOptions { Preset = preset, BlockSize = blockSize }, leaveOpen: true),
            s => new XzStream(s, CompressionMode.Decompress),
            $"XzStream, preset {preset}, blocks of {blockSize?.ToString() ?? "any size"}");
}
