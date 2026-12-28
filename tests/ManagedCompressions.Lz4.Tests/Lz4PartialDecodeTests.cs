using System;
using System.Linq;
using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// <see cref="Lz4Block.TryDecompressPartial(ReadOnlySpan{byte}, Span{byte}, out int)"/> against
/// <c>LZ4_decompress_safe_partial</c>: the first bytes of a block, whatever follows it, and sources cut
/// short. Between inaccessible pages: a byte read or written past either end faults.
/// </summary>
public sealed class Lz4PartialDecodeTests
{
    private static readonly int[] Lengths = [1, 4, 5, 12, 13, 14, 15, 16, 17, 31, 46, 47, 64, 100, 700];

    /// <summary>The first bytes of a block, whatever their number, are its content's: every one, and more than there are.</summary>
    [Fact]
    public void Any_number_of_the_first_bytes_are_those_lz4_gives()
    {
        Random random = new(500);
        using var pages = new Pages();
        foreach (int length in Lengths)
        {
            for (int shape = 0; shape < Lz4BlockTests.Shapes; shape++)
            {
                byte[] data = Lz4BlockTests.Shaped(random, length, shape);
                byte[] block = NativeLz4.Compress(data, random.Next(-2, 13));
                for (int target = 0; target <= length + 70; target++)
                {
                    pages.Check(block, target, data.AsSpan(0, Math.Min(target, length)), $"length {length}, shape {shape}, {target} bytes");
                }
            }
        }
    }

    /// <summary>The same past 64 KiB, where the decoder's second fast loop takes over.</summary>
    [Fact]
    public void The_first_bytes_of_a_large_block_are_those_lz4_gives()
    {
        Random random = new(501);
        using var pages = new Pages();
        for (int round = 0; round < 60; round++)
        {
            byte[] data = Lz4BlockTests.Shaped(random, random.Next(60_000, 300_000), round % Lz4BlockTests.Shapes);
            byte[] block = NativeLz4.Compress(data, random.Next(-2, 13));
            int[] targets = [65_535, 65_536, 65_537, 65_582, 65_583, data.Length - 1, data.Length, data.Length + 1, .. Enumerable.Range(0, 20).Select(_ => random.Next(data.Length))];
            foreach (int target in targets)
            {
                pages.Check(block, target, data.AsSpan(0, Math.Min(target, data.Length)), $"round {round}, {target} bytes of {data.Length}");
            }
        }
    }

    /// <summary>
    /// A block in a file that aligns them: up to 31 bytes follow it, zeros or not, and its content's length
    /// is known. The whole content comes out, where <c>TryDecompress</c> refuses the block.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Padding_after_a_block_is_not_read_when_the_content_fills_the_destination(bool zeros)
    {
        Random random = new(502);
        using var pages = new Pages();
        for (int round = 0; round < 1_500; round++)
        {
            byte[] data = Lz4BlockTests.Shaped(random, random.Next(1, round % 50 == 0 ? 100_000 : 3_000), random.Next(Lz4BlockTests.Shapes));
            byte[] block = NativeLz4.Compress(data, random.Next(-2, 13));
            byte[] padded = new byte[block.Length + 1 + (round % 31)];
            random.NextBytes(padded);
            if (zeros)
            {
                padded.AsSpan().Clear();
            }

            block.CopyTo(padded, 0);
            pages.Check(padded, data.Length, data, $"round {round}, {padded.Length - block.Length} bytes after the block");
            Assert.False(Lz4Block.TryDecompress(padded, new byte[data.Length], out _));

            int target = random.Next(data.Length);
            pages.Check(padded, target, data.AsSpan(0, target), $"round {round}, {target} bytes of {data.Length}");
        }
    }

    /// <summary>
    /// A block cut at every byte: what lz4 reads of it reads the same, and what it refuses, a source that
    /// ends in a length or near one, is refused or gives the content before the cut, never anything else.
    /// </summary>
    [Fact]
    public void A_block_cut_short_gives_the_content_before_the_cut()
    {
        Random random = new(503);
        using var pages = new Pages();
        int read = 0;
        int refused = 0;
        for (int round = 0; round < 140; round++)
        {
            byte[] data = Lz4BlockTests.Shaped(random, random.Next(1, 1_500), round % Lz4BlockTests.Shapes);
            byte[] block = NativeLz4.Compress(data, random.Next(-2, 13));
            for (int cut = 0; cut < block.Length; cut++)
            {
                byte[] expected = new byte[data.Length];
                int length = NativeLz4.DecompressPartial(block.AsSpan(0, cut), expected);
                Span<byte> destination = pages.Destination.AtEnd(data.Length);
                bool done = Lz4Block.TryDecompressPartial(pages.Source(block.AsSpan(0, cut)), destination, out int written);
                string where = $"round {round}, {cut} bytes of {block.Length}: lz4 {length}, the decoder {done}, {written} bytes";
                Assert.True(length < 0 || (done && written == length), where);
                Assert.True(data.AsSpan(0, written).SequenceEqual(destination[..written]), where);
                _ = length < 0 ? refused++ : read++;
            }
        }

        Assert.True(read > 10_000 && refused > 50, $"{read} read by lz4, {refused} refused");
    }

    /// <summary>
    /// Blocks mutated a few bytes, and any number of their first bytes: nothing outside the two buffers is
    /// touched, and what both decoders read is the same. lz4 reads an offset of zero as zeros, which this
    /// one refuses.
    /// </summary>
    [Fact]
    public void A_mutated_block_is_read_as_lz4_reads_it_or_refused()
    {
        Random random = new(504);
        using var pages = new Pages();
        int both = 0;
        for (int trial = 0; trial < 12_000; trial++)
        {
            byte[] data = Lz4BlockTests.Shaped(random, random.Next(1, trial % 20 == 0 ? 150_000 : 2_000), random.Next(Lz4BlockTests.Shapes));
            byte[] block = NativeLz4.Compress(data, random.Next(-2, 13));
            for (int e = random.Next(1, 4); e > 0; e--)
            {
                int at = random.Next(block.Length);
                block[at] = random.Next(2) == 0 ? (byte)random.Next(256) : (byte)(block[at] ^ (1 << random.Next(8)));
            }

            foreach (int target in (int[])[data.Length, random.Next(data.Length), data.Length + random.Next(200)])
            {
                byte[] expected = new byte[target];
                int length = NativeLz4.DecompressPartial(block, expected);
                Span<byte> destination = pages.Destination.AtEnd(target);
                bool done = Lz4Block.TryDecompressPartial(pages.Source(block), destination, out int written);
                Assert.True(done || written == 0);
                if (done && length >= 0)
                {
                    both++;
                    Assert.True(written == length && expected.AsSpan(0, length).SequenceEqual(destination[..written]), $"trial {trial}, {target} bytes: lz4 {length}, the decoder {written}");
                }
            }
        }

        Assert.True(both > 10_000, $"{both} read by both");
    }

    /// <summary>
    /// What <c>TryDecompress</c> reads, a whole block with room to spare or none, reads the same here: even
    /// a block that ends on a long match, which lz4 refuses.
    /// </summary>
    [Fact]
    public void A_whole_block_reads_as_with_TryDecompress()
    {
        byte[] block = [0xEF, .. "abcdefghijklmn"u8, 1, 0, .. Enumerable.Repeat((byte)255, 14), 0, 0];
        byte[] expected = [.. "abcdefghijklmn"u8, .. Enumerable.Repeat((byte)'n', 15 + 4 + (255 * 14))];
        foreach (int room in (int[])[0, 1, 64, 5_000])
        {
            byte[] whole = new byte[expected.Length + room];
            byte[] partial = new byte[expected.Length + room];
            Assert.True(Lz4Block.TryDecompress(block, whole, out int length));
            Assert.True(Lz4Block.TryDecompressPartial(block, partial, out int written));
            Assert.Equal(expected.Length, length);
            Assert.Equal(expected.Length, written);
            Assert.Equal(expected, partial[..written]);
            Assert.Equal(whole, partial);
        }

        Assert.True(Lz4Block.TryDecompressPartial([0x0F], new byte[4], out int none));
        Assert.Equal(0, none);
    }

    /// <summary>What is corrupt after the bytes asked for does not count, and what is before them does.</summary>
    [Fact]
    public void A_corrupt_sequence_is_refused_only_when_it_is_reached()
    {
        // "abc", a match of nine at offset 3; then "d", a match at offset 0.
        byte[] block = [0x35, 0x61, 0x62, 0x63, 3, 0, 0x10, 0x64, 0, 0, 0x50, 1, 2, 3, 4, 5];
        byte[] destination = new byte[14];
        Assert.True(Lz4Block.TryDecompressPartial(block, destination.AsSpan(0, 13), out int written));
        Assert.Equal(13, written);
        Assert.Equal("abcabcabcabcd"u8.ToArray(), destination.AsSpan(0, 13).ToArray());
        Assert.False(Lz4Block.TryDecompressPartial(block, destination, out written));
        Assert.Equal(0, written);
    }

    /// <summary>A match that fills the destination is the last thing read: the sequence after it may be cut, or missing.</summary>
    [Fact]
    public void Nothing_is_read_past_a_match_that_fills_the_destination()
    {
        // "abc", then a match at offset 3: of 9 bytes, before a token whose literals' length lacks; of 19,
        // the length's second byte the last of the source, which lz4 refuses so close to the end.
        using var pages = new Pages();
        pages.Check([0x35, 0x61, 0x62, 0x63, 3, 0, 0xF0], 12, "abcabcabcabc"u8, "9 bytes");
        Span<byte> destination = pages.Destination.AtEnd(22);
        Assert.True(Lz4Block.TryDecompressPartial(pages.Source([0x3F, 0x61, 0x62, 0x63, 3, 0, 0]), destination, out int written));
        Assert.Equal(22, written);
        Assert.Equal("abcabcabcabcabcabcabca"u8.ToArray(), destination.ToArray());
    }

    /// <summary>The source and the destination, each against an inaccessible page.</summary>
    private sealed class Pages : IDisposable
    {
        private readonly GuardedBuffer _source = new(1 << 20);

        public GuardedBuffer Destination { get; } = new(1 << 20);

        public ReadOnlySpan<byte> Source(ReadOnlySpan<byte> bytes)
        {
            Span<byte> source = _source.AtEnd(bytes.Length);
            bytes.CopyTo(source);
            return source;
        }

        /// <summary>The first <paramref name="target"/> bytes of <paramref name="block"/>, from this decoder and from lz4, are <paramref name="expected"/>.</summary>
        public void Check(byte[] block, int target, ReadOnlySpan<byte> expected, string where)
        {
            Span<byte> destination = Destination.AtEnd(target);
            Assert.True(Lz4Block.TryDecompressPartial(Source(block), destination, out int written), where);
            Assert.True(written == expected.Length && expected.SequenceEqual(destination[..written]), $"{where}: {written} bytes");
            byte[] native = new byte[target];
            Assert.True(NativeLz4.DecompressPartial(block, native) == written && expected.SequenceEqual(native.AsSpan(0, written)), $"{where}: lz4 reads something else");
        }

        public void Dispose()
        {
            _source.Dispose();
            Destination.Dispose();
        }
    }
}
