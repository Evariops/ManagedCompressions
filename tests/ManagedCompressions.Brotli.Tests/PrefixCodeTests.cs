using System;
using System.Collections.Generic;
using System.Linq;
using ManagedCompressions.Brotli.Tests.Support;
using Xunit;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>
/// Meta-blocks whose three prefix codes are written here rather than by brotli, which writes few of the
/// ways the format has to give the same lengths: repetitions one after the other, of any length, up to the
/// alphabet's end or past it, and lengths that make no code. Each gets the verdict brotli gives it.
/// </summary>
public sealed class PrefixCodeTests
{
    private const int RepeatPrevious = 16;
    private const int RepeatZeros = 17;

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void CompleteCodes(int seed)
    {
        var random = new Random(seed);
        var decompressor = new BrotliDecompressor();
        using var input = new GuardedBuffer(1 << 14);
        for (int i = 0; i < 500; i++)
        {
            byte[] stream = MetaBlock(random, alphabet => Repeated(Lengths(alphabet, random), random));
            Check(decompressor, input, stream, $"stream {i}");
            Assert.NotEqual(BrotliError.HuffmanSpace, decompressor.LastError);
            Check(decompressor, input, stream.AsSpan(0, random.Next(stream.Length)), $"stream {i}, cut");
        }
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public void AnyCodes(int seed)
    {
        var random = new Random(seed);
        var decompressor = new BrotliDecompressor();
        using var input = new GuardedBuffer(1 << 14);
        for (int i = 0; i < 2000; i++)
        {
            byte[] stream = MetaBlock(random, alphabet => i % 2 == 0 ? Any(random) : Changed(Repeated(Lengths(alphabet, random), random), random));
            Check(decompressor, input, stream, $"stream {i}");
            Check(decompressor, input, stream.AsSpan(0, random.Next(stream.Length)), $"stream {i}, cut");
        }
    }

    /// <summary>
    /// A complete code but for its last symbols, which a repetition takes past the alphabet's end: refused,
    /// though its lengths add up; and accepted when it stops there.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(10)]
    public void ARepetitionPastTheAlphabet(int past)
    {
        var random = new Random(past);
        var decompressor = new BrotliDecompressor();
        using var input = new GuardedBuffer(1 << 14);
        for (int at = 0; at < 3; at++)
        {
            // Four symbols of two bits, by one repetition; sixteen of four bits, by two that go on.
            foreach ((int symbols, (int Code, int Extra)[] end) in new[] { (4, new[] { (2, 0), (RepeatPrevious, 0) }), (16, new[] { (4, 0), (RepeatPrevious, 2), (RepeatPrevious, 0) }) })
            {
                if (past >= symbols)
                {
                    continue;
                }

                int kind = 0;
                byte[] stream = MetaBlock(random, alphabet => kind++ == at
                    ? Enumerable.Repeat((0, 0), alphabet - symbols + past).Concat(end).ToList()
                    : Repeated(Lengths(alphabet, random), random));
                Check(decompressor, input, stream, $"code {at}, {symbols} symbols");
                Assert.Equal(past != 0, decompressor.LastError == BrotliError.HuffmanSpace);
            }
        }
    }

    /// <summary>The verdict on a stream against a page the decoder has no access to.</summary>
    private static void Check(BrotliDecompressor decompressor, GuardedBuffer input, ReadOnlySpan<byte> stream, string what)
    {
        Span<byte> guarded = input.AtEnd(stream.Length);
        stream.CopyTo(guarded);
        Verdict.Check(decompressor, guarded, 1 << 16, what);
    }

    /// <summary>A last meta-block of 200 bytes at most, a single block type and code of each kind, then random bits.</summary>
    private static byte[] MetaBlock(Random random, Func<int, List<(int Code, int Extra)>> code)
    {
        var bits = new List<bool>();
        Write(bits, 0, 1); // A window of 64 KiB.
        Write(bits, 0b01, 2); // The last meta-block, not empty.
        Write(bits, 0, 2); // A length of four nibbles.
        Write(bits, random.Next(200), 16);
        Write(bits, 0, 3); // A block type of each kind.
        Write(bits, 0, 6); // No postfix bits nor direct distances.
        Write(bits, random.Next(4), 2);
        Write(bits, 0, 2); // A literal code, a distance code.
        foreach (int alphabet in new[] { 256, 704, 64 })
        {
            WriteCode(bits, code(alphabet), random);
        }

        for (int i = random.Next(3000); i > 0; i--)
        {
            bits.Add(random.Next(2) != 0);
        }

        byte[] stream = new byte[(bits.Count + 7) / 8];
        for (int i = 0; i < bits.Count; i++)
        {
            stream[i / 8] |= (byte)((bits[i] ? 1 : 0) << (i % 8));
        }

        return stream;
    }

    private static void WriteCode(List<bool> bits, List<(int Code, int Extra)> codes, Random random)
    {
        // The code length code: 14 of the 18 codes of 4 bits, the others of 5.
        int[] lengths = new int[18];
        Array.Fill(lengths, 4);
        foreach (int code in Enumerable.Range(0, 18).OrderBy(_ => random.Next()).Take(4))
        {
            lengths[code] = 5;
        }

        Write(bits, 0, 2);
        foreach (int code in new[] { 1, 2, 3, 4, 0, 5, 17, 6, 16, 7, 8, 9, 10, 11, 12, 13, 14, 15 })
        {
            if (lengths[code] == 4)
            {
                Write(bits, 0b01, 2);
            }
            else
            {
                Write(bits, 0b1111, 4);
            }
        }

        int[] codewords = new int[18];
        int next = 0;
        foreach (int code in Enumerable.Range(0, 18).OrderBy(code => lengths[code]))
        {
            codewords[code] = next >> (5 - lengths[code]);
            next += 1 << (5 - lengths[code]);
        }

        foreach ((int code, int extra) in codes)
        {
            for (int bit = lengths[code] - 1; bit >= 0; bit--)
            {
                bits.Add(((codewords[code] >> bit) & 1) != 0);
            }

            Write(bits, extra, code == RepeatPrevious ? 2 : code == RepeatZeros ? 3 : 0);
        }
    }

    private static void Write(List<bool> bits, int value, int count)
    {
        for (int i = 0; i < count; i++)
        {
            bits.Add(((value >> i) & 1) != 0);
        }
    }

    /// <summary>Lengths of a complete code over <paramref name="alphabet"/> symbols, in runs or not.</summary>
    private static int[] Lengths(int alphabet, Random random)
    {
        var leaves = new List<int> { 1, 1 };
        int symbols = 2 + random.Next(random.Next(1, alphabet - 1));
        bool balanced = random.Next(2) == 0;
        while (leaves.Count < symbols)
        {
            int index = balanced ? leaves.IndexOf(leaves.Min()) : random.Next(leaves.Count);
            if (leaves[index] < 15)
            {
                leaves.Add(++leaves[index]);
            }
        }

        // The zeros in a few runs, the lengths sorted or not.
        int[] lengths = new int[alphabet];
        int[] order = random.Next(2) == 0 ? leaves.Order().ToArray() : leaves.OrderBy(_ => random.Next()).ToArray();
        int zeros = alphabet - order.Length;
        int at = 0;
        foreach (int length in order)
        {
            if (zeros > 0 && random.Next(1 + (order.Length / 4)) == 0)
            {
                int run = random.Next(zeros + 1);
                zeros -= run;
                at += run;
            }

            lengths[at++] = length;
        }

        return lengths;
    }

    /// <summary>The codes of <paramref name="lengths"/> up to the last that is not 0, their runs given by repetitions here and there.</summary>
    private static List<(int Code, int Extra)> Repeated(int[] lengths, Random random)
    {
        var codes = new List<(int, int)>();
        int end = Array.FindLastIndex(lengths, length => length != 0) + 1;
        int previous = 8;
        int last = 0;
        int run = 0;
        for (int at = 0; at < end;)
        {
            int length = lengths[at];
            int left = 0;
            while (at + left < end && lengths[at + left] == length)
            {
                left++;
            }

            int code = length == 0 ? RepeatZeros : RepeatPrevious;
            if (left >= 3 && (length == 0 || length == previous) && random.Next(8) != 0)
            {
                // A repetition after another of its kind goes on with it: its extra bits come below.
                int before = last == code ? run : 0;
                int extraBits = code == RepeatPrevious ? 2 : 3;
                int least = (before == 0 ? 0 : (before - 2) << extraBits) + 3 - before;
                if (least <= left)
                {
                    int extra = random.Next(Math.Min(1 << extraBits, left - least + 1));
                    codes.Add((code, extra));
                    run = before + least + extra;
                    at += least + extra;
                    last = code;
                    continue;
                }
            }

            codes.Add((length, 0));
            last = 0;
            previous = length != 0 ? length : previous;
            at++;
        }

        return codes;
    }

    /// <summary>Any codes one after the other, repetitions more often than not in some.</summary>
    private static List<(int Code, int Extra)> Any(Random random)
    {
        int repetitions = random.Next(1, 5);
        return Enumerable.Range(0, random.Next(1, 120)).Select(_ => random.Next(4) < repetitions ? random.Next(16, 18) : random.Next(16)).Select(code => (code, random.Next(code == RepeatPrevious ? 4 : 8))).ToList();
    }

    /// <summary>A code or two replaced: too many symbols, or too few.</summary>
    private static List<(int Code, int Extra)> Changed(List<(int Code, int Extra)> codes, Random random)
    {
        for (int i = 0; i < 2; i++)
        {
            codes[random.Next(codes.Count)] = (random.Next(18), random.Next(4));
        }

        return codes;
    }
}
