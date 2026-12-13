using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>A dynamic block's header (RFC 1951, 3.2.7): its codes, as code lengths coded with a code of their own.</summary>
internal sealed unsafe partial class DecodeEngine
{
    /// <summary>
    /// The header of a dynamic block, read whole or not at all. When the source ends inside it, its bytes
    /// are kept in <see cref="_stage"/> and the header read again from its start once more arrive: a
    /// header that spans calls is rare, and this keeps the reading of one a plain loop.
    /// </summary>
    private ZlibError ReadDynamicHeader(ref Cursor c)
    {
        if (!_headerKept)
        {
            ulong startBits = c.Bits;
            int startCount = c.Count;
            byte* start = c.In;
            ZlibError result = ParseDynamicHeader(ref c);
            if (result != ZlibError.Truncated)
            {
                return result;
            }

            // Every byte from the header's start is the header's: keep them, and the bits before them, even
            // when the bits alone are all there is.
            int length = (int)(c.InEnd - start);
            Debug.Assert(length < StageSize, "a header that fits the stage");
            new ReadOnlySpan<byte>(start, length).CopyTo(_stage);
            _headerKept = true;
            _staged = length;
            _stageBits = startBits & ((1UL << startCount) - 1);
            _stageBitCount = startCount;
            c.In = c.InEnd;
            c.Bits = 0;
            c.Count = 0;
            return ZlibError.Truncated;
        }

        int before = _staged;
        int added = (int)Math.Min(c.InEnd - c.In, StageSize - before);
        new ReadOnlySpan<byte>(c.In, added).CopyTo(_stage.AsSpan(before));
        fixed (byte* stage = _stage)
        {
            var t = new Cursor { In = stage, InStart = stage, InEnd = stage + before + added, Bits = _stageBits, Count = _stageBitCount };
            ZlibError result = ParseDynamicHeader(ref t);
            if (result == ZlibError.Truncated)
            {
                Debug.Assert(before + added < StageSize, "a header that fits the stage");
                _staged = before + added;
                c.In += added;
                return ZlibError.Truncated;
            }

            if (result != ZlibError.None)
            {
                return result;
            }

            // The header took every byte kept before, since they did not hold it, and the first of this call's.
            int taken = (int)(t.In - stage);
            Debug.Assert(taken >= before, "the kept bytes taken first");
            c.In += taken - before;
            c.Bits = t.Bits;
            c.Count = t.Count;
            _headerKept = false;
            _staged = 0;
            return ZlibError.None;
        }
    }

    /// <summary>
    /// Reads a dynamic block's header from the cursor and builds its tables: the counts, the code length
    /// code, the code lengths of the two codes, each checked as soon as it has arrived.
    /// </summary>
    private ZlibError ParseDynamicHeader(ref Cursor c)
    {
        if (!Need(ref c, 14))
        {
            return ZlibError.Truncated;
        }

        int literalCount = (int)(c.Bits & 0x1F) + 257;
        int distanceCount = (int)((c.Bits >> 5) & 0x1F) + 1;
        int codeLengthCount = (int)((c.Bits >> 10) & 0xF) + 4;
        Drop(ref c, 14);
        if (literalCount > 286 || distanceCount > 30)
        {
            return ZlibError.TooManyLengthOrDistanceSymbols;
        }

        Span<byte> codeLengths = stackalloc byte[DecodeTable.CodeLengthSymbols];
        codeLengths.Clear();
        ReadOnlySpan<byte> order = DecodeTable.CodeLengthOrder;
        for (int i = 0; i < codeLengthCount; i++)
        {
            if (!Need(ref c, 3))
            {
                return ZlibError.Truncated;
            }

            codeLengths[order[i]] = (byte)(c.Bits & 7);
            Drop(ref c, 3);
        }

        uint[] codeLengthTable = _codeLengthTable;
        if (DecodeTable.Build(codeLengths, DecodeTable.Kind.CodeLengths, codeLengthTable, out _) != DecodeTable.Outcome.Built)
        {
            return ZlibError.InvalidCodeLengthsSet;
        }

        Span<byte> lengths = _lengths.AsSpan(0, literalCount + distanceCount);
        ZlibError error = ReadCodeLengths(ref c, codeLengthTable, lengths);
        if (error != ZlibError.None)
        {
            return error;
        }

        if (lengths[256] == 0)
        {
            return ZlibError.MissingEndOfBlock;
        }

        if (DecodeTable.Build(lengths[..literalCount], DecodeTable.Kind.Literals, _literalTable, out _literalSubtableMask) != DecodeTable.Outcome.Built)
        {
            return ZlibError.InvalidLiteralLengthsSet;
        }

        if (DecodeTable.Build(lengths[literalCount..], DecodeTable.Kind.Distances, _distanceTable, out _distanceSubtableMask) != DecodeTable.Outcome.Built)
        {
            return ZlibError.InvalidDistancesSet;
        }

        return ZlibError.None;
    }

    /// <summary>
    /// The code lengths of the literal/length and distance codes, one sequence: lengths 0 to 15, and
    /// repeats, of the length before (16, 3 to 6 times) or of zeros (17, 3 to 10; 18, 11 to 138).
    /// </summary>
    private static ZlibError ReadCodeLengths(ref Cursor c, uint[] table, Span<byte> lengths)
    {
        ulong bits = c.Bits;
        int count = c.Count;
        byte* next = c.In;
        byte* end = c.InEnd;
        ZlibError result = ZlibError.None;
        int have = 0;
        while (have < lengths.Length)
        {
            // A code and its extra bits take 14 bits at most. One read of eight bytes when they are
            // there (the bits above count then are the next bytes', as a read of one byte puts them),
            // one byte at a time near the end.
            if (count < 14)
            {
                if (end - next >= 8)
                {
                    bits |= Unsafe.ReadUnaligned<ulong>(next) << count;
                    next += (63 - count) >> 3;
                    count |= 56;
                }
                else
                {
                    while (count < 56 && next < end)
                    {
                        bits |= (ulong)*next++ << count;
                        count += 8;
                    }
                }
            }

            uint entry = table[(int)(bits & (DecodeTable.CodeLengthTableSize - 1))];
            int codeBits = DecodeTable.Consumed(entry);
            uint symbol = DecodeTable.Value(entry);
            if (symbol < 16)
            {
                if (codeBits > count)
                {
                    result = ZlibError.Truncated;
                    break;
                }

                bits >>= codeBits;
                count -= codeBits;
                lengths[have++] = (byte)symbol;
                continue;
            }

            int extraBits = symbol == 16 ? 2 : symbol == 17 ? 3 : 7;
            if (codeBits + extraBits > count)
            {
                result = ZlibError.Truncated;
                break;
            }

            bits >>= codeBits;
            count -= codeBits;
            int extra = (int)bits & ((1 << extraBits) - 1);
            bits >>= extraBits;
            count -= extraBits;
            byte value = 0;
            int repeat;
            if (symbol == 16)
            {
                if (have == 0)
                {
                    result = ZlibError.InvalidBitLengthRepeat;
                    break;
                }

                value = lengths[have - 1];
                repeat = 3 + extra;
            }
            else
            {
                repeat = (symbol == 17 ? 3 : 11) + extra;
            }

            if (repeat > lengths.Length - have)
            {
                result = ZlibError.InvalidBitLengthRepeat;
                break;
            }

            lengths.Slice(have, repeat).Fill(value);
            have += repeat;
        }

        c.Bits = bits;
        c.Count = count;
        c.In = next;
        return result;
    }
}
