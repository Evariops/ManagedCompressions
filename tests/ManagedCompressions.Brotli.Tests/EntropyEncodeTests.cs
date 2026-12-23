using System;
using System.Collections.Generic;
using System.Linq;
using ManagedCompressions.Brotli.Internal;
using Xunit;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>
/// The passes over histograms and depths, against <c>entropy_encode.c</c>'s steps taken one symbol at a time:
/// the encoder's skip what does not occur and sort without comparing.
/// </summary>
public sealed unsafe class EntropyEncodeTests
{
    private static readonly int[] Alphabets = [18, 26, 64, 140, 256, 520, 544, 704];

    public static TheoryData<int> Shapes => [.. Enumerable.Range(0, 7)];

    /// <summary>Counts from a few symbols to all, from ties everywhere to a count for each size of a code.</summary>
    private static uint[] Counts(Random random, int length, int shape)
    {
        uint[] counts = new uint[length];
        int occur = shape switch { 0 => 3, 1 => length / 16, 2 => length / 4, 3 => length, _ => random.Next(1, length + 1) };
        for (int i = 0; i < Math.Max(occur, 2); i++)
        {
            counts[random.Next(length)] = shape switch
            {
                4 => 1u << random.Next(0, 24),
                5 => (uint)random.Next(60, 70),
                6 => (uint)random.Next(1, 1 << 20),
                _ => (uint)random.Next(1, 6),
            };
        }

        // Runs, which RLE codes, of either side of the lengths it codes.
        for (int runs = random.Next(12); runs > 0; runs--)
        {
            int start = random.Next(length);
            counts.AsSpan(start, Math.Min(random.Next(1, 24), length - start)).Fill((uint)random.Next(3) * (uint)random.Next(1, 9));
        }

        return counts;
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void TheDepthsAreBrotlis(int shape)
    {
        var random = new Random(shape);
        for (int round = 0; round < 1500; round++)
        {
            int length = Alphabets[random.Next(Alphabets.Length)];
            uint[] counts = Counts(random, length, shape);
            int limit = length == 18 ? 5 : random.Next(2) == 0 ? 15 : 14;
            byte[] expected = Depths(counts, limit);
            byte[] actual = new byte[length];
            var tree = new HuffmanTree[(2 * length) + 1];
            fixed (uint* c = counts)
            fixed (byte* d = actual)
            fixed (HuffmanTree* t = tree)
            {
                if (counts.Any(count => count != 0))
                {
                    EntropyEncode.CreateHuffmanTree(c, length, limit, t, d);
                }
            }

            Assert.Equal(expected, actual);
        }
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void TheCountsAreSmoothedAsBrotlis(int shape)
    {
        var random = new Random(100 + shape);
        for (int round = 0; round < 4000; round++)
        {
            int length = Alphabets[random.Next(Alphabets.Length)];
            uint[] expected = Counts(random, length, shape);
            if (random.Next(3) == 0)
            {
                // Counts close to one another, whose strides collapse.
                for (int i = 0; i < length; i++)
                {
                    expected[i] = expected[i] == 0 && random.Next(8) != 0 ? 0 : (uint)random.Next(7, 13);
                }
            }

            uint[] actual = [.. expected];
            Smooth(expected);
            fixed (uint* c = actual)
            {
                EntropyEncode.OptimizeHuffmanCountsForRle(length, c);
            }

            Assert.Equal(expected, actual);
        }
    }

    /// <summary>The entropy is a sum of doubles, whose order sets the last bit: that of the symbols.</summary>
    [Theory]
    [MemberData(nameof(Shapes))]
    public void TheEntropyIsTheSameToTheLastBit(int shape)
    {
        var random = new Random(200 + shape);
        for (int round = 0; round < 1500; round++)
        {
            int length = Alphabets[random.Next(Alphabets.Length)];
            uint[] counts = Counts(random, length, shape);
            nuint total = 0;
            double expected = 0;
            foreach (uint count in counts)
            {
                total += count;
                expected -= count * FastLog.FastLog2(count);
            }

            expected += total * FastLog.FastLog2(total);
            fixed (uint* c = counts)
            {
                double actual = FastLog.ShannonEntropy(c, length, out nuint sum);
                Assert.Equal(total, sum);
                Assert.Equal(BitConverter.DoubleToInt64Bits(expected), BitConverter.DoubleToInt64Bits(actual));
            }
        }
    }

    /// <summary><c>BrotliCreateHuffmanTree</c>: the depths by the definition, two smallest nodes at a time.</summary>
    private static byte[] Depths(uint[] counts, int limit)
    {
        byte[] depths = new byte[counts.Length];
        for (uint least = 1; ; least *= 2)
        {
            (uint Count, int Symbol)[] leaves = [.. counts.Select((count, symbol) => (Count: count, Symbol: symbol)).Where(leaf => leaf.Count != 0)
                .Select(leaf => (Math.Max(leaf.Count, least), leaf.Symbol)).OrderBy(leaf => leaf.Item1).ThenByDescending(leaf => leaf.Symbol)];
            if (leaves.Length <= 1)
            {
                foreach ((_, int symbol) in leaves)
                {
                    depths[symbol] = 1;
                }

                return depths;
            }

            var parents = new List<(uint Count, int[] Symbols)>();
            int leaf = 0;
            int parent = 0;
            (uint Count, int[] Symbols) Smallest() =>
                parent == parents.Count || (leaf < leaves.Length && leaves[leaf].Count <= parents[parent].Count)
                    ? (leaves[leaf].Count, [leaves[leaf++].Symbol])
                    : parents[parent++];
            Array.Clear(depths);
            for (int i = 1; i < leaves.Length; i++)
            {
                (uint Count, int[] Symbols) left = Smallest();
                (uint Count, int[] Symbols) right = Smallest();
                int[] symbols = [.. left.Symbols, .. right.Symbols];
                foreach (int symbol in symbols)
                {
                    depths[symbol]++;
                }

                parents.Add((left.Count + right.Count, symbols));
            }

            if (depths.Max() <= limit)
            {
                return depths;
            }
        }
    }

    /// <summary><c>BrotliOptimizeHuffmanCountsForRle</c>, step for step.</summary>
    private static void Smooth(uint[] counts)
    {
        int length = counts.Length;
        if (counts.Count(count => count != 0) < 16)
        {
            return;
        }

        while (counts[length - 1] == 0)
        {
            length--;
        }

        uint[] present = [.. counts.Where(count => count != 0)];
        if (present.Min() < 4 && length - present.Length < 6)
        {
            for (int i = 1; i < length - 1; i++)
            {
                if (counts[i - 1] != 0 && counts[i] == 0 && counts[i + 1] != 0)
                {
                    counts[i] = 1;
                }
            }
        }

        if (present.Length < 28)
        {
            return;
        }

        bool[] good = new bool[length];
        uint value = counts[0];
        int step = 0;
        for (int i = 0; i <= length; i++)
        {
            if (i == length || counts[i] != value)
            {
                if ((value == 0 && step >= 5) || (value != 0 && step >= 7))
                {
                    good.AsSpan(i - step, step).Fill(true);
                }

                step = 1;
                value = i == length ? value : counts[i];
            }
            else
            {
                step++;
            }
        }

        const ulong StreakLimit = 1240;
        ulong stride = 0;
        ulong limit = (256u * (counts[0] + counts[1] + counts[2]) / 3) + 420;
        ulong sum = 0;
        for (int i = 0; i <= length; i++)
        {
            if (i == length || good[i] || (i != 0 && good[i - 1]) || unchecked((256u * counts[i]) - limit + StreakLimit) >= 2 * StreakLimit)
            {
                if (stride >= 4 || (stride >= 3 && sum == 0))
                {
                    ulong count = (sum + (stride / 2)) / stride;
                    count = sum == 0 ? 0 : Math.Max(count, 1);
                    for (ulong k = 0; k < stride; k++)
                    {
                        counts[i - (int)k - 1] = (uint)count;
                    }
                }

                stride = 0;
                sum = 0;
                limit = i < length - 2 ? (256u * (counts[i] + counts[i + 1] + counts[i + 2]) / 3) + 420 : i < length ? 256u * counts[i] : 0;
            }

            stride++;
            if (i != length)
            {
                sum += counts[i];
                if (stride >= 4)
                {
                    limit = ((256 * sum) + (stride / 2)) / stride;
                }

                if (stride == 4)
                {
                    limit += 120;
                }
            }
        }
    }
}
