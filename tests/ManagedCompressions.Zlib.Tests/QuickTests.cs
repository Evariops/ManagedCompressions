using System;
using System.IO;
using System.IO.Compression;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// Level 1, whose table holds the low 16 bits of the positions, in a size for the input, and is emptied at
/// the start of each stream.
/// </summary>
public sealed class QuickTests
{
    /// <summary>
    /// A compressor that has written other streams, longer and shorter, through larger and smaller tables,
    /// writes what a new one does: nothing of theirs is left in the table.
    /// </summary>
    [Fact]
    public void A_stream_does_not_depend_on_those_before()
    {
        var kept = new ZlibCompressor(1, ZlibFormat.Zlib);
        byte[] actual = new byte[1 << 20];
        byte[] expected = new byte[1 << 20];
        int seed = 0;
        foreach (string kind in DataKinds.All)
        {
            foreach (int length in new[] { 70_000, 0, 1, 15, 16, 17, 18, 63, 64, 100, 2047, 2048, 300_000, 4095, 4096, 100, 65_536, 65_537, 1000 })
            {
                byte[] data = DataKinds.Generate(kind, length, seed++);
                Assert.True(kept.TryCompress(data, actual, out int written));
                Assert.True(new ZlibCompressor(1, ZlibFormat.Zlib).TryCompress(data, expected, out int expectedWritten));
                Assert.True(expected.AsSpan(0, expectedWritten).SequenceEqual(actual.AsSpan(0, written)), $"{kind}, {length} bytes: the stream differs from a new compressor's");
                Assert.True(data.AsSpan().SequenceEqual(Inflate(actual, written, length)), $"{kind}, {length} bytes: the content differs");
            }
        }
    }

    /// <summary>
    /// Bytes that come back once, at each distance around the window and around 65,536, where the low bits
    /// of the positions start again: found up to the farthest distance, 32,767, and past it none taken for
    /// a nearer one. The page before the source faults: no entry leads there.
    /// </summary>
    [Theory]
    [InlineData(15)]
    [InlineData(9)]
    public void A_repetition_is_found_within_the_window_and_not_past_it(int windowLog)
    {
        int window = 1 << windowLog;
        var random = new Random(windowLog);
        byte[] compressed = new byte[1 << 20];
        using var source = new GuardedBuffer(400_000);
        foreach (int distance in new[] { 6, 7, window - 2, window - 1, window, window + 1, (2 * window) - 1, 2 * window, 65_535, 65_536, 65_537, 65_536 + 6, 98_304 })
        {
            // Noise, 200 bytes of which come back: a match, or the noise stored.
            byte[] data = new byte[200_000];
            random.NextBytes(data);
            data.AsSpan(70_001, Math.Min(distance, 200)).CopyTo(data.AsSpan(70_001 + distance));
            var compressor = new ZlibCompressor(new ZlibCompressionOptions { Level = 1, WindowLog = windowLog }, ZlibFormat.Zlib);
            Span<byte> guarded = source.AtStart(data.Length);
            data.CopyTo(guarded);
            Assert.True(compressor.TryCompress(guarded, compressed, out int written));
            Assert.True(data.AsSpan().SequenceEqual(Inflate(compressed, written, data.Length)), $"distance {distance}: the content differs");
        }

        // The same at every place of a table's 65,536 positions: text, whose matches are at every distance.
        byte[] text = DataKinds.Generate("text", 400_000, windowLog);
        var encoder = new ZlibCompressor(new ZlibCompressionOptions { Level = 1, WindowLog = windowLog }, ZlibFormat.Zlib);
        text.CopyTo(source.AtStart(text.Length));
        Assert.True(encoder.TryCompress(source.AtStart(text.Length), compressed, out int size));
        Assert.True(text.AsSpan().SequenceEqual(Inflate(compressed, size, text.Length)), "the content differs");
    }

    /// <summary>
    /// The last matches of a block are written byte by byte where eight do not fit in the destination: at
    /// each size of destination, the stream or nothing, and the same stream.
    /// </summary>
    [Fact]
    public void A_destination_of_the_exact_size_takes_the_same_stream()
    {
        foreach (string kind in DataKinds.All)
        {
            foreach (int length in new[] { 20, 300, 5000, 40_000 })
            {
                foreach (int level in new[] { 1, 2, 6 })
                {
                    byte[] data = DataKinds.Generate(kind, length, length + level);
                    var compressor = new ZlibCompressor(level, ZlibFormat.Deflate);
                    byte[] roomy = new byte[(2 * length) + 1000];
                    Assert.True(compressor.TryCompress(data, roomy, out int size));
                    for (int room = size + 30; room >= size; room--)
                    {
                        byte[] exact = new byte[room];
                        Assert.True(compressor.TryCompress(data, exact, out int written));
                        Assert.True(roomy.AsSpan(0, size).SequenceEqual(exact.AsSpan(0, written)), $"{kind}, {length} bytes, level {level}, {room - size} bytes of room more: the stream differs");
                    }

                    Assert.False(compressor.TryCompress(data, new byte[size - 1], out _));
                }
            }
        }
    }

    private static ReadOnlySpan<byte> Inflate(byte[] compressed, int size, int length)
    {
        using var inflate = new ZLibStream(new MemoryStream(compressed, 0, size), CompressionMode.Decompress);
        byte[] content = new byte[length + 1];
        Assert.Equal(length, inflate.ReadAtLeast(content, length + 1, throwOnEndOfStream: false));
        return content.AsSpan(0, length);
    }
}
