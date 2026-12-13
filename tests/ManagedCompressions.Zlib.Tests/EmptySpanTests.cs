using System;
using System.Buffers;
using ManagedCompressions.Tests;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// Every zlib codec given <c>default</c>, <see cref="Array.Empty{T}"/> or an empty slice as its source or
/// its destination: the same outcomes, and never an exception (see <see cref="EmptySpans"/>). The
/// decoders took <c>default</c> for room to spare, then wrote at address zero.
/// </summary>
public sealed class EmptySpanTests
{
    [Theory]
    [InlineData(ZlibFormat.Deflate)]
    [InlineData(ZlibFormat.Zlib)]
    [InlineData(ZlibFormat.Gzip)]
    public void Every_codec_does_the_same_with_any_empty_span(ZlibFormat format)
    {
        foreach (int length in new[] { 0, 1, 300_000 })
        {
            byte[] content = EmptySpans.Content(length, 3);
            byte[] compressed = new byte[ZlibCompressor.GetMaxCompressedLength(length, format)];
            Assert.True(new ZlibCompressor(6, format).TryCompress(content, compressed, out int size));
            compressed = compressed[..size];
            int bound = ZlibCompressor.GetMaxCompressedLength(length, format) + 64;
            string what = $"{format}, {length} bytes";
            EmptySpans.Check(
                () =>
                {
                    var decompressor = new ZlibDecompressor(format);
                    return (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) => decompressor.Decompress(s, d, out c, out w);
                },
                compressed, length + 64, content, decoder: true, $"ZlibDecompressor, {what}");
            EmptySpans.Check(
                () =>
                {
                    var decoder = new ZlibStreamDecoder(format);
                    return (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) => decoder.Decompress(s, d, out c, out w);
                },
                compressed, length + 64, content, decoder: true, $"ZlibStreamDecoder, {what}");
            EmptySpans.Check(
                () =>
                {
                    var compressor = new ZlibCompressor(6, format);
                    return (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) => compressor.Compress(s, d, out c, out w);
                },
                content, 2 * bound, null, decoder: false, $"ZlibCompressor, {what}");
            EmptySpans.Check(
                () =>
                {
                    var encoder = new ZlibStreamEncoder(6, format);
                    return (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) => encoder.Compress(s, d, out c, out w, f);
                },
                content, 2 * bound, null, decoder: false, $"ZlibStreamEncoder, {what}");
        }
    }
}
