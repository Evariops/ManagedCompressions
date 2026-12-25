using System;
using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// lz4 as the oracle of the compressor: at every level, the same blocks, byte for byte, from a
/// fresh compressor and from one that has compressed other blocks before, into a destination of any
/// size; and the decoder against every block lz4 writes.
/// </summary>
public sealed class Lz4DifferentialTests
{
    public static TheoryData<int> Levels => new() { -64, -7, -1, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };

    private static readonly int[] Lengths = [0, 1, 4, 5, 12, 13, 14, 15, 16, 17, 31, 100, 1000, 4096, 65_535, 65_546, 65_547, 65_548, 100_000, 300_000];

    private static byte[] Managed(Lz4Compressor compressor, byte[] data, int capacity = -1)
    {
        byte[] compressed = new byte[capacity < 0 ? Lz4Compressor.GetMaxCompressedLength(data.Length) : capacity];
        return compressor.TryCompress(data, compressed, out int written) ? compressed.AsSpan(0, written).ToArray() : [];
    }

    [Theory]
    [MemberData(nameof(Levels))]
    public void EveryLevelWritesLz4sBlocks(int level)
    {
        Random random = new(100 + level);
        var compressor = new Lz4Compressor(level);
        foreach (int length in Lengths)
        {
            for (int shape = 0; shape < Lz4BlockTests.Shapes; shape++)
            {
                byte[] data = Lz4BlockTests.Shaped(random, length, shape);
                byte[] expected = NativeLz4.Compress(data, level);
                byte[] actual = Managed(compressor, data);
                Assert.True(expected.AsSpan().SequenceEqual(actual), $"level {level}, length {length}, shape {shape}: {actual.Length} bytes against lz4's {expected.Length}");

                byte[] read = new byte[length];
                Lz4Block.Decompress(expected, read);
                Assert.True(data.AsSpan().SequenceEqual(read), $"level {level}, length {length}, shape {shape}: lz4's block reads back wrong");
            }
        }
    }

    /// <summary>
    /// Runs of a byte of 4 to 40 bytes: levels 9 and 10 measure the ones of 24 bytes at least and follow
    /// the chain through the others, levels 11 and 12 measure them all, the levels below none.
    /// </summary>
    [Theory]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    public void RunsAroundTheLengthLevels9And10MeasureWriteLz4sBlocks(int level)
    {
        Random random = new(400 + level);
        var compressor = new Lz4Compressor(level);
        for (int round = 0; round < 120; round++)
        {
            byte[] data = Runs(random, random.Next(4) == 0 ? random.Next(20, 200) : random.Next(200, 40_000));
            byte[] expected = NativeLz4.Compress(data, level);
            byte[] actual = Managed(compressor, data);
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"level {level}, round {round}, length {data.Length}: {actual.Length} bytes against lz4's {expected.Length}");
        }
    }

    /// <summary>
    /// Runs of three byte values, of 4 to 40 bytes, half of them of 22 to 26, between a few bytes of noise or
    /// of a small alphabet: <paramref name="length"/> bytes, whose end cuts a run or not.
    /// </summary>
    internal static byte[] Runs(Random random, int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length;)
        {
            int run = Math.Min(length - i, random.Next(2) == 0 ? random.Next(22, 27) : random.Next(4, 41));
            data.AsSpan(i, run).Fill(random.Next(3) switch { 0 => 0, 1 => 0xFF, _ => 0x20 });
            i += run;
            int between = Math.Min(length - i, random.Next(1, 7));
            for (int j = 0; j < between; j++)
            {
                data[i + j] = (byte)(random.Next(2) == 0 ? random.Next(256) : random.Next(1, 4));
            }

            i += between;
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Levels))]
    public void AReusedCompressorWritesWhatAFreshOneWrites(int level)
    {
        // Blocks one after the other through one compressor, whose tables keep what the earlier blocks
        // left: each must still be lz4's block from a cleared state. Runs of 150 blocks under 1 KiB,
        // whose table the fast levels number on past 16 bits, then 30 of every size.
        Random random = new(200 + level);
        var compressor = new Lz4Compressor(level);
        for (int round = 0; round < 360; round++)
        {
            int length = round % 180 < 150 ? random.Next(0, 1024) : random.Next(4) switch
            {
                0 => random.Next(0, 64),
                1 => random.Next(64, 4096),
                2 => random.Next(60_000, 70_000),
                _ => random.Next(4096, 200_000),
            };
            byte[] data = Lz4BlockTests.Shaped(random, length, random.Next(Lz4BlockTests.Shapes));
            Assert.True(NativeLz4.Compress(data, level).AsSpan().SequenceEqual(Managed(compressor, data)), $"level {level}, round {round}, length {length}");
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-3)]
    [InlineData(2)]
    [InlineData(6)]
    [InlineData(10)]
    [InlineData(12)]
    public void ADestinationTooSmallIsRefusedAsLz4RefusesIt(int level)
    {
        Random random = new(300 + level);
        var compressor = new Lz4Compressor(level);
        for (int round = 0; round < 200; round++)
        {
            byte[] data = Lz4BlockTests.Shaped(random, random.Next(0, 5000), random.Next(Lz4BlockTests.Shapes));
            int bound = Lz4Compressor.GetMaxCompressedLength(data.Length);
            int capacity = random.Next(0, bound);
            byte[] expected = NativeLz4.Compress(data, level, capacity);
            byte[] actual = Managed(compressor, data, capacity);
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"level {level}, round {round}, length {data.Length}, capacity {capacity}: {actual.Length} bytes against lz4's {expected.Length}");
        }
    }
}
