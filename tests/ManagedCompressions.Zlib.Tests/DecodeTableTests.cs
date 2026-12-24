using System;
using System.Collections.Generic;
using System.Linq;
using ManagedCompressions.Zlib.Internal;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// <see cref="DecodeTable.Build"/> on random codes, against RFC 1951's canonical codes computed here:
/// every code decodes to its symbol through the root and the subtables, every root entry is written
/// whatever the table held before, the tables stay within the sizes the decoders allocate, and the sets
/// of lengths refused are the over-subscribed and incomplete ones, but those zlib-ng takes.
/// </summary>
public sealed class DecodeTableTests
{
    private const uint Garbage = 0xDEAD_BEEF;

    /// <summary>The kinds, as numbers: <see cref="DecodeTable.Kind"/> is internal.</summary>
    public static TheoryData<int> Kinds() => [(int)DecodeTable.Kind.Literals, (int)DecodeTable.Kind.Distances, (int)DecodeTable.Kind.CodeLengths];

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Every_complete_code_decodes_to_its_symbols(int kindNumber)
    {
        var kind = (DecodeTable.Kind)kindNumber;
        var random = new Random(1000 + (int)kind);
        (int symbols, int maxLength, int size) = Shape(kind);
        uint[] table = new uint[size];
        for (int trial = 0; trial < 4000; trial++)
        {
            byte[] lengths = RandomCompleteCode(random, symbols, maxLength, deep: trial % 2 == 0);
            table.AsSpan().Fill(Garbage);
            Assert.Equal(DecodeTable.Outcome.Built, DecodeTable.Build(lengths, kind, table, out uint subtableMask));
            int rootBits = DecodeTable.RootBits(kind);
            for (int i = 0; i < 1 << rootBits; i++)
            {
                Assert.NotEqual(Garbage, table[i]);
            }

            int[] codes = CanonicalCodes(lengths);
            for (int symbol = 0; symbol < lengths.Length; symbol++)
            {
                int length = lengths[symbol];
                if (length == 0)
                {
                    continue;
                }

                // The stream holds the code's first bit lowest; the bits after it are anything.
                uint stream = (uint)Reverse(codes[symbol], length) | ((uint)random.Next(1 << 16) << length);
                uint entry = table[stream & ((1u << rootBits) - 1)];
                if ((entry & DecodeTable.LinkFlag) != 0 && (entry & DecodeTable.SpecialFlag) != 0)
                {
                    entry = table[DecodeTable.Value(entry) + ((stream >> rootBits) & subtableMask)];
                }

                Assert.Equal(length, DecodeTable.CodeLength(entry));
                Assert.Equal(Expected(kind, symbol, length), entry);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Sets_of_lengths_are_refused_where_zlib_ng_refuses_them(int kindNumber)
    {
        var kind = (DecodeTable.Kind)kindNumber;
        var random = new Random(2000 + (int)kind);
        (int symbols, int maxLength, int size) = Shape(kind);
        uint[] table = new uint[size];
        int[] outcomes = new int[3];
        for (int trial = 0; trial < 20_000; trial++)
        {
            byte[] lengths = new byte[1 + random.Next(symbols)];
            int coded = random.Next(4) switch
            {
                0 => random.Next(3),
                1 => random.Next(lengths.Length + 1),
                _ => Math.Min(lengths.Length, 2 + random.Next(30)),
            };
            for (int i = 0; i < coded; i++)
            {
                lengths[random.Next(lengths.Length)] = (byte)(1 + random.Next(random.Next(2) == 0 ? maxLength : Math.Min(maxLength, 5)));
            }

            // Kraft's sum in units of 2^-15.
            long sum = lengths.Where(l => l != 0).Sum(l => 1L << (15 - l));
            int max = lengths.Max();
            DecodeTable.Outcome expected = sum > 1 << 15
                ? DecodeTable.Outcome.OverSubscribed
                : sum == 1 << 15 || max == 0 || (kind != DecodeTable.Kind.CodeLengths && max == 1)
                    ? DecodeTable.Outcome.Built
                    : DecodeTable.Outcome.Incomplete;
            DecodeTable.Outcome outcome = DecodeTable.Build(lengths, kind, table, out _);
            Assert.True(expected == outcome, $"{kind}, lengths {string.Join(",", lengths)}: {outcome}, expected {expected}");
            outcomes[(int)outcome]++;
        }

        // The three verdicts all came up.
        Assert.All(outcomes, n => Assert.True(n > 100, $"{kind}: outcomes {string.Join("/", outcomes)}"));
    }

    /// <summary>
    /// The codes that take the most subtables: as many pairs of codes of the longest length as there are
    /// symbols for, each pair under a prefix of its own, the rest of the root covered by the fewest codes.
    /// They fill the table to its last entry or close to it, never past.
    /// </summary>
    [Theory]
    [InlineData((int)DecodeTable.Kind.Literals, 286)]
    [InlineData((int)DecodeTable.Kind.Literals, 288)]
    [InlineData((int)DecodeTable.Kind.Distances, 30)]
    [InlineData((int)DecodeTable.Kind.Distances, 32)]
    public void The_most_subtables_fit_the_table(int kindNumber, int symbols)
    {
        var kind = (DecodeTable.Kind)kindNumber;
        int rootBits = DecodeTable.RootBits(kind);
        (_, _, int size) = Shape(kind);
        int best = 0;
        for (int pairs = 1; pairs <= symbols / 2; pairs++)
        {
            // pairs prefixes of root bits each holding two codes of 15 bits under a chain that ends in
            // them (one code at each length from root + 1 to 14, and the two of 15), the rest of the root
            // covered in binary by codes no longer than the root.
            int perPrefix = 15 - rootBits + 1;
            int remainder = (1 << rootBits) - pairs;
            int shortCodes = System.Numerics.BitOperations.PopCount((uint)remainder);
            if ((pairs * perPrefix) + shortCodes > symbols)
            {
                continue;
            }

            var lengths = new List<byte>();
            for (int p = 0; p < pairs; p++)
            {
                for (int length = rootBits + 1; length < 15; length++)
                {
                    lengths.Add((byte)length);
                }

                lengths.Add(15);
                lengths.Add(15);
            }

            for (int bit = rootBits; bit >= 0; bit--)
            {
                if ((remainder & (1 << bit)) != 0)
                {
                    lengths.Add((byte)(rootBits - bit));
                }
            }

            uint[] table = new uint[size];
            Assert.Equal(DecodeTable.Outcome.Built, DecodeTable.Build(lengths.ToArray(), kind, table, out _));
            best = Math.Max(best, (1 << rootBits) + (pairs << (15 - rootBits)));
        }

        Assert.True(best <= size, $"{kind}: {best} entries needed, {size} allocated");
    }

    private static (int Symbols, int MaxLength, int Size) Shape(DecodeTable.Kind kind) => kind switch
    {
        DecodeTable.Kind.Literals => (286, 15, DecodeTable.LiteralTableSize),
        DecodeTable.Kind.Distances => (30, 15, DecodeTable.DistanceTableSize),
        _ => (19, 7, DecodeTable.CodeLengthTableSize),
    };

    /// <summary>
    /// The lengths of a random complete code: leaves of a binary tree, split at random (the deepest
    /// first when <paramref name="deep"/>), handed to symbols at random.
    /// </summary>
    private static byte[] RandomCompleteCode(Random random, int symbols, int maxLength, bool deep)
    {
        int leaves = 2 + random.Next(symbols - 1);
        var depths = new List<int> { 1, 1 };
        while (depths.Count < leaves)
        {
            int at;
            if (deep)
            {
                int deepest = depths.Where(d => d < maxLength).DefaultIfEmpty(-1).Max();
                if (deepest < 0)
                {
                    break;
                }

                at = depths.IndexOf(deepest);
            }
            else
            {
                at = random.Next(depths.Count);
            }

            if (depths[at] >= maxLength)
            {
                continue;
            }

            depths[at]++;
            depths.Add(depths[at]);
        }

        byte[] lengths = new byte[symbols];
        int[] order = Enumerable.Range(0, symbols).OrderBy(_ => random.Next()).ToArray();
        for (int i = 0; i < depths.Count; i++)
        {
            lengths[order[i]] = (byte)depths[i];
        }

        return lengths;
    }

    /// <summary>RFC 1951, 3.2.2, as written there.</summary>
    private static int[] CanonicalCodes(byte[] lengths)
    {
        int[] count = new int[16];
        foreach (byte length in lengths)
        {
            count[length]++;
        }

        count[0] = 0;
        int[] next = new int[16];
        int code = 0;
        for (int bits = 1; bits <= 15; bits++)
        {
            code = (code + count[bits - 1]) << 1;
            next[bits] = code;
        }

        int[] codes = new int[lengths.Length];
        for (int symbol = 0; symbol < lengths.Length; symbol++)
        {
            if (lengths[symbol] != 0)
            {
                codes[symbol] = next[lengths[symbol]]++;
            }
        }

        return codes;
    }

    private static int Reverse(int code, int length)
    {
        int reversed = 0;
        for (int i = 0; i < length; i++)
        {
            reversed = (reversed << 1) | ((code >> i) & 1);
        }

        return reversed;
    }

    /// <summary>The entry a symbol's code should have, by the format <see cref="DecodeTable"/> documents.</summary>
    private static uint Expected(DecodeTable.Kind kind, int symbol, int length)
    {
        uint lengthBits = ((uint)length << 8) | (uint)length;
        return kind switch
        {
            DecodeTable.Kind.CodeLengths when symbol < 16 => ((uint)symbol << 16) | (1u << 20) | lengthBits,
            DecodeTable.Kind.CodeLengths => symbol switch
            {
                16 => (1u << 24) | (3u << 20) | (lengthBits + 2),
                17 => (3u << 20) | (lengthBits + 3),
                _ => (11u << 20) | (lengthBits + 7),
            },
            DecodeTable.Kind.Literals when symbol < 256 => DecodeTable.LiteralFlag | ((uint)symbol << 16) | lengthBits,
            DecodeTable.Kind.Literals when symbol == 256 => DecodeTable.SpecialFlag | DecodeTable.EndOfBlockFlag | lengthBits,
            DecodeTable.Kind.Literals => ((uint)DecodeTable.LengthBase[symbol - 257] << 16) | (((uint)length << 8) | (uint)(length + DecodeTable.LengthExtra[symbol - 257])),
            _ => ((uint)DecodeTable.DistanceBase[symbol] << 16) | (((uint)length << 8) | (uint)(length + DecodeTable.DistanceExtra[symbol])),
        };
    }
}
