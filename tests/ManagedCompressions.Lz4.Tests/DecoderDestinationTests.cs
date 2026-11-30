using System;
using System.Collections.Generic;
using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// What the decoder writes depends on the block alone, never on what its destination held: a match
/// reaches only the bytes the block wrote before it. Other LZ4 decoders let an offset reach past them,
/// into a reused destination's earlier content (lz4_flex, CVE-2026-32829; aircompressor, CVE-2025-67721;
/// lz4-java, CVE-2025-66566) or before it (ClickHouse, CVE-2021-42387). The blocks here are built
/// sequence by sequence, with offsets drawn from zero to past what is written, and decoded into destinations
/// filled three ways; a decoder that copies a byte at a time, written here, is the reference.
/// </summary>
public sealed class DecoderDestinationTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void A_match_reaches_only_what_the_block_wrote(int seed)
    {
        var random = new Random(8500 + seed);
        int refused = 0;
        for (int round = 0; round < 3000; round++)
        {
            byte[] block = Build(random, out bool reachesPast);
            int expectedLength = Reference(block, out byte[] expected);
            Assert.Equal(reachesPast, expectedLength < 0);
            int capacity = expectedLength < 0 ? random.Next(1, 1 << 17) : expectedLength + random.Next(0, 80);
            byte[][] destinations = [Filled(capacity, 0x00), Filled(capacity, 0xFF), Noise(capacity, random)];
            var verdicts = new List<(bool Ok, int Written)>();
            foreach (byte[] destination in destinations)
            {
                bool ok = Lz4Block.TryDecompress(block, destination, out int written);
                verdicts.Add((ok, written));
                string name = $"seed {seed}, round {round}";
                Assert.Equal(expectedLength >= 0, ok);
                if (ok)
                {
                    Assert.Equal(expectedLength, written);
                    Assert.True(expected.AsSpan().SequenceEqual(destination.AsSpan(0, written)), name);
                }
            }

            refused += expectedLength < 0 ? 1 : 0;
            Assert.All(verdicts, verdict => Assert.Equal(verdicts[0], verdict));
        }

        // Both kinds came out, in some proportion.
        Assert.InRange(refused, 300, 2700);
    }

    /// <summary>
    /// A block of random sequences, with literals of random bytes, ended by literals alone. Each offset is
    /// drawn up to some bytes past the output written so far, when <paramref name="reachesPast"/> says one did.
    /// </summary>
    private static byte[] Build(Random random, out bool reachesPast)
    {
        var block = new List<byte>();
        int written = 0;
        reachesPast = false;
        int sequences = random.Next(1, 40);
        for (int i = 0; i < sequences; i++)
        {
            int literals = random.Next(5) == 0 ? random.Next(15, 300) : random.Next(0, 20);
            int match = random.Next(5) == 0 ? random.Next(19, 400) : random.Next(4, 19);
            int reach = Math.Min(written + 1 + random.Next(0, 24), 65535);
            int offset = random.Next(3) == 0 ? random.Next(1, Math.Max(2, Math.Min(reach, 20))) : random.Next(1, reach + 1);

            // An offset of zero: the match would read the byte it writes, the destination's own
            // (aircompressor read it so, CVE-2025-67721).
            if (random.Next(60) == 0)
            {
                offset = 0;
            }

            if (offset == 0 || offset > written + literals)
            {
                reachesPast = true;
            }

            Token(block, literals, match - 4);
            for (int j = 0; j < literals; j++)
            {
                block.Add((byte)random.Next(256));
            }

            block.Add((byte)offset);
            block.Add((byte)(offset >> 8));
            if (match - 4 >= 15)
            {
                Extend(block, match - 4 - 15);
            }

            written += literals + match;
        }

        int last = random.Next(0, 40);
        Token(block, last, 0);
        for (int j = 0; j < last; j++)
        {
            block.Add((byte)random.Next(256));
        }

        return [.. block];
    }

    private static void Token(List<byte> block, int literals, int matchCode)
    {
        block.Add((byte)((Math.Min(literals, 15) << 4) | Math.Min(matchCode, 15)));
        if (literals >= 15)
        {
            Extend(block, literals - 15);
        }
    }

    private static void Extend(List<byte> block, int rest)
    {
        for (; rest >= 255; rest -= 255)
        {
            block.Add(255);
        }

        block.Add((byte)rest);
    }

    /// <summary>The block decoded a byte at a time; the content's length, or -1 for a block refused.</summary>
    private static int Reference(byte[] block, out byte[] content)
    {
        var output = new List<byte>();
        content = [];
        int ip = 0;
        while (true)
        {
            int token = block[ip++];
            int literals = token >> 4;
            if (literals == 15)
            {
                int s;
                do
                {
                    s = block[ip++];
                    literals += s;
                }
                while (s == 255);
            }

            output.AddRange(block.AsSpan(ip, literals));
            ip += literals;
            if (ip == block.Length)
            {
                content = [.. output];
                return output.Count;
            }

            int offset = block[ip] | (block[ip + 1] << 8);
            ip += 2;
            int match = token & 15;
            if (match == 15)
            {
                int s;
                do
                {
                    s = block[ip++];
                    match += s;
                }
                while (s == 255);
            }

            match += 4;
            if (offset == 0 || offset > output.Count)
            {
                return -1;
            }

            int from = output.Count - offset;
            for (int i = 0; i < match; i++)
            {
                output.Add(output[from + i]);
            }
        }
    }

    private static byte[] Filled(int length, byte value)
    {
        byte[] array = new byte[length];
        array.AsSpan().Fill(value);
        return array;
    }

    private static byte[] Noise(int length, Random random)
    {
        byte[] array = new byte[length];
        random.NextBytes(array);
        return array;
    }
}
