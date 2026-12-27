using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using ManagedCompressions.Internal;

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

        // Three bits each, 19 at most: all of them but one fit the bits at hand.
        Span<byte> codeLengths = stackalloc byte[DecodeTable.CodeLengthSymbols];
        codeLengths.Clear();
        ReadOnlySpan<byte> order = DecodeTable.CodeLengthOrder[..codeLengthCount];
        int atOnce = Math.Min(codeLengthCount, DecodeTable.CodeLengthSymbols - 1);
        if (!Need(ref c, 3 * atOnce))
        {
            return ZlibError.Truncated;
        }

        ulong bits = c.Bits;
        for (int i = 0; i < atOnce; i++)
        {
            codeLengths[order[i]] = (byte)(bits & 7);
            bits >>= 3;
        }

        Drop(ref c, 3 * atOnce);
        if (codeLengthCount != atOnce)
        {
            if (!Need(ref c, 3))
            {
                return ZlibError.Truncated;
            }

            codeLengths[order[atOnce]] = (byte)(c.Bits & 7);
            Drop(ref c, 3);
        }

        uint[] codeLengthTable = _codeLengthTable;
        if (DecodeTable.Build(codeLengths, DecodeTable.Kind.CodeLengths, codeLengthTable, out _) != DecodeTable.Outcome.Built)
        {
            return ZlibError.InvalidCodeLengthsSet;
        }

        Span<byte> lengths = _lengths.AsSpan(0, literalCount + distanceCount);
        ZlibError error = ReadCodeLengths(ref c, Pointer(codeLengthTable), Pointer(_lengths), lengths.Length);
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
    /// The <paramref name="total"/> code lengths of the literal/length and distance codes, one sequence: lengths
    /// 0 to 15, and repeats, of the length before (16, 3 to 6 times) or of zeros (17, 3 to 10; 18, 11 to 138).
    /// <paramref name="lengths"/> has room for <see cref="RoomForARun"/> more.
    /// </summary>
    /// <remarks>
    /// Which code comes next is hard to predict, so a length and a repeat take the same path: a run of one
    /// symbol or more, written sixteen at once. Only the long runs of zeros have more to write. What a code
    /// may not do, repeat a length before the first or go on past the last symbol, is found at the end.
    /// </remarks>
    private static ZlibError ReadCodeLengths(ref Cursor c, uint* table, byte* lengths, int total)
    {
        const int NoLength = 0xF0;
        ulong bits = c.Bits;
        int count = c.Count;
        byte* next = c.In;
        byte* end = c.InEnd;
        int previous = NoLength;
        int have = 0;
        do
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

            // SAFETY: the table has an entry for each value of seven bits. A run starts below the total, and
            // is 138 lengths at most, written by whole vectors: within the room past them.
            uint entry = table[bits & (DecodeTable.CodeLengthTableSize - 1)];
            int consumed = DecodeTable.Consumed(entry);
            if (consumed > count)
            {
                break;
            }

            int run = DecodeTable.Run(entry) + (int)((bits & ((1UL << consumed) - 1)) >> DecodeTable.CodeLength(entry));
            bits >>= consumed;
            count -= consumed;
            previous = DecodeTable.RepeatedLength(entry, previous);
            Vector128<byte> repeated = Vector128.Create((byte)previous);
            Bounds.Range(have, Vector128<byte>.Count, total + RoomForARun);
            repeated.Store(lengths + have);
            for (int i = Vector128<byte>.Count; i < run; i += Vector128<byte>.Count)
            {
                Bounds.Range(have + i, Vector128<byte>.Count, total + RoomForARun);
                repeated.Store(lengths + have + i);
            }

            have += run;
        }
        while (have < total);

        c.Bits = bits;
        c.Count = count;
        c.In = next;
        return have > total || (have > 0 && lengths[0] == NoLength) ? ZlibError.InvalidBitLengthRepeat
            : have < total ? ZlibError.Truncated
            : ZlibError.None;
    }

    /// <summary>The longest run of <see cref="ReadCodeLengths"/>, in whole vectors.</summary>
    private const int RoomForARun = 144;
}
