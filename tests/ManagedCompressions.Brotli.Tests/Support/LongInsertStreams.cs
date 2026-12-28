using System;
using System.Collections.Generic;

namespace ManagedCompressions.Brotli.Tests.Support;

/// <summary>
/// Brotli streams written by hand (RFC 7932) whose commands insert thousands of literals or more, in blocks
/// of two types: brotli's encoder writes such a command for content without a repeat only, whose literals take
/// about a byte each, where these take two bits, one, or none.
/// </summary>
internal sealed class LongInsertStreams
{
    /// <summary>The first length of a block length code of these streams, and its extra bits.</summary>
    private static readonly (int Symbol, int Base, int Bits)[] BlockLengths = [(1, 5, 2), (16, 241, 6), (20, 753, 9), (21, 1265, 10)];

    /// <summary>
    /// The commands of these streams: the first length they insert, and its extra bits. Each then copies two
    /// bytes, from the last distance.
    /// </summary>
    private static readonly (int Symbol, int Base, int Bits)[] Inserts = [(488, 2114, 12), (496, 6210, 14), (504, 22594, 24)];

    private readonly List<byte> _bytes = [];
    private int _bits;

    /// <summary>
    /// A stream of one command, which inserts <paramref name="length"/> times the same byte: a literal takes no
    /// bit, its code having one symbol. The last <paramref name="blocks"/> blocks of 16,625 literals take 24
    /// bits each, for their length, and make the stream wait in the middle of the command.
    /// </summary>
    public static byte[] OneByte(int length, int blocks)
    {
        var stream = new LongInsertStreams();
        stream.Header(length);
        stream.Write(1, 1);
        stream.Write(0, 3);
        stream.Code(2, 1);
        stream.Code(5, 25);
        stream.Write(length - (blocks * 16_625) - 16_625, 24);
        stream.Write(0, 2 + 6 + 4 + 2);
        stream.Code(8, 'a');
        stream.Code(10, Inserts[2].Symbol);
        stream.Code(6, 0);
        stream.Write(length - Inserts[2].Base, Inserts[2].Bits);
        for (int i = 0; i < blocks; i++)
        {
            stream.Write(0, 24);
        }

        return stream.End();
    }

    /// <summary>
    /// A stream of one to three commands of 2,114 to 22,593 literals each, in blocks of 5 to 2,288. The two
    /// types of block have codes of their own, of one, two or four symbols, which depend on the two bytes
    /// before or not.
    /// </summary>
    public static byte[] Random(int seed)
    {
        var random = new Random(seed);
        var stream = new LongInsertStreams();
        (int command, int insertBase, int insertBits) = Inserts[random.Next(2)];
        int[] inserts = new int[random.Next(1, 4)];
        int length = 0;
        for (int i = 0; i < inserts.Length; i++)
        {
            inserts[i] = random.Next(1 << insertBits);
            length += insertBase + inserts[i] + (i + 1 < inserts.Length ? 2 : 0);
        }

        stream.Header(length);

        // The literals' blocks: two types, each switch to the other of them, and four codes of length.
        stream.Write(1, 1);
        stream.Write(0, 3);
        stream.Code(2, 1);
        stream.Code(5, [.. Array.ConvertAll(BlockLengths, code => code.Symbol)]);
        int block = stream.BlockLength(random);

        // One type of the commands' and of the distances' blocks, no direct distance, and the context modes.
        stream.Write(0, 2 + 6);
        stream.Write(random.Next(4), 2);
        stream.Write(random.Next(4), 2);
        bool byContext = random.Next(2) == 0;
        if (byContext)
        {
            // Four literal codes: each type's contexts take one of its two. No run of zeros, no move to front.
            stream.Write(1, 1);
            stream.Write(1, 3);
            stream.Write(1, 1);
            stream.Write(0, 1);
            stream.Code(2, 0, 1, 2, 3);
            for (int i = 0; i < 128; i++)
            {
                int code = (i >> 6 << 1) + random.Next(2);
                stream.Write((code >> 1) | ((code & 1) << 1), 2);
            }

            stream.Write(0, 1);
        }
        else
        {
            // Two literal codes, a type's each.
            stream.Write(1, 1);
            stream.Write(0, 3);
            stream.Write(0, 1);
            stream.Code(1, 0, 1);
            for (int i = 0; i < 128; i++)
            {
                stream.Write(i >> 6, 1);
            }

            stream.Write(0, 1);
        }

        stream.Write(0, 1);
        int[] literalBits = [random.Next(3), random.Next(3)];
        for (int type = 0; type < 2; type++)
        {
            for (int i = 0; i < (byContext ? 2 : 1); i++)
            {
                int first = random.Next(64);
                stream.Code(8, [.. new[] { first, first + 50, first + 100, first + 190 }.AsSpan(0, 1 << literalBits[type])]);
            }
        }

        stream.Code(10, command);
        stream.Code(6, 0);

        // The commands: their literals, any bits. A block switch is written when a literal needs one.
        int blockType = 0;
        foreach (int insert in inserts)
        {
            stream.Write(insert, insertBits);
            for (int i = 0; i < insertBase + insert; i++)
            {
                if (block == 0)
                {
                    block = stream.BlockLength(random);
                    blockType ^= 1;
                }

                stream.Write(random.Next(1 << literalBits[blockType]), literalBits[blockType]);
                block--;
            }
        }

        return stream.End();
    }

    /// <summary>The window, of 16 MiB, and the header of a meta-block of <paramref name="length"/> bytes, up to 24 bits long.</summary>
    private void Header(int length)
    {
        Write(1, 1);
        Write(7, 3);
        Write(0, 1);
        int nibbles = length - 1 >= 1 << 20 ? 6 : length - 1 >= 1 << 16 ? 5 : 4;
        Write(nibbles - 4, 2);
        Write(length - 1, nibbles * 4);
        Write(0, 1);
    }

    /// <summary>A block's length, drawn and written.</summary>
    private int BlockLength(Random random)
    {
        int code = random.Next(4);
        int extra = random.Next(1 << BlockLengths[code].Bits);

        // The four symbols' codes, two bits each from the high one.
        Write((code >> 1) | ((code & 1) << 1), 2);
        Write(extra, BlockLengths[code].Bits);
        return BlockLengths[code].Base + extra;
    }

    /// <summary>A simple prefix code of one, two or four symbols of <paramref name="bits"/> bits, all of the same length.</summary>
    private void Code(int bits, params ReadOnlySpan<int> symbols)
    {
        Write(1, 2);
        Write(symbols.Length - 1, 2);
        foreach (int symbol in symbols)
        {
            Write(symbol, bits);
        }

        if (symbols.Length == 4)
        {
            Write(0, 1);
        }
    }

    /// <summary>The empty last meta-block, and the stream.</summary>
    private byte[] End()
    {
        Write(3, 2);
        return [.. _bytes];
    }

    private void Write(int value, int bits)
    {
        for (int i = 0; i < bits; i++, _bits++)
        {
            if ((_bits & 7) == 0)
            {
                _bytes.Add(0);
            }

            _bytes[^1] |= (byte)(((value >> i) & 1) << (_bits & 7));
        }
    }
}
