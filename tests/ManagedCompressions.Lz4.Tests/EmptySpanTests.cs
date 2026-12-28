using System;
using System.Buffers;
using ManagedCompressions.Tests;
using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// Every LZ4 codec given <c>default</c>, <see cref="Array.Empty{T}"/> or an empty slice as its source or
/// its destination: the same outcomes, and never an exception (see <see cref="EmptySpans"/>). The
/// block codecs and the frame compressor, which answer true or false, count as done or short of room.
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
        var options = new Lz4FrameCompressionOptions { BlockSize = Lz4BlockSize.Max64KB, ContentChecksum = true, BlockChecksum = true };
        byte[] frame = new byte[new Lz4FrameCompressor(options).GetMaxCompressedLength(length)];
        frame = frame[..new Lz4FrameCompressor(options).Compress(content, frame)];
        byte[] block = new byte[Lz4Compressor.GetMaxCompressedLength(length)];
        block = block[..new Lz4Compressor(1).Compress(content, block)];
        int bound = (int)new Lz4FrameEncoder(options).GetMaxCompressedLength(length) + 64;
        EmptySpans.Check(
            () =>
            {
                var decoder = new Lz4FrameDecoder();
                return (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) => decoder.Decompress(s, d, out c, out w);
            },
            frame, length + 64, content, decoder: true, $"Lz4FrameDecoder, {length} bytes");
        EmptySpans.Check(
            () => (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) =>
                Answer(Lz4Block.TryDecompress(s, d, out w), s, out c),
            block, length + 64, null, decoder: false, $"Lz4Block.TryDecompress, {length} bytes");
        EmptySpans.Check(
            () => (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) =>
                Answer(Lz4Block.TryDecompressPartial(s, d, out w), s, out c),
            block, length + 64, null, decoder: false, $"Lz4Block.TryDecompressPartial, {length} bytes");
        EmptySpans.Check(
            () =>
            {
                var compressor = new Lz4Compressor(1);
                return (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) => Answer(compressor.TryCompress(s, d, out w), s, out c);
            },
            content, 2 * bound, null, decoder: false, $"Lz4Compressor, {length} bytes");
        EmptySpans.Check(
            () =>
            {
                var compressor = new Lz4FrameCompressor(options);
                return (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) => Answer(compressor.TryCompress(s, d, out w), s, out c);
            },
            content, 2 * bound, null, decoder: false, $"Lz4FrameCompressor, {length} bytes");
        EmptySpans.Check(
            () =>
            {
                var encoder = new Lz4FrameEncoder(options);
                return (ReadOnlySpan<byte> s, Span<byte> d, bool f, out int c, out int w) => encoder.Compress(s, d, out c, out w, f);
            },
            content, 2 * bound, null, decoder: false, $"Lz4FrameEncoder, {length} bytes");
    }

    private static OperationStatus Answer(bool done, ReadOnlySpan<byte> source, out int consumed)
    {
        consumed = done ? source.Length : 0;
        return done ? OperationStatus.Done : OperationStatus.DestinationTooSmall;
    }
}
