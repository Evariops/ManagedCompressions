using System;
using System.Collections.Generic;
using System.Linq;
using ManagedCompressions.Zlib.Internal;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// The code lengths the compressor gives to the symbols of a block, those of the fewest bits
/// (<see cref="HuffmanCode.BuildLengths"/>) and those of level 1 (<see cref="HuffmanCode.BuildQuickLengths"/>):
/// both make a complete code, within the longest length, that counts its bits right.
/// </summary>
public sealed class HuffmanCodeTests
{
    /// <summary>The three alphabets of a block: the literals and lengths, the distances, and the code lengths themselves.</summary>
    public static TheoryData<int, int> Alphabets() => new() { { 286, 15 }, { 30, 15 }, { 19, 7 } };

    [Theory]
    [MemberData(nameof(Alphabets))]
    public void Codes_are_complete_whatever_the_frequencies(int symbols, int maxLength)
    {
        foreach ((string name, int[] frequencies) in Frequencies(symbols))
        {
            long fewest = Check(frequencies, maxLength, quick: false, name);
            long quick = Check(frequencies, maxLength, quick: true, name);
            Assert.True(quick >= fewest || Limited(frequencies, maxLength), $"{name}: {quick} bits, fewer than {fewest}");
        }
    }

    /// <summary>
    /// What level 1 gives away by its lengths: nothing where each frequency is a power of two of the total, and
    /// 1 % at most on the frequencies of a content.
    /// </summary>
    [Fact]
    public void Quick_lengths_are_nearly_those_of_the_fewest_bits()
    {
        int[] halves = [1 << 12, 1 << 11, 1 << 10, 1 << 9, 1 << 8, 1 << 7, 1 << 7];
        Assert.Equal(Check(halves, 15, quick: false, "halves"), Check(halves, 15, quick: true, "halves"));

        foreach (string kind in new[] { "text", "json", "urls", "mixed" })
        {
            foreach (int size in new[] { 1000, 4000, 16_000 })
            {
                int[] frequencies = new int[286];
                foreach (byte b in Support.DataKinds.Generate(kind, size))
                {
                    frequencies[b]++;
                }

                long fewest = Check(frequencies, 15, quick: false, kind);
                long quick = Check(frequencies, 15, quick: true, kind);
                Assert.InRange(quick, fewest, fewest * 1.01);
            }
        }
    }

    /// <summary>A symbol alone takes a code of one bit, and another symbol the other; no symbol, no code.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_symbol_alone_leaves_the_code_complete(bool quick)
    {
        for (int symbol = 0; symbol < 30; symbol++)
        {
            int[] frequencies = new int[30];
            frequencies[symbol] = 77;
            byte[] lengths = new byte[30];
            Assert.Equal(2, Build(frequencies, 15, lengths, out long bits, quick));
            Assert.Equal(77, bits);
            Assert.Equal(1, lengths[symbol]);
            Assert.Equal(2, lengths.Sum(length => length));
        }

        byte[] none = new byte[30];
        Assert.Equal(0, Build(new int[30], 15, none, out long nothing, quick));
        Assert.Equal(0, nothing);
        Assert.All(none, length => Assert.Equal(0, length));
    }

    /// <summary>Each distance from 1 to 32,768 has the symbol and the extra bits of RFC 1951 (3.2.5).</summary>
    [Fact]
    public void Each_distance_has_its_symbol()
    {
        for (int distance = 1; distance <= 1 << 15; distance++)
        {
            int symbol = CompressEngine.DistanceSymbolOf((uint)distance - 1, out int extraBits);
            Assert.Equal(DecodeTable.DistanceExtra[symbol], extraBits);
            Assert.InRange(distance, DecodeTable.DistanceBase[symbol], DecodeTable.DistanceBase[symbol] + (1 << extraBits) - 1);
        }
    }

    private static int Build(int[] frequencies, int maxLength, byte[] lengths, out long bits, bool quick) =>
        quick ? HuffmanCode.BuildQuickLengths(frequencies, maxLength, lengths, out bits) : HuffmanCode.BuildLengths(frequencies, maxLength, lengths, out bits);

    /// <summary>The bits of the code, once it is known to be one: its lengths' shares add up to the whole.</summary>
    private static long Check(int[] frequencies, int maxLength, bool quick, string name)
    {
        // What the lengths held before is not left in them.
        byte[] lengths = Enumerable.Repeat((byte)0xEE, frequencies.Length).ToArray();
        int count = Build(frequencies, maxLength, lengths, out long bits, quick);
        string what = $"{name}, {(quick ? "quick" : "fewest bits")}";
        Assert.True(count == frequencies.Count(frequency => frequency != 0), $"{what}: {count} symbols");

        long expected = 0;
        int taken = 0;
        for (int symbol = 0; symbol < frequencies.Length; symbol++)
        {
            Assert.True((lengths[symbol] == 0) == (frequencies[symbol] == 0), $"{what}: symbol {symbol}, {frequencies[symbol]} times, has a length of {lengths[symbol]}");
            Assert.True(lengths[symbol] <= maxLength, $"{what}: symbol {symbol} has a length of {lengths[symbol]}");
            taken += lengths[symbol] == 0 ? 0 : 1 << (maxLength - lengths[symbol]);
            expected += (long)frequencies[symbol] * lengths[symbol];
        }

        Assert.True(taken == 1 << maxLength, $"{what}: {taken} of {1 << maxLength} codes taken");
        Assert.True(bits == expected, $"{what}: {bits} bits for {expected}");
        return bits;
    }

    /// <summary>Whether the code of the fewest bits passes the limit: the one within it is then not the shortest there is.</summary>
    private static bool Limited(int[] frequencies, int maxLength)
    {
        byte[] lengths = new byte[frequencies.Length];
        HuffmanCode.BuildLengths(frequencies, maxLength, lengths, out _);
        return lengths.Contains((byte)maxLength);
    }

    private static IEnumerable<(string Name, int[] Frequencies)> Frequencies(int symbols)
    {
        const int Most = CompressEngine.BlockSymbols;
        for (int count = 2; count <= symbols; count++)
        {
            yield return ($"{count} symbols alike", Of(symbols, count, _ => 1));
            yield return ($"{count} symbols alike, as many as a block holds", Of(symbols, count, _ => Most / count));
            yield return ($"{count} symbols, the first nearly alone", Of(symbols, count, i => i == 0 ? Most - count + 1 : 1));
            yield return ($"{count} symbols, the last nearly alone", Of(symbols, count, i => i == count - 1 ? Most - count + 1 : 1));
            yield return ($"{count} symbols, each twice the one before", Of(symbols, count, i => 1 << Math.Min(i, 13)));
            yield return ($"{count} symbols, each half the one before", Of(symbols, count, i => 1 << Math.Max(13 - i, 0)));
            yield return ($"{count} symbols, one more each", Of(symbols, count, i => 1 + i));
        }

        // Each the sum of the two before: what makes the longest codes.
        int[] fibonacci = new int[symbols];
        (int a, int b) = (1, 1);
        for (int i = 0; i < symbols && a < Most; i++)
        {
            fibonacci[i] = a;
            (a, b) = (b, a + b);
        }

        yield return ("Fibonacci's numbers", fibonacci);

        var random = new Random(symbols);
        for (int i = 0; i < 2000; i++)
        {
            int present = random.Next(2, symbols + 1);
            int log = random.Next(1, 14);
            int[] frequencies = new int[symbols];
            foreach (int symbol in Enumerable.Range(0, symbols).OrderBy(_ => random.Next()).Take(present))
            {
                frequencies[symbol] = 1 + random.Next(1 << random.Next(log));
            }

            yield return ($"drawn {i}", frequencies);
        }
    }

    private static int[] Of(int symbols, int count, Func<int, int> frequency)
    {
        // At the end of the alphabet, past symbols that do not occur.
        int[] frequencies = new int[symbols];
        for (int i = 0; i < count; i++)
        {
            frequencies[symbols - count + i] = frequency(i);
        }

        return frequencies;
    }
}
