using System;
using System.IO;
using ManagedCompressions.Lz4.Internal;
using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// The LZ4 block codec: data of every shape and around the block boundaries read back, hand-built
/// blocks with overlapping matches, corrupt blocks refused, and lz4 itself as the oracle in both
/// directions.
/// </summary>
public sealed class Lz4BlockTests
{
    private static readonly int[] Lengths = [0, 1, 4, 5, 12, 13, 15, 16, 17, 100, 4096, 65_535, 65_536, 65_537, 300_000];

    /// <summary>The number of shapes <see cref="Shaped"/> knows.</summary>
    internal const int Shapes = 7;

    internal static byte[] Shaped(Random random, int length, int shape)
    {
        byte[] data = new byte[length];
        switch (shape)
        {
            case 0:
                random.NextBytes(data);
                break;
            case 1:
                for (int i = 0; i < length; i++)
                {
                    data[i] = (byte)(i / random.Next(1, 300 + 1));
                }

                break;
            case 2:
                byte[] words = "the quick brown fox jumps over the lazy dog, Paris 2026 "u8.ToArray();
                for (int i = 0; i < length; i++)
                {
                    data[i] = random.Next(10) == 0 ? (byte)random.Next(256) : words[(i * 7 / 3) % words.Length];
                }

                break;
            case 3:
                // Long runs and far repeats: matches longer than 15 + 255 and offsets near 64 KiB.
                for (int i = 0; i < length; i++)
                {
                    data[i] = i >= 70_000 && random.Next(4) != 0 ? data[i - 65_000 - random.Next(500)] : (byte)(i / 1000);
                }

                break;
            case 4:
                // Short periods: copies whose source overlaps what they write.
                int period = random.Next(1, 17);
                for (int i = 0; i < length; i++)
                {
                    data[i] = (byte)(i % period);
                }

                break;
            case 5:
                // Long periods of noise: the chains of short matches lz4 1.11 breaks at its fast levels.
                byte[] cycle = new byte[random.Next(17, 400)];
                random.NextBytes(cycle);
                for (int i = 0; i < length; i++)
                {
                    data[i] = random.Next(64) == 0 ? (byte)random.Next(256) : cycle[i % cycle.Length];
                }

                break;
            default:
                // Runs of hundreds to thousands of literals between repeats: the optimal parser's
                // prices of long literal runs.
                for (int i = 0; i < length;)
                {
                    int run = Math.Min(length - i, random.Next(1, 3000));
                    if (i >= 1000 && random.Next(2) == 0)
                    {
                        int from = i - random.Next(4, Math.Min(i, 60_000) + 1);
                        for (int j = 0; j < run; j++)
                        {
                            data[i + j] = data[from + j];
                        }
                    }
                    else
                    {
                        random.NextBytes(data.AsSpan(i, run));
                    }

                    i += run;
                }

                break;
        }

        return data;
    }

    [Fact]
    public void EveryShapeAndLengthReadsBack()
    {
        Random random = new(5);
        foreach (int length in Lengths)
        {
            for (int shape = 0; shape < Lz4BlockTests.Shapes; shape++)
            {
                byte[] data = Shaped(random, length, shape);
                byte[] compressed = new byte[Lz4Block.MaxCompressedLength(length)];
                int size = Lz4Block.Compress(data, compressed);
                byte[] read = new byte[length];
                Lz4Block.Decompress(compressed.AsSpan(0, size), read);
                Assert.True(data.AsSpan().SequenceEqual(read), $"length {length}, shape {shape}");
            }
        }
    }

    [Fact]
    public unsafe void Lz4ReadsEveryBlockThisLibraryWrites()
    {
        Random random = new(7);
        foreach (int length in Lengths)
        {
            for (int shape = 0; shape < Lz4BlockTests.Shapes; shape++)
            {
                byte[] data = Shaped(random, length, shape);
                byte[] compressed = new byte[Lz4Block.MaxCompressedLength(length)];
                int size = Lz4Block.Compress(data, compressed);
                byte[] read = new byte[length + 64];
                int written = NativeLz4.Decompress(compressed.AsSpan(0, size), read);

                Assert.Equal(length, written);
                Assert.True(data.AsSpan().SequenceEqual(read.AsSpan(0, length)), $"length {length}, shape {shape}");
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(9)]
    [InlineData(12)]
    public unsafe void ThisLibraryReadsEveryBlockLz4Writes(int level)
    {
        Random random = new(11 + level);
        foreach (int length in Lengths)
        {
            for (int shape = 0; shape < Lz4BlockTests.Shapes; shape++)
            {
                byte[] data = Shaped(random, length, shape);
                byte[] compressed = NativeLz4.Compress(data, level < 3 ? 1 : level);
                int size = compressed.Length;
                Assert.True(size > 0);
                byte[] read = new byte[length];
                Lz4Block.Decompress(compressed.AsSpan(0, size), read);
                Assert.True(data.AsSpan().SequenceEqual(read), $"level {level}, length {length}, shape {shape}");
            }
        }
    }

    [Fact]
    public unsafe void ABlockGivenWithTheRestOfItsBufferIsRefusedAsLz4RefusesIt()
    {
        // Issue #93: the whole buffer of MaxCompressedLength given as the block. A block ends with no
        // mark, so the zeros after it are read as more sequences. LZ4_decompress_safe refuses it, into
        // the content's length and into more room, and so do both decoders; sliced, they read it.
        Random random = new(93);
        foreach (int length in Lengths)
        {
            for (int shape = 0; shape < Lz4BlockTests.Shapes; shape++)
            {
                byte[] data = Shaped(random, length, shape);
                byte[] buffer = new byte[Lz4Block.MaxCompressedLength(length)];
                int size = Lz4Block.Compress(data, buffer);
                Assert.True(size < buffer.Length);
                foreach (int room in (int[])[length, length + 64])
                {
                    string where = $"length {length}, shape {shape}, room {room}";
                    byte[] read = new byte[room];
                    Assert.True(NativeLz4.Decompress(buffer, read) < 0, $"lz4 read it: {where}");
                    Assert.False(Lz4Block.TryDecompress(buffer, read, out int written), where);
                    Assert.Equal(0, written);

                    Assert.True(Lz4Block.TryDecompress(buffer.AsSpan(0, size), read, out written), where);
                    Assert.Equal(length, written);
                    Assert.True(data.AsSpan().SequenceEqual(read.AsSpan(0, length)), where);
                }

                Assert.Throws<InvalidDataException>(() => Lz4Block.Decompress(buffer, new byte[length]));
            }
        }
    }

    [Fact]
    public void ACompressibleRunShrinks()
    {
        byte[] data = new byte[1 << 20];
        byte[] compressed = new byte[Lz4Block.MaxCompressedLength(data.Length)];
        int size = Lz4Block.Compress(data, compressed);
        Assert.True(size < data.Length / 200, $"a megabyte of zeros took {size} bytes.");
    }

    [Fact]
    public void AHandBuiltBlockWithAnOverlappingMatchDecodes()
    {
        // A token of three literals and a match of nine, "abc", the offset 3, then the last
        // sequence, which holds no literal.
        byte[] block = [0x35, 0x61, 0x62, 0x63, 0x03, 0x00, 0x00];
        byte[] read = new byte[12];
        Lz4Block.Decompress(block, read);
        Assert.Equal("abcabcabcabc"u8.ToArray(), read);
    }

    [Theory]
    [InlineData(new byte[] { 0x35, 0x61, 0x62, 0x63, 0x00, 0x00, 0x00 })]
    [InlineData(new byte[] { 0x35, 0x61, 0x62, 0x63, 0x04, 0x00, 0x00 })]
    [InlineData(new byte[] { 0x35, 0x61, 0x62 })]
    [InlineData(new byte[] { 0x35, 0x61, 0x62, 0x63, 0x03, 0x00 })]
    public void ACorruptBlockIsRefused(byte[] block) =>
        Assert.Throws<InvalidDataException>(() => Lz4Block.Decompress(block, new byte[12]));

    /// <summary>
    /// A block of one token: empty when it holds no literal, whatever its match length bits, which no match
    /// reads. Into an empty destination too, as lz4 since 1.12.0; it was refused there but for a token of zero.
    /// </summary>
    [Fact]
    public void ABlockOfOneTokenGetsLz4sVerdictInAnyRoom()
    {
        for (int token = 0; token < 256; token++)
        {
            byte[] block = [(byte)token];
            foreach (int room in (int[])[0, 1, 12, 64])
            {
                int expected = NativeLz4.Decompress(block, new byte[room]);
                bool read = Lz4Block.TryDecompress(block, new byte[room], out int written);
                Assert.True(read == (expected == 0) && written == 0, $"token {token:x2}, room {room}: lz4 {expected}, the decoder {read}, {written} bytes");
                Assert.True(read == (token < 16), $"token {token:x2}, room {room}");
            }
        }
    }

    [Fact]
    public void AMutatedBlockIsReadOrRefusedIntoADestinationOfAnySize()
    {
        // Each block mutated a few bytes and read into a destination of the edge sizes, empty among
        // them, as a header that lies would give it.
        Random random = new(41);
        for (int trial = 0; trial < 4_000; trial++)
        {
            byte[] data = Shaped(random, random.Next(0, 3_000), random.Next(Lz4BlockTests.Shapes));
            byte[] compressed = new byte[Lz4Block.MaxCompressedLength(data.Length)];
            int size = Lz4Block.Compress(data, compressed);
            byte[] stream = compressed.AsSpan(0, size).ToArray();
            for (int e = random.Next(0, 3); e > 0; e--)
            {
                int at = random.Next(stream.Length);
                stream[at] = random.Next(2) == 0 ? (byte)random.Next(256) : (byte)(stream[at] ^ (1 << random.Next(8)));
            }

            int length = random.Next(4) == 0 ? random.Next(stream.Length + 1) : stream.Length;
            int[] sizes = [0, 1, Math.Max(0, data.Length - 1), data.Length, data.Length + 1, random.Next(data.Length + 200)];
            foreach (int target in sizes)
            {
                try
                {
                    Lz4Block.Decompress(stream.AsSpan(0, length), new byte[target]);
                }
                catch (InvalidDataException)
                {
                }
            }
        }
    }

    /// <summary>
    /// The high levels' chains, whatever the index: a position links to the last one of its hash, up to
    /// 65,535 bytes behind, and to nothing nearer when that one is farther. A compressor numbers its blocks
    /// on up to 1 GiB, then a block of 2 GiB: a distance can pass 2^31.
    /// </summary>
    [Theory]
    [InlineData(70_000u, 0u, 65_535)]
    [InlineData(70_000u, 69_999u, 1)]
    [InlineData(131_071u, 65_536u, 65_535)]
    [InlineData(131_072u, 65_536u, 65_535)]
    [InlineData(2_147_549_183u, 0u, 65_535)]
    [InlineData(2_147_549_184u, 0u, 65_535)]
    [InlineData(3_187_671_040u, 0u, 65_535)]
    [InlineData(3_187_671_040u, 3_187_671_036u, 4)]
    [InlineData(uint.MaxValue, 0u, 65_535)]
    public unsafe void APositionLinksNoFartherThanAMatchReaches(uint index, uint last, int link)
    {
        const uint Bytes = 0x01020304;
        uint[] hashes = new uint[1 << 15];
        ushort[] chain = new ushort[1 << 17];
        hashes.AsSpan().Fill(last);
        fixed (uint* hashTable = hashes)
        fixed (ushort* chainTable = chain)
        {
            Lz4HighEncoder.Link(hashTable, chainTable, index, Bytes);
        }

        Assert.Equal(link, chain[index & 0x1FFFF]);
        Assert.Single(hashes, entry => entry == index);
    }
}
