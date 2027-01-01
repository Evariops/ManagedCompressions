using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Linq;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// Level 1, whose table holds the low 16 bits of the positions, in a size for the input, and is emptied at
/// the start of each stream; and the header of its blocks.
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
            foreach (int length in new[] { 70_000, 0, 1, 15, 16, 17, 18, 63, 64, 100, 2047, 2048, 300_000, 4095, 4096, 100, 16_384, 16_385, 65_536, 65_537, 1000 })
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

    /// <summary>
    /// A record of 1,000 bytes that comes back a thousand times: each match leaves behind it the positions where
    /// the one of the next record is found again. Which ones they are decides of a quarter of the size.
    /// </summary>
    [Fact]
    public void A_record_that_comes_back_is_found_from_the_end_of_the_one_before()
    {
        byte[] data = new byte[1_000_000];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i % 1000 * 7919) >> 5);
        }

        byte[] compressed = new byte[100_000];
        Assert.True(new ZlibCompressor(1, ZlibFormat.Zlib).TryCompress(data, compressed, out int written));
        Assert.True(data.AsSpan().SequenceEqual(Inflate(compressed, written, data.Length)), "the content differs");
        Assert.InRange(written, 1, 19_000);
    }

    /// <summary>
    /// A literal, then another from 1 to 255 symbols after it, in blocks without a match: between their code
    /// lengths, runs of zeros of every size, up to 18's longest, 138, and past it, which a token more begins.
    /// </summary>
    [Fact]
    public void Runs_of_zeros_of_every_size_are_read_back()
    {
        foreach (int level in new[] { 1, 6 })
        {
            var compressor = new ZlibCompressor(new ZlibCompressionOptions { Level = level, Strategy = ZlibStrategy.HuffmanOnly }, ZlibFormat.Zlib);
            byte[] compressed = new byte[4096];
            for (int apart = 1; apart <= 255; apart++)
            {
                for (int first = 0; first + apart <= 255; first += Math.Max(1, (255 - apart) / 2))
                {
                    // Three symbols or two, as often as each other or not: lengths alike, and not.
                    byte[] data = new byte[1000];
                    for (int i = 0; i < data.Length; i++)
                    {
                        data[i] = (byte)(first + (i % 5 < 2 ? 0 : i % 5 == 2 ? apart / 2 : apart));
                    }

                    Assert.True(compressor.TryCompress(data, compressed, out int written));
                    Assert.True(data.AsSpan().SequenceEqual(Inflate(compressed, written, data.Length)), $"level {level}, {first} and {first + apart}: the content differs");
                }
            }
        }
    }

    /// <summary>
    /// A stream flushed early begins with a small table, and takes a larger one as it goes on: what came before
    /// each flush is found again past it, at every size a table changes at, and the stream does not depend on how
    /// the writes between two flushes cut it, nor on the streams before.
    /// </summary>
    [Fact]
    public void A_flushed_stream_finds_what_came_before_in_a_larger_table()
    {
        var kept = new ZlibStreamEncoder(1, ZlibFormat.Zlib);
        foreach (int start in new[] { 20, 63, 64, 100, 1000, 2047, 2048, 5000, 16_384, 16_385, 20_000 })
        {
            // Noise, flushed; then the same noise, some more of it, and all of it again: matches or nothing.
            byte[] noise = new byte[start];
            new Random(start).NextBytes(noise);
            byte[] more = new byte[start / 2];
            new Random(start + 1).NextBytes(more);
            byte[][] pieces = [noise, noise, more, [.. noise.AsSpan(0, start / 2), .. more]];
            byte[] whole = Encode(kept, pieces, 1 << 20, out int[] sizes);
            Assert.Equal(whole, Encode(kept, pieces, 7, out _));
            Assert.Equal(whole, Encode(new ZlibStreamEncoder(1, ZlibFormat.Zlib), pieces, 1000, out _));

            byte[] content = [.. pieces.SelectMany(piece => piece)];
            Assert.True(content.AsSpan().SequenceEqual(Inflate(whole, whole.Length, content.Length)), $"{start} bytes: the content differs");
            if (start is >= 1000 and <= 16_384)
            {
                // In more noise, the search looks at too few positions for the next to be found at once.
                Assert.True(sizes[1] < start / 10, $"{start} bytes again: {sizes[1]}");
                Assert.True(sizes[3] < start / 10, $"{start} bytes, half of each: {sizes[3]}");
            }
        }
    }

    /// <summary>The stream of the pieces, a flush after each, written <paramref name="write"/> bytes at a time; and the <paramref name="sizes"/> each took.</summary>
    private static byte[] Encode(ZlibStreamEncoder encoder, byte[][] pieces, int write, out int[] sizes)
    {
        encoder.Reset();
        byte[] room = new byte[200_000];
        int total = 0;
        sizes = new int[pieces.Length];
        for (int i = 0; i < pieces.Length; i++)
        {
            int before = total;
            for (int at = 0; at < pieces[i].Length; at += write)
            {
                ReadOnlySpan<byte> piece = pieces[i].AsSpan(at, Math.Min(write, pieces[i].Length - at));
                Assert.Equal(OperationStatus.Done, encoder.Compress(piece, room.AsSpan(total), out int consumed, out int written, isFinalBlock: false));
                Assert.Equal(piece.Length, consumed);
                total += written;
            }

            Assert.Equal(OperationStatus.Done, encoder.Flush(room.AsSpan(total), out int flushed));
            total += flushed;
            sizes[i] = total - before;
        }

        Assert.Equal(OperationStatus.Done, encoder.Compress([], room.AsSpan(total), out _, out int end, isFinalBlock: true));
        return room[..(total + end)];
    }

    private static ReadOnlySpan<byte> Inflate(byte[] compressed, int size, int length)
    {
        using var inflate = new ZLibStream(new MemoryStream(compressed, 0, size), CompressionMode.Decompress);
        byte[] content = new byte[length + 1];
        Assert.Equal(length, inflate.ReadAtLeast(content, length + 1, throwOnEndOfStream: false));
        return content.AsSpan(0, length);
    }
}
