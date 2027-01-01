using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// The rows of levels 4 to 9, whose entries hold a position's 24 low bits below its tag: one 2^24 positions
/// old reads as a new one, and is made older on the way (<c>CompressEngine.SweepRows</c>).
/// </summary>
public sealed class RowTests
{
    /// <summary>
    /// A block, then zeros, then the block again <paramref name="distance"/> positions past 2^24 from its
    /// first time: each of its positions finds an entry of its own hash that would read as that distance
    /// back, before the start of the source, where the page faults.
    /// </summary>
    [Theory]
    [InlineData(4, 1)]
    [InlineData(4, 32_767)]
    [InlineData(6, 9_000)]
    [InlineData(8, 20_000)]
    [InlineData(9, 1)]
    [InlineData(9, 20_000)]
    [InlineData(9, 32_767)]
    public void An_entry_2_to_the_24_positions_old_is_not_a_new_one(int level, int distance)
    {
        const int Length = 60_000;
        byte[] data = new byte[Length];
        new Random(level + distance).NextBytes(data);
        byte[] expected = new byte[2 * Length];
        Assert.True(new ZlibCompressor(level, ZlibFormat.Deflate).TryCompress(data, expected, out int expectedWritten));

        var compressor = new ZlibCompressor(level, ZlibFormat.Deflate);
        byte[] compressed = new byte[2 * Length];
        Assert.True(compressor.TryCompress(data, compressed, out _));

        // Each stream moves the positions by its length, the window and one.
        const int Between = (1 << 15) + 1;
        byte[] zeros = new byte[(1 << 24) + distance - Length - (2 * Between)];
        Assert.True(compressor.TryCompress(zeros, compressed, out _));

        using var source = new GuardedBuffer(Length);
        Span<byte> guarded = source.AtStart(Length);
        data.CopyTo(guarded);
        Assert.True(compressor.TryCompress(guarded, compressed, out int written));
        Assert.True(expected.AsSpan(0, expectedWritten).SequenceEqual(compressed.AsSpan(0, written)), "the stream differs from a new compressor's");
    }

    /// <summary>
    /// Four bytes whose hash has the row of those a source starts with, and a tag <paramref name="turns"/>
    /// more, <paramref name="turns"/> times 2^24 positions before it: their entry is the word that stands for
    /// the source's first position, which was taken for a match with itself, at a distance of 0, and threw.
    /// </summary>
    [Theory]
    [InlineData(4, 1)]
    [InlineData(5, 1)]
    [InlineData(6, 1)]
    [InlineData(6, 3)]
    [InlineData(7, 1)]
    [InlineData(8, 1)]
    [InlineData(9, 1)]
    public void An_entry_exactly_2_to_the_24_positions_old_is_not_the_position_itself(int level, int turns)
    {
        // The rows' hash: a product whose top 12 bits are the row and the next 8 the tag.
        const uint Multiplier = 2654435761;
        const int Shift = 12;
        uint inverse = Multiplier;
        for (int i = 0; i < 5; i++)
        {
            inverse *= 2 - (Multiplier * inverse);
        }

        byte[] data = DataKinds.Generate("json", 20_000, level);
        uint hash = (BitConverter.ToUInt32(data) * Multiplier) >> Shift;
        uint twin = (((hash & ~0xFFu) | ((hash + (uint)turns) & 0xFF)) << Shift) * inverse;

        // Within the first positions, every one of which is searched.
        const int At = 40;
        byte[] earlier = new byte[1000];
        new Random(level).NextBytes(earlier);
        Assert.True(BitConverter.TryWriteBytes(earlier.AsSpan(At), twin));

        byte[] expected = new byte[1 << 16];
        Assert.True(new ZlibCompressor(level, ZlibFormat.Deflate).TryCompress(data, expected, out int expectedWritten));

        var compressor = new ZlibCompressor(level, ZlibFormat.Deflate);
        byte[] compressed = new byte[1 << 16];
        Assert.True(compressor.TryCompress(earlier, compressed, out _));

        // Each source moves the positions by its length, the window and one, even one whose stream does not
        // fit: its search stops at the first block, and nothing looks at the entries on the way.
        const int Between = (1 << 15) + 1;
        byte[] zeros = new byte[(turns << 24) + At - earlier.Length - (2 * Between)];
        Assert.False(compressor.TryCompress(zeros, [], out _));

        Assert.True(compressor.TryCompress(data, compressed, out int written));
        Assert.True(expected.AsSpan(0, expectedWritten).SequenceEqual(compressed.AsSpan(0, written)), "the stream differs from a new compressor's");
    }

    /// <summary>
    /// Level 9 does without its rows of seven bytes up to 8 KiB in one call: a compressor that goes from one
    /// size to the other writes what a new one writes, and what it writes is read back.
    /// </summary>
    [Fact]
    public void Level_9_goes_from_small_sources_to_large_ones_and_back()
    {
        var kept = new ZlibCompressor(9, ZlibFormat.Zlib);
        byte[] actual = new byte[1 << 20];
        byte[] expected = new byte[1 << 20];
        int seed = 0;
        foreach (string kind in DataKinds.All)
        {
            foreach (int length in new[] { 8192, 8193, 100, 300_000, 8191, 40_000, 8192, 0, 70_000 })
            {
                byte[] data = DataKinds.Generate(kind, length, seed++);
                Assert.True(kept.TryCompress(data, actual, out int written));
                Assert.True(new ZlibCompressor(9, ZlibFormat.Zlib).TryCompress(data, expected, out int expectedWritten));
                Assert.True(expected.AsSpan(0, expectedWritten).SequenceEqual(actual.AsSpan(0, written)), $"{kind}, {length} bytes: the stream differs from a new compressor's");

                using var inflate = new ZLibStream(new MemoryStream(actual, 0, written), CompressionMode.Decompress);
                byte[] content = new byte[length + 1];
                Assert.Equal(length, inflate.ReadAtLeast(content, length + 1, throwOnEndOfStream: false));
                Assert.True(data.AsSpan().SequenceEqual(content.AsSpan(0, length)), $"{kind}, {length} bytes: the content differs");
            }
        }
    }

    /// <summary>
    /// The streams of level 1, then of levels 2 to 9, by their fingerprint: the buckets and the rows are searched
    /// and pushed by 512, 256 or 128 bits or an entry at a time, level 1's code lengths come from products and
    /// sums of numbers, and the stream does not say which. The fingerprint changes with the compressor; the runs
    /// without AVX-512, without AVX2 and without intrinsics must agree on it.
    /// </summary>
    [Theory]
    [InlineData(1, 1, "F5E37D353085A40D87A6DD46C8C20959DF30D815995A185A903C7BFFF438F6E7")]
    [InlineData(2, 9, "240D80329AE8C7024E905A85FFBDD4ED10ECD4BA31C041FF614ACFC320A6C2C3")]
    public void The_streams_are_the_same_whatever_the_processors_vectors(int first, int last, string expected)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] compressed = new byte[1 << 20];
        for (int level = first; level <= last; level++)
        {
            var compressor = new ZlibCompressor(level, ZlibFormat.Zlib);
            for (int kind = 0; kind < DataKinds.All.Length; kind++)
            {
                foreach (int length in new[] { 1000, 10_000, 150_000 })
                {
                    Assert.True(compressor.TryCompress(DataKinds.Generate(DataKinds.All[kind], length, kind), compressed, out int written));
                    hash.AppendData(compressed.AsSpan(0, written));
                }
            }
        }

        string fingerprint = Convert.ToHexString(hash.GetHashAndReset());
        Assert.True(fingerprint == expected, $"Fingerprint {fingerprint}.");
    }

    /// <summary>
    /// Long repetitions, of whose positions only those a row would still hold at their end are put in it
    /// (<c>RowTables.Insert</c>): the streams, by their fingerprint, are the ones written with every position
    /// put in, and are read back. As above, the fingerprint changes with the compressor.
    /// </summary>
    [Fact]
    public void Long_repetitions_leave_the_rows_every_position_would()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] compressed = new byte[1 << 20];
        for (int seed = 0; seed < 4; seed++)
        {
            byte[] data = Repetitions(new Random(seed), 400_000);
            for (int level = 4; level <= 9; level++)
            {
                Assert.True(new ZlibCompressor(level, ZlibFormat.Zlib).TryCompress(data, compressed, out int written));
                hash.AppendData(compressed.AsSpan(0, written));

                using var inflate = new ZLibStream(new MemoryStream(compressed, 0, written), CompressionMode.Decompress);
                byte[] content = new byte[data.Length + 1];
                Assert.Equal(data.Length, inflate.ReadAtLeast(content, content.Length, throwOnEndOfStream: false));
                Assert.True(data.AsSpan().SequenceEqual(content.AsSpan(0, data.Length)), $"seed {seed}, level {level}: the content differs");
            }
        }

        string fingerprint = Convert.ToHexString(hash.GetHashAndReset());
        Assert.True(fingerprint == "6724E40AB761ADD70B1BF47A775161984C662857D08680712AD2A45E1ECBCC13", $"Fingerprint {fingerprint}.");
    }

    /// <summary>
    /// Runs and patterns of 1 to 300 bytes drawn from a few, some with runs in them, some seen before, broken
    /// off and taken up again: what comes after one looks for its matches in the rows the repetition went to.
    /// </summary>
    private static byte[] Repetitions(Random random, int length)
    {
        byte[] data = new byte[length];
        for (int position = 0; position < length;)
        {
            // The pattern: new bytes, or some from not far before.
            int period = Math.Min(length - position, random.Next(3) == 0 ? 1 : random.Next(1, random.Next(2) == 0 ? 12 : 300));
            Span<byte> pattern = data.AsSpan(position, period);
            if (position > 40_000 && random.Next(2) == 0)
            {
                data.AsSpan(position - random.Next(period, 32_000), period).CopyTo(pattern);
            }
            else if (random.Next(2) == 0)
            {
                for (int i = 0; i < period; i++)
                {
                    pattern[i] = (byte)random.Next(4);
                }
            }
            else
            {
                for (int i = 0; i < period; i++)
                {
                    pattern[i] = random.Next(60) == 0 ? (byte)random.Next(4) : (byte)0;
                }
            }

            int count = Math.Min(length - position, random.Next(2) == 0 ? random.Next(300) : random.Next(6000));
            for (int i = period; i < count; i++)
            {
                data[position + i] = data[position + i - period];
            }

            position += Math.Max(period, count);
        }

        return data;
    }
}
