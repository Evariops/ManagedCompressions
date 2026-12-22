using System.IO.Compression;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>An underlying stream that fails in the middle of a flush, or of a write (<see cref="ManagedCompressions.Tests.UnderlyingFailures"/>).</summary>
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

    [Theory]
    [InlineData(0, null)]
    [InlineData(4, null)]
    [InlineData(1, 1L << 18)]
    public Task An_output_that_lost_a_write_is_never_ended(int preset, long? blockSize) =>
        ManagedCompressions.Tests.UnderlyingFailures.CheckLostWritesAsync(
            s => new XzStream(s, new XzCompressionOptions { Preset = preset, Check = XzCheck.None, BlockSize = blockSize }, leaveOpen: true),
            s => new XzStream(s, CompressionMode.Decompress),
            $"XzStream, preset {preset}, blocks of {blockSize?.ToString() ?? "any size"}");

    /// <summary><c>.lzma</c> has no checksum, and <see cref="LzmaStream"/> keeps its output until a write takes it: what a large write did not come to compress is lost all the same.</summary>
    [Fact]
    public Task An_lzma_output_that_lost_a_write_is_never_ended() =>
        ManagedCompressions.Tests.UnderlyingFailures.CheckLostWritesAsync(
            s => new LzmaStream(s, CompressionLevel.Fastest, leaveOpen: true), s => new LzmaStream(s, CompressionMode.Decompress), "LzmaStream");
}
