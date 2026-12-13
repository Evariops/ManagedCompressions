using System;
using System.Buffers;
using ManagedCompressions.Tests;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// Every XZ and LZMA codec given <c>default</c>, <see cref="Array.Empty{T}"/> or an empty slice as its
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
        int bound = (int)XzCompressor.GetMaxCompressedLength(length) + 64;
        byte[] xz = new byte[bound];
        Assert.Equal(OperationStatus.Done, new XzCompressor(1).Compress(content, xz, out _, out int size));
        xz = xz[..size];
        byte[] lzma = Encode(new LzmaEncoder(1), content, bound);
        var raw = new LzmaRawEncoder(LzmaRawFormat.Lzma2, LzmaOptions.FromPreset(1));
        byte[] properties = raw.Properties.ToArray();
        byte[] lzma2 = Encode((s, d, f, out c, out w) => raw.Compress(s, d, out c, out w, f), content, bound);
        string what = $"{length} bytes";

        EmptySpans.Check(Decoding(() => new XzDecompressor()), xz, length + 64, content, decoder: true, $"XzDecompressor, {what}");
        EmptySpans.Check(Decoding(() => new XzDecoder()), xz, length + 64, content, decoder: true, $"XzDecoder, {what}");
        EmptySpans.Check(Decoding(() => new LzmaDecompressor()), lzma, length + 64, content, decoder: true, $"LzmaDecompressor, {what}");
        EmptySpans.Check(Decoding(() => new LzmaDecoder()), lzma, length + 64, content, decoder: true, $"LzmaDecoder, {what}");
        EmptySpans.Check(Decoding(() => new LzmaRawDecoder(LzmaRawFormat.Lzma2, properties)), lzma2, length + 64, content, decoder: true, $"LzmaRawDecoder, {what}");
        EmptySpans.Check(
            () =>
            {
                var compressor = new XzCompressor(1);
                return (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) => compressor.Compress(s, d, out c, out w);
            },
            content, 2 * bound, null, decoder: false, $"XzCompressor, {what}");
        EmptySpans.Check(
            () =>
            {
                var encoder = new XzEncoder(1);
                return (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) => encoder.Compress(s, d, out c, out w, f);
            },
            content, 2 * bound, null, decoder: false, $"XzEncoder, {what}");
        EmptySpans.Check(
            () =>
            {
                var encoder = new LzmaEncoder(1);
                return (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) => encoder.Compress(s, d, out c, out w, f);
            },
            content, 2 * bound, null, decoder: false, $"LzmaEncoder, {what}");
        EmptySpans.Check(
            () =>
            {
                var encoder = new LzmaRawEncoder(LzmaRawFormat.Lzma2, LzmaOptions.FromPreset(1));
                return (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) => encoder.Compress(s, d, out c, out w, f);
            },
            content, 2 * bound, null, decoder: false, $"LzmaRawEncoder, {what}");
    }

    private static Func<Coder> Decoding(Func<XzDecompressor> create) => () =>
    {
        XzDecompressor decoder = create();
        return (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) => decoder.Decompress(s, d, out c, out w);
    };

    private static Func<Coder> Decoding(Func<XzDecoder> create) => () =>
    {
        XzDecoder decoder = create();
        return (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) => decoder.Decompress(s, d, out c, out w);
    };

    private static Func<Coder> Decoding(Func<LzmaDecompressor> create) => () =>
    {
        LzmaDecompressor decoder = create();
        return (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) => decoder.Decompress(s, d, out c, out w);
    };

    private static Func<Coder> Decoding(Func<LzmaDecoder> create) => () =>
    {
        LzmaDecoder decoder = create();
        return (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) => decoder.Decompress(s, d, out c, out w);
    };

    private static Func<Coder> Decoding(Func<LzmaRawDecoder> create) => () =>
    {
        LzmaRawDecoder decoder = create();
        return (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) => decoder.Decompress(s, d, out c, out w);
    };

    private static byte[] Encode(LzmaEncoder encoder, byte[] content, int room) =>
        Encode((s, d, f, out c, out w) => encoder.Compress(s, d, out c, out w, f), content, room);

    private static byte[] Encode(Coder encoder, byte[] content, int room)
    {
        byte[] output = new byte[room];
        Assert.Equal(OperationStatus.Done, encoder(content, output, true, out int consumed, out int written));
        Assert.Equal(content.Length, consumed);
        return output[..written];
    }
}
