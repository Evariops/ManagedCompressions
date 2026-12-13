using System;
using System.Buffers;
using ManagedCompressions.Tests;
using Xunit;

namespace ManagedCompressions.Zstd.Tests;

/// <summary>
/// Every Zstandard codec given <c>default</c>, <see cref="Array.Empty{T}"/> or an empty slice as its
/// source or its destination: the same outcomes, and never an exception (see <see cref="EmptySpans"/>).
/// </summary>
public sealed class EmptySpanTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(300_000)]
    public void Every_codec_does_the_same_with_any_empty_span(int length)
    {
        byte[] content = EmptySpans.Content(length, 3);
        byte[] compressed = new byte[ZstdCompressor.GetMaxCompressedLength(length)];
        Assert.Equal(OperationStatus.Done, new ZstdCompressor(3).Compress(content, compressed, out _, out int size));
        compressed = compressed[..size];
        int bound = ZstdCompressor.GetMaxCompressedLength(length) + 64;
        EmptySpans.Check(
            () =>
            {
                var decompressor = new ZstdDecompressor();
                return (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) => decompressor.Decompress(s, d, out c, out w);
            },
            compressed, length + 64, content, decoder: true, $"ZstdDecompressor, {length} bytes");
        EmptySpans.Check(
            () =>
            {
                var decoder = new ZstdDecoder();
                return (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) => decoder.Decompress(s, d, out c, out w);
            },
            compressed, length + 64, content, decoder: true, $"ZstdDecoder, {length} bytes");
        EmptySpans.Check(
            () =>
            {
                var compressor = new ZstdCompressor(3);
                return (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) => compressor.Compress(s, d, out c, out w);
            },
            content, 2 * bound, null, decoder: false, $"ZstdCompressor, {length} bytes");
        EmptySpans.Check(
            () =>
            {
                var encoder = new ZstdEncoder(3);
                return (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) => encoder.Compress(s, d, out c, out w, f);
            },
            content, 2 * bound, null, decoder: false, $"ZstdEncoder, {length} bytes");
    }
}
