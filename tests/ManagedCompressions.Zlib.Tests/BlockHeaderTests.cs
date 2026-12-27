using System;
using System.Collections.Generic;
using System.Linq;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// Dynamic blocks whose headers are written here rather than by a compressor, which gives the same lengths
/// one way of the many the format has: repeats of any length one after the other, across the two codes,
/// up to the last symbol or past it, before any length, and lengths that make no code. Each gets
/// zlib-ng's verdict, whole and cut short.
/// </summary>
public sealed class BlockHeaderTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Complete_codes_decode_however_their_lengths_are_given(int seed)
    {
        var random = new Random(seed);
        var decompressor = new ZlibDecompressor(ZlibFormat.Deflate);
        for (int i = 0; i < 500; i++)
        {
            int literals = random.Next(257, 287);
            int distances = random.Next(2, 31);
            int[] lengths = [.. Lengths(literals, random, 256), .. Lengths(distances, random, 0)];
            byte[] stream = Block(literals, distances, Repeated(lengths, random), random);
            HeaderTests.Check(decompressor, stream, 1 << 16, ZlibFormat.Deflate, $"block {i}");
            Assert.False(decompressor.LastError is ZlibError.InvalidBitLengthRepeat or ZlibError.InvalidLiteralLengthsSet or ZlibError.InvalidDistancesSet or ZlibError.MissingEndOfBlock);
            HeaderTests.Check(decompressor, stream.AsSpan(0, random.Next(stream.Length)), 1 << 16, ZlibFormat.Deflate, $"block {i}, cut");
        }
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public void Any_lengths_get_the_oracles_verdict(int seed)
    {
        var random = new Random(seed);
        var decompressor = new ZlibDecompressor(ZlibFormat.Deflate);
        for (int i = 0; i < 2000; i++)
        {
            int literals = random.Next(257, 289);
            int distances = random.Next(1, 33);
            List<(int Code, int Extra)> codes;
            if (i % 2 == 0)
            {
                int repeats = random.Next(5);
                codes = Enumerable.Range(0, 330).Select(_ => random.Next(8) < repeats ? random.Next(16, 19) : random.Next(16)).Select(code => (code, random.Next(1 << ExtraBits(code)))).ToList();
            }
            else
            {
                codes = Repeated([.. Lengths(literals, random, 256), .. Lengths(distances, random, 0)], random);
                codes[random.Next(4) == 0 ? 0 : random.Next(codes.Count)] = (random.Next(19), random.Next(4));
            }

            byte[] stream = Block(literals, distances, codes, random);
            HeaderTests.Check(decompressor, stream, 1 << 16, ZlibFormat.Deflate, $"block {i}");
            HeaderTests.Check(decompressor, stream.AsSpan(0, random.Next(stream.Length)), 1 << 16, ZlibFormat.Deflate, $"block {i}, cut");
        }
    }

    /// <summary>
    /// The longest repeat, 138 zeros, from each of the last symbols of the largest codes: refused, once its
    /// lengths are written, whole vectors of them, into the room kept past the last symbol. The Debug build
    /// asserts that they stay there.
    /// </summary>
    [Fact]
    public void The_longest_repeat_past_the_last_symbol_is_refused()
    {
        const int Literals = 286;
        const int Distances = 30;
        var random = new Random(7);
        var decompressor = new ZlibDecompressor(ZlibFormat.Deflate);
        for (int before = Literals + Distances - 137; before < Literals + Distances; before++)
        {
            List<(int Code, int Extra)> codes = [.. Enumerable.Repeat((8, 0), before), (18, 127)];
            HeaderTests.Check(decompressor, Block(Literals, Distances, codes, random), 1 << 16, ZlibFormat.Deflate, $"after {before} lengths");
            Assert.Equal(ZlibError.InvalidBitLengthRepeat, decompressor.LastError);
        }
    }

    /// <summary>Every room there can be for a content, the last matches of which end near its end or at it.</summary>
    [Theory]
    [InlineData("text")]
    [InlineData("json")]
    [InlineData("zeros")]
    [InlineData("repeats")]
    public void Any_room_holds_what_it_can(string kind)
    {
        var decompressor = new ZlibDecompressor(ZlibFormat.Deflate);
        foreach (int size in new[] { 33, 34, 35, 60, 292, 293, 400 })
        {
            byte[] stream = NativeZlib.Compress(DataKinds.Generate(kind, size), 6, ZlibFormat.Deflate);
            for (int room = 0; room <= size + 40; room++)
            {
                HeaderTests.Check(decompressor, stream, room, ZlibFormat.Deflate, $"{kind}, {size} bytes in {room}");
            }
        }
    }

    private static int ExtraBits(int code) => code switch { 16 => 2, 17 => 3, 18 => 7, _ => 0 };

    /// <summary>A last block, its header then random bits.</summary>
    private static byte[] Block(int literals, int distances, List<(int Code, int Extra)> codes, Random random)
    {
        var bits = new List<bool>();
        Write(bits, 0b101, 3);
        Write(bits, literals - 257, 5);
        Write(bits, distances - 1, 5);
        Write(bits, 19 - 4, 4);

        // The code length code: 13 of the 19 codes of 4 bits, the others of 5.
        int[] lengths = new int[19];
        Array.Fill(lengths, 4);
        foreach (int code in Enumerable.Range(0, 19).OrderBy(_ => random.Next()).Take(6))
        {
            lengths[code] = 5;
        }

        foreach (int code in new[] { 16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15 })
        {
            Write(bits, lengths[code], 3);
        }

        int[] codewords = new int[19];
        int next = 0;
        foreach (int code in Enumerable.Range(0, 19).OrderBy(code => lengths[code]))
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

            Write(bits, extra, ExtraBits(code));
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

    private static void Write(List<bool> bits, int value, int count)
    {
        for (int i = 0; i < count; i++)
        {
            bits.Add(((value >> i) & 1) != 0);
        }
    }

    /// <summary>Lengths of a complete code over <paramref name="alphabet"/> symbols, one of them <paramref name="coded"/>, in runs or not.</summary>
    private static int[] Lengths(int alphabet, Random random, int coded)
    {
        if (alphabet == 1)
        {
            // The one incomplete code there may be.
            return [1];
        }

        var leaves = new List<int> { 1, 1 };
        int symbols = 2 + random.Next(random.Next(1, alphabet));
        bool balanced = random.Next(2) == 0;
        while (leaves.Count < Math.Min(symbols, alphabet))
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

        if (lengths[coded] == 0)
        {
            int other = Array.FindIndex(lengths, length => length != 0);
            (lengths[coded], lengths[other]) = (lengths[other], 0);
        }

        return lengths;
    }

    /// <summary>The codes of <paramref name="lengths"/>, their runs given by repeats here and there.</summary>
    private static List<(int Code, int Extra)> Repeated(int[] lengths, Random random)
    {
        var codes = new List<(int, int)>();
        for (int at = 0; at < lengths.Length;)
        {
            int length = lengths[at];
            int left = 1;
            while (at + left < lengths.Length && lengths[at + left] == length)
            {
                left++;
            }

            int code = length != 0 ? 16 : left >= 11 && random.Next(4) != 0 ? 18 : random.Next(3) == 0 ? 16 : 17;
            if (left >= 3 && random.Next(8) != 0 && (code != 16 || (at > 0 && lengths[at - 1] == length)))
            {
                int least = code == 18 ? 11 : 3;
                int extra = random.Next(Math.Min(1 << ExtraBits(code), left - least + 1));
                codes.Add((code, extra));
                at += least + extra;
                continue;
            }

            codes.Add((length, 0));
            at++;
        }

        return codes;
    }
}
