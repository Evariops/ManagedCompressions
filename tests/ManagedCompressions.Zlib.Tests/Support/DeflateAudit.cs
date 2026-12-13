using System;
using System.Collections.Generic;

namespace ManagedCompressions.Zlib.Tests.Support;

/// <summary>
/// A plain reading of a DEFLATE stream (RFC 1951), a bit at a time, that checks what the compressor
/// promises beyond decodability: every prefix code complete (some decoders refuse an incomplete one),
/// no length written with code 284 and extra bits of 31 (some refuse it), no match reaching farther than
/// the window, and that the content is the one given.
/// </summary>
internal static class DeflateAudit
{
    private static readonly int[] LengthBase = [3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258];
    private static readonly int[] LengthExtra = [0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0];
    private static readonly int[] DistanceBase = [1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577];
    private static readonly int[] DistanceExtra = [0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13];
    private static readonly int[] Order = [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];

    /// <summary>What a stream holds: its blocks of each type, its farthest distance, its size in bytes.</summary>
    public readonly record struct Report(int Stored, int Fixed, int Dynamic, int MaxDistance, int Size);

    /// <summary>
    /// Reads the raw DEFLATE stream at the start of <paramref name="stream"/> and checks it against the
    /// content and the window; throws on anything else.
    /// </summary>
    public static Report Check(ReadOnlySpan<byte> stream, ReadOnlySpan<byte> content, int windowLog)
    {
        var reader = new Reader(stream.ToArray());
        var output = new List<byte>(content.Length);
        int stored = 0, fixedBlocks = 0, dynamic = 0, maxDistance = 0;
        bool last;
        do
        {
            last = reader.Bits(1) == 1;
            int type = reader.Bits(2);
            switch (type)
            {
                case 0:
                    stored++;
                    reader.Align();
                    int length = reader.Bits(16);
                    int complement = reader.Bits(16);
                    Require(length == (complement ^ 0xFFFF), "stored lengths");
                    for (int i = 0; i < length; i++)
                    {
                        output.Add((byte)reader.Bits(8));
                    }

                    break;
                case 1:
                    fixedBlocks++;
                    byte[] literalLengths = new byte[288];
                    literalLengths.AsSpan(0, 144).Fill(8);
                    literalLengths.AsSpan(144, 112).Fill(9);
                    literalLengths.AsSpan(256, 24).Fill(7);
                    literalLengths.AsSpan(280, 8).Fill(8);
                    byte[] distanceLengths = new byte[32];
                    distanceLengths.AsSpan().Fill(5);
                    Symbols(reader, new Code(literalLengths), new Code(distanceLengths), output, windowLog, ref maxDistance);
                    break;
                case 2:
                    dynamic++;
                    int literalCount = reader.Bits(5) + 257;
                    int distanceCount = reader.Bits(5) + 1;
                    int codeLengthCount = reader.Bits(4) + 4;
                    Require(literalCount <= 286 && distanceCount <= 30, "counts");
                    byte[] codeLengthLengths = new byte[19];
                    for (int i = 0; i < codeLengthCount; i++)
                    {
                        codeLengthLengths[Order[i]] = (byte)reader.Bits(3);
                    }

                    var codeLengthCode = new Code(codeLengthLengths);
                    byte[] lengths = new byte[literalCount + distanceCount];
                    for (int i = 0; i < lengths.Length;)
                    {
                        int symbol = codeLengthCode.Decode(reader);
                        if (symbol < 16)
                        {
                            lengths[i++] = (byte)symbol;
                            continue;
                        }

                        Require(symbol != 16 || i > 0, "a repeat with nothing before");
                        byte value = symbol == 16 ? lengths[i - 1] : (byte)0;
                        int repeat = symbol == 16 ? 3 + reader.Bits(2) : symbol == 17 ? 3 + reader.Bits(3) : 11 + reader.Bits(7);
                        Require(i + repeat <= lengths.Length, "a repeat past the lengths");
                        lengths.AsSpan(i, repeat).Fill(value);
                        i += repeat;
                    }

                    Require(lengths[256] != 0, "an end of block code");
                    Symbols(reader, new Code(lengths[..literalCount]), new Code(lengths[literalCount..]), output, windowLog, ref maxDistance);
                    break;
                default:
                    throw new InvalidOperationException("block type 3");
            }
        }
        while (!last);

        Require(output.Count == content.Length && content.SequenceEqual(output.ToArray()), "the content");
        return new Report(stored, fixedBlocks, dynamic, maxDistance, reader.BytesRead);
    }

    private static void Symbols(Reader reader, Code literals, Code distances, List<byte> output, int windowLog, ref int maxDistance)
    {
        for (;;)
        {
            int symbol = literals.Decode(reader);
            if (symbol < 256)
            {
                output.Add((byte)symbol);
                continue;
            }

            if (symbol == 256)
            {
                return;
            }

            Require(symbol <= 285, "a length symbol");
            int extra = reader.Bits(LengthExtra[symbol - 257]);
            Require(symbol != 284 || extra != 31, "length 258 written with code 284");
            int length = LengthBase[symbol - 257] + extra;
            int distanceSymbol = distances.Decode(reader);
            Require(distanceSymbol < 30, "a distance symbol");
            int distance = DistanceBase[distanceSymbol] + reader.Bits(DistanceExtra[distanceSymbol]);
            Require(distance <= output.Count, "a distance within the content");
            Require(distance <= 1 << windowLog, $"a distance of {distance} within a window of {1 << windowLog}");
            maxDistance = Math.Max(maxDistance, distance);
            for (int i = 0; i < length; i++)
            {
                output.Add(output[output.Count - distance]);
            }
        }
    }

    private static void Require(bool condition, string what)
    {
        if (!condition)
        {
            throw new InvalidOperationException("DEFLATE audit: " + what);
        }
    }

    private sealed class Reader(byte[] data)
    {
        private int _bit;

        public int BytesRead => (_bit + 7) >> 3;

        public int Bits(int count)
        {
            int value = 0;
            for (int i = 0; i < count; i++)
            {
                Require(_bit >> 3 < data.Length, "a stream that ends");
                value |= ((data[_bit >> 3] >> (_bit & 7)) & 1) << i;
                _bit++;
            }

            return value;
        }

        public void Align() => _bit = (_bit + 7) & ~7;
    }

    /// <summary>A canonical prefix code (RFC 1951, 3.2.2), required complete, decoded a bit at a time.</summary>
    private sealed class Code
    {
        private readonly Dictionary<(int, int), int> _symbols = [];

        public Code(byte[] lengths)
        {
            int[] count = new int[16];
            foreach (byte length in lengths)
            {
                count[length]++;
            }

            count[0] = 0;
            long kraft = 0;
            for (int length = 1; length <= 15; length++)
            {
                kraft += (long)count[length] << (15 - length);
            }

            Require(kraft == 1 << 15, "a complete code");
            int[] next = new int[16];
            int code = 0;
            for (int length = 1; length <= 15; length++)
            {
                code = (code + count[length - 1]) << 1;
                next[length] = code;
            }

            for (int symbol = 0; symbol < lengths.Length; symbol++)
            {
                if (lengths[symbol] != 0)
                {
                    _symbols[(lengths[symbol], next[lengths[symbol]]++)] = symbol;
                }
            }
        }

        public int Decode(Reader reader)
        {
            int code = 0;
            for (int length = 1; length <= 15; length++)
            {
                code = (code << 1) | reader.Bits(1);
                if (_symbols.TryGetValue((length, code), out int symbol))
                {
                    return symbol;
                }
            }

            throw new InvalidOperationException("DEFLATE audit: a code with no symbol");
        }
    }
}
