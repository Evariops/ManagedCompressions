using System;
using System.Collections.Generic;
using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// The compressors write nothing past a destination too small for the block, whatever its size: each
/// destination ends against an inaccessible page, so that a single byte written past it faults. lz4
/// wrote past such a destination before 1.9.2 (CVE-2019-17543): here every size around the block's is
/// tried, down to nothing.
/// </summary>
public sealed class TightDestinationTests
{
    [Theory]
    [InlineData(-5)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    public void A_block_is_written_whole_or_refused_without_a_byte_past_the_destination(int level)
    {
        var random = new Random(8000 + level);
        var compressor = new Lz4Compressor(level);
        using var guarded = new GuardedBuffer(1 << 19);
        for (int round = 0; round < 60; round++)
        {
            int length = (round % 3) switch
            {
                0 => random.Next(0, 300),
                1 => random.Next(300, 20_000),
                _ => random.Next(20_000, 200_000),
            };
            byte[] data = Lz4BlockTests.Shaped(random, length, random.Next(5));
            byte[] bounded = new byte[Lz4Compressor.GetMaxCompressedLength(length)];
            Assert.True(compressor.TryCompress(data, bounded, out int exact));
            foreach (int capacity in Capacities(exact, random))
            {
                Span<byte> destination = guarded.AtEnd(capacity);
                string name = $"level {level}, round {round}, length {length}, capacity {capacity} of {exact}";
                if (compressor.TryCompress(data, destination, out int written))
                {
                    // A smaller destination may take another block, as lz4's: one that decodes.
                    Assert.True(written <= capacity, name);
                    byte[] read = new byte[length];
                    Assert.True(Lz4Block.TryDecompress(destination[..written], read, out int decoded) && decoded == length, name);
                    Assert.True(data.AsSpan().SequenceEqual(read), name);
                }
                else
                {
                    Assert.True(capacity < exact, $"{name}: refused");
                }
            }

            // Lz4Block.Compress and Lz4Compressor.Compress refuse any destination shorter than the bound
            // before they write: a refusal, not a block cut short.
            Assert.Throws<ArgumentException>(() => compressor.Compress(data, new byte[bounded.Length - 1]));
            Assert.Throws<ArgumentException>(() => Lz4Block.Compress(data, new byte[bounded.Length - 1]));
        }
    }

    private static IEnumerable<int> Capacities(int exact, Random random)
    {
        var sizes = new SortedSet<int> { 0, 1, 2, 3, 13, exact / 2, exact, exact + 1, random.Next(exact + 1) };
        for (int shortBy = 1; shortBy <= 16; shortBy++)
        {
            sizes.Add(exact - shortBy);
        }

        sizes.RemoveWhere(size => size < 0 || size > exact + 1);
        return sizes;
    }
}
