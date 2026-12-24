using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using ManagedCompressions.Internal;
using static ManagedCompressions.Zlib.Internal.DecodeTable;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>The symbols of a fixed or dynamic block: literals, and lengths with their distances.</summary>
/// <remarks>
/// <para>
/// Far from the ends of the source and of the destination, <see cref="FastLoop"/> decodes without
/// counting either: each of its turns reads at most 15 bytes and writes at most 34 besides a match, so it
/// runs while <see cref="FastInputMargin"/> and <see cref="FastOutputMargin"/> are left, and its copies may
/// write past a match into the margin. A match that would leave less is given back to the caller. Near either end, <see cref="CarefulLoop"/> takes one item at a time,
/// and checks that its bits have arrived and that there is room for it.
/// </para>
/// <para>
/// The bit buffer is refilled by one read of eight bytes, shifted above the bits it holds: it then holds
/// 56 to 63 bits, and the input moves past the whole bytes it took. The bits above the count are those
/// of the next bytes, read again by the next refill to the same place: a byte read alone puts the same
/// bits there. Its bits cover three literals, or a length and the lookup of its distance.
/// </para>
/// </remarks>
internal sealed unsafe partial class DecodeEngine
{
    /// <summary>Two refills a turn, the first moving 7 bytes at most, the second reading 8.</summary>
    private const int FastInputMargin = 16;

    /// <summary>Two literals before a match, and the 31 bytes at most that its copy writes past it.</summary>
    private const int FastOutputMargin = 2 + 32;

    /// <summary>What the loops return when the margins are reached: the careful loop goes on.</summary>
    private const ZlibError MarginReached = (ZlibError)(-1);

    /// <summary>What the fast loop returns at a match that reaches before the destination's start, or near its end.</summary>
    private const ZlibError MatchGivenBack = (ZlibError)(-2);

    private const uint LiteralRootMask = (1u << LiteralRootBits) - 1;
    private const uint DistanceRootMask = (1u << DistanceRootBits) - 1;

    /// <summary>The symbols of the current block, up to its end or to where the call stops.</summary>
    private ZlibError DecodeSymbols(ref Cursor c)
    {
        if (_matchLeft != 0)
        {
            nuint room = (nuint)(c.OutEnd - c.Out);
            if (room == 0)
            {
                return ZlibError.DestinationTooSmall;
            }

            nuint n = Math.Min((nuint)_matchLeft, room);
            Copy(ref c, (nuint)_matchDistance, n);
            _matchLeft -= (int)n;
            if (_matchLeft != 0)
            {
                return ZlibError.DestinationTooSmall;
            }
        }

        Codes codes = _fixedBlock
            ? new Codes(Pointer(FixedLiterals), 0, Pointer(FixedDistances), 0)
            : new Codes(Pointer(_literalTable), _literalSubtableMask, Pointer(_distanceTable), _distanceSubtableMask);
        ZlibError result;
        while ((result = FastLoop(ref c, in codes, out nuint length, out nuint distance)) == MatchGivenBack)
        {
            // From the history, if the match starts before the destination's start and the history holds that far.
            if (distance > (nuint)(c.Out - c.OutStart) + (nuint)_historyHave)
            {
                return ZlibError.InvalidDistanceTooFarBack;
            }

            result = CopyWithin(ref c, distance, length);
            if (result != ZlibError.None)
            {
                return result;
            }
        }

        return result == MarginReached ? CarefulLoop(ref c, in codes) : result;
    }

    /// <summary>
    /// The symbols, while the margins last, without counting the source or the destination. The cursor
    /// is copied into locals, which the JIT keeps in registers: the loop calls nothing, and leaves for
    /// what is rare, a match that reaches before the destination's start or near its end included.
    /// </summary>
    /// <remarks>
    /// After a match, the buffer is refilled and the next entry looked up before the match is copied: the
    /// lookup does not wait on the copy, whose length the processor cannot predict.
    /// </remarks>
    /// <returns>
    /// <see cref="ZlibError.None"/> at the end of the block, <see cref="MarginReached"/>,
    /// <see cref="MatchGivenBack"/> with the match it stopped at, taken but not written, or the check that
    /// failed.
    /// </returns>
    private static ZlibError FastLoop(ref Cursor c, in Codes codes, out nuint matchLength, out nuint matchDistance)
    {
        matchLength = 0;
        matchDistance = 0;
        byte* next = c.In;
        byte* outNext = c.Out;

        // The room left compared, not the pointers moved back by the margins: an empty span may be at
        // address zero (default, Span<byte>.Empty), where a pointer moved back wraps around to the top
        // of the address space and passes any comparison. Past this check, each end lies a margin
        // above its cursor, so the limits do not wrap.
        if (c.InEnd - next < FastInputMargin || c.OutEnd - outNext < FastOutputMargin)
        {
            return MarginReached;
        }

        byte* inLimit = c.InEnd - FastInputMargin;
        byte* outLimit = c.OutEnd - FastOutputMargin;

        Bounds.Within(next, FastInputMargin, c.InStart, c.InEnd);
        Bounds.Within(outNext, FastOutputMargin, c.OutStart, c.OutEnd);
        uint* literals = codes.Literals;
        uint* distances = codes.Distances;
        byte* outStart = c.OutStart;
        ulong bits = c.Bits;
        int count = c.Count;
        ZlibError result = MarginReached;

        Bounds.Within(next, 8, c.InStart, c.InEnd);
        bits |= Unsafe.ReadUnaligned<ulong>(next) << count;
        next += (uint)(count ^ 63) >> 3;
        count |= 56;
        uint entry = literals[bits & LiteralRootMask];
        for (;;)
        {
            // The margins hold for the turn: the refill before it included, two more at most in it.
            if (next >= inLimit || outNext >= outLimit)
            {
                break;
            }

            // Up to three literals of the root, ten bits each at most, from the 56 bits of a refill.
            if ((int)entry < 0)
            {
                bits >>= (int)entry;
                count -= (int)(entry & 0xFF);
                *outNext++ = (byte)(entry >> 16);
                entry = literals[bits & LiteralRootMask];
                if ((int)entry < 0)
                {
                    bits >>= (int)entry;
                    count -= (int)(entry & 0xFF);
                    *outNext++ = (byte)(entry >> 16);
                    entry = literals[bits & LiteralRootMask];
                    if ((int)entry < 0)
                    {
                        bits >>= (int)entry;
                        count -= (int)(entry & 0xFF);
                        *outNext++ = (byte)(entry >> 16);
                        goto Refill;
                    }
                }
            }

            if ((entry & SpecialFlag) != 0)
            {
                if ((entry & LinkFlag) != 0)
                {
                    // SAFETY: a link's subtable lies within the table, and its index is masked to the subtable's size.
                    uint index = (entry >> 16) + ((uint)(bits >> LiteralRootBits) & codes.LiteralSubtableMask);
                    Bounds.Index((nint)index, LiteralTableSize);
                    entry = literals[index];
                    if ((int)entry < 0)
                    {
                        bits >>= (int)entry;
                        count -= (int)(entry & 0xFF);
                        *outNext++ = (byte)(entry >> 16);
                        goto Refill;
                    }
                }

                if ((entry & SpecialFlag) != 0)
                {
                    if ((entry & EndOfBlockFlag) != 0)
                    {
                        bits >>= (int)entry;
                        count -= (int)(entry & 0xFF);
                        result = ZlibError.None;
                    }
                    else
                    {
                        result = ZlibError.InvalidLiteralLengthCode;
                    }

                    break;
                }
            }

            // A length: its code and extra bits take 20 bits at most, which two literals before leave.
            ulong saved = bits;
            bits >>= (int)entry;
            count -= (int)(entry & 0xFF);
            nuint length = (entry >> 16) + Extra(saved, entry);

            // Its distance takes 28 bits at most, and the lookup after it 10: the buffer holds 16 at least,
            // enough for the root of the distance, looked up while the buffer is refilled.
            uint d = distances[bits & DistanceRootMask];
            if (count < 28 + LiteralRootBits)
            {
                Bounds.Within(next, 8, c.InStart, c.InEnd);
                bits |= Unsafe.ReadUnaligned<ulong>(next) << count;
                next += (uint)(count ^ 63) >> 3;
                count |= 56;
            }

            if ((d & SpecialFlag) != 0)
            {
                if ((d & LinkFlag) == 0)
                {
                    result = ZlibError.InvalidDistanceCode;
                    break;
                }

                uint index = (d >> 16) + ((uint)(bits >> DistanceRootBits) & codes.DistanceSubtableMask);
                Bounds.Index((nint)index, DistanceTableSize);
                d = distances[index];
                if ((d & SpecialFlag) != 0)
                {
                    result = ZlibError.InvalidDistanceCode;
                    break;
                }
            }

            saved = bits;
            bits >>= (int)d;
            count -= (int)(d & 0xFF);
            nuint distance = (d >> 16) + Extra(saved, d);
            if (distance > (nuint)(outNext - outStart) || outNext + length > outLimit)
            {
                matchLength = length;
                matchDistance = distance;
                result = MatchGivenBack;
                break;
            }

            // The next entry, from the 10 bits left at least, while the buffer is refilled.
            entry = literals[bits & LiteralRootMask];
            Bounds.Within(next, 8, c.InStart, c.InEnd);
            bits |= Unsafe.ReadUnaligned<ulong>(next) << count;
            next += (uint)(count ^ 63) >> 3;
            count |= 56;

            Bounds.Within(outNext, (nint)length + 31, c.OutStart, c.OutEnd);
            CopyMatch(outNext, distance, outNext + length);
            outNext += length;
            continue;

        Refill:
            // After literals, 21 bits at least are left: the next entry is looked up while the buffer is refilled.
            entry = literals[bits & LiteralRootMask];
            Bounds.Within(next, 8, c.InStart, c.InEnd);
            bits |= Unsafe.ReadUnaligned<ulong>(next) << count;
            next += (uint)(count ^ 63) >> 3;
            count |= 56;
        }

        c.In = next;
        c.Out = outNext;
        c.Bits = bits;
        c.Count = count;
        return result;
    }

    /// <summary>
    /// The symbols one item at a time, near the end of the source or of the destination: a literal, or a
    /// length and its distance, decoded once their bits have all arrived, checked, then written if there
    /// is room. An item that cannot be taken is left in the bit buffer.
    /// </summary>
    /// <returns><see cref="ZlibError.None"/> at the end of the block, or why the call stops.</returns>
    private ZlibError CarefulLoop(ref Cursor c, in Codes codes)
    {
        uint* literals = codes.Literals;
        uint* distances = codes.Distances;
        uint literalSubtableMask = codes.LiteralSubtableMask;
        uint distanceSubtableMask = codes.DistanceSubtableMask;
        ulong bits = c.Bits;
        int count = c.Count;
        byte* next = c.In;
        byte* end = c.InEnd;
        ZlibError result;
        for (;;)
        {
            while (count < 56 && next < end)
            {
                bits |= (ulong)*next++ << count;
                count += 8;
            }

            uint entry = literals[bits & LiteralRootMask];
            if ((entry & (SpecialFlag | LinkFlag)) == (SpecialFlag | LinkFlag))
            {
                // SAFETY: a link's subtable lies within the table, and its index is masked to the subtable's size.
                uint index = Value(entry) + ((uint)(bits >> LiteralRootBits) & literalSubtableMask);
                Bounds.Index((nint)index, LiteralTableSize);
                entry = literals[index];
            }

            int entryBits = (int)(entry & 0x3F);
            if (entryBits > count)
            {
                result = ZlibError.Truncated;
                break;
            }

            if ((int)entry < 0)
            {
                if (c.Out == c.OutEnd)
                {
                    result = ZlibError.DestinationTooSmall;
                    break;
                }

                bits >>= entryBits;
                count -= entryBits;
                *c.Out++ = (byte)(entry >> 16);
                continue;
            }

            if ((entry & SpecialFlag) != 0)
            {
                if ((entry & EndOfBlockFlag) != 0)
                {
                    bits >>= entryBits;
                    count -= entryBits;
                    result = ZlibError.None;
                }
                else
                {
                    result = ZlibError.InvalidLiteralLengthCode;
                }

                break;
            }

            nuint length = Value(entry) + Extra(bits, entry);
            ulong rest = bits >> entryBits;
            int restCount = count - entryBits;
            uint d = distances[rest & DistanceRootMask];
            if ((d & (SpecialFlag | LinkFlag)) == (SpecialFlag | LinkFlag))
            {
                // SAFETY: as for the literal/length table.
                uint index = Value(d) + ((uint)(rest >> DistanceRootBits) & distanceSubtableMask);
                Bounds.Index((nint)index, DistanceTableSize);
                d = distances[index];
            }

            int distanceBits = (int)(d & 0x3F);
            if (distanceBits > restCount)
            {
                result = ZlibError.Truncated;
                break;
            }

            if ((d & SpecialFlag) != 0)
            {
                result = ZlibError.InvalidDistanceCode;
                break;
            }

            nuint distance = Value(d) + Extra(rest, d);

            // zlib-ng looks for room before it looks back: a full destination stops it first.
            if (c.Out == c.OutEnd)
            {
                result = ZlibError.DestinationTooSmall;
                break;
            }

            if (distance > (nuint)(c.Out - c.OutStart) + (nuint)_historyHave)
            {
                result = ZlibError.InvalidDistanceTooFarBack;
                break;
            }

            bits = rest >> distanceBits;
            count = restCount - distanceBits;
            result = CopyWithin(ref c, distance, length);
            if (result != ZlibError.None)
            {
                break;
            }
        }

        c.Bits = bits;
        c.Count = count;
        c.In = next;
        return result;
    }

    /// <summary>The tables of a block, and the masks of the bits past their roots that index their subtables.</summary>
    private readonly struct Codes(uint* literals, uint literalSubtableMask, uint* distances, uint distanceSubtableMask)
    {
        public readonly uint* Literals = literals;
        public readonly uint LiteralSubtableMask = literalSubtableMask;
        public readonly uint* Distances = distances;
        public readonly uint DistanceSubtableMask = distanceSubtableMask;
    }

    /// <summary>The extra bits of a length or a distance: those of <paramref name="bits"/> between the entry's code and the bits it consumes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Extra(ulong bits, uint entry) =>
        Bmi2.X64.IsSupported
            ? (uint)(Bmi2.X64.ZeroHighBits(bits, entry) >> (int)(entry >> 8))
            : (uint)((bits & ((1UL << (int)entry) - 1)) >> (int)(entry >> 8));

    /// <summary>
    /// Writes a match, or the start of it the destination has room for: the rest is kept for the next call.
    /// </summary>
    private ZlibError CopyWithin(ref Cursor c, nuint distance, nuint length)
    {
        nuint n = Math.Min(length, (nuint)(c.OutEnd - c.Out));
        Copy(ref c, distance, n);
        if (n == length)
        {
            return ZlibError.None;
        }

        _matchLeft = (int)(length - n);
        _matchDistance = (int)distance;
        return ZlibError.DestinationTooSmall;
    }

    /// <summary>Writes <paramref name="length"/> bytes of a match exactly, from the destination or the history before it.</summary>
    private void Copy(ref Cursor c, nuint distance, nuint length)
    {
        nuint produced = (nuint)(c.Out - c.OutStart);
        if (distance > produced)
        {
            CopyFromHistory(c.Out, c.OutStart, distance, length);
        }
        else
        {
            CopyExact(c.Out, distance, length);
        }

        c.Out += length;
    }

    /// <summary>
    /// Copies a match from <paramref name="distance"/> bytes back up to <paramref name="end"/>, in steps
    /// that write up to 31 bytes past it. A step reads bytes written before it: 32-byte steps from 32 bytes
    /// back or more, 16-byte steps from 16 back. Below 16, the distance's bytes repeated over 16 bytes by
    /// a shuffle, stored again and again, each time a multiple of the distance further: the copy then
    /// reads nothing it has just written, which the processor would make it wait for.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyMatch(byte* to, nuint distance, byte* end)
    {
        byte* from = to - distance;
        if (distance < 16)
        {
            if (!Ssse3.IsSupported && !AdvSimd.Arm64.IsSupported)
            {
                CopyShortScalar(to, distance, end);
                return;
            }

            Vector128<byte> indices = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(RepeatIndices), distance * 16);
            Vector128<byte> pattern = Ssse3.IsSupported
                ? Ssse3.Shuffle(Vector128.Load(from), indices)
                : AdvSimd.Arm64.VectorTableLookup(Vector128.Load(from), indices);
            nuint step = RepeatSteps[(int)distance];
            if (step == 16 && Vector256.IsHardwareAccelerated)
            {
                Vector256<byte> wide = Vector256.Create(pattern, pattern);
                do
                {
                    Vector256.Store(wide, to);
                    to += 32;
                }
                while (to < end);
                return;
            }

            do
            {
                Vector128.Store(pattern, to);
                to += step;
            }
            while (to < end);
            return;
        }
        else if (distance >= 32 && Vector256.IsHardwareAccelerated)
        {
            do
            {
                Vector256.Store(Vector256.Load(from), to);
                from += 32;
                to += 32;
            }
            while (to < end);
            return;
        }

        while (to < end)
        {
            Vector128.Store(Vector128.Load(from), to);
            from += 16;
            to += 16;
        }
    }

    /// <summary>A distance below 16 without a byte shuffle: 8-byte steps that move by the distance below 8, by 8 above.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CopyShortScalar(byte* to, nuint distance, byte* end)
    {
        byte* from = to - distance;
        nuint step = distance < 8 ? distance : 8;
        do
        {
            Unsafe.WriteUnaligned(to, Unsafe.ReadUnaligned<ulong>(from));
            from += step;
            to += step;
        }
        while (to < end);
    }

    /// <summary>
    /// Copies a match of <paramref name="length"/> bytes from <paramref name="distance"/> back, writing no
    /// byte past it. A match that overlaps itself is copied in pieces that each read only bytes written
    /// before: the distance's bytes, then twice as many, and so on.
    /// </summary>
    private static void CopyExact(byte* to, nuint distance, nuint length)
    {
        byte* from = to - distance;
        while (length != 0)
        {
            nuint n = Math.Min((nuint)(to - from), length);
            Buffer.MemoryCopy(from, to, n, n);
            to += n;
            length -= n;
        }
    }

    /// <summary>
    /// For each distance below 16, the place of each of 16 bytes among the distance's bytes:
    /// <c>i % distance</c>. The row of distance 0 is never used.
    /// </summary>
    private static ReadOnlySpan<byte> RepeatIndices =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1,
        0, 1, 2, 0, 1, 2, 0, 1, 2, 0, 1, 2, 0, 1, 2, 0,
        0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3,
        0, 1, 2, 3, 4, 0, 1, 2, 3, 4, 0, 1, 2, 3, 4, 0,
        0, 1, 2, 3, 4, 5, 0, 1, 2, 3, 4, 5, 0, 1, 2, 3,
        0, 1, 2, 3, 4, 5, 6, 0, 1, 2, 3, 4, 5, 6, 0, 1,
        0, 1, 2, 3, 4, 5, 6, 7, 0, 1, 2, 3, 4, 5, 6, 7,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 0, 1, 2, 3, 4, 5, 6,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 0, 1, 2, 3, 4, 5,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 0, 1, 2, 3, 4,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 0, 1, 2, 3,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 0, 1, 2,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 0, 1,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 0,
    ];

    /// <summary>For each distance below 16, its largest multiple of 16 or less: how far each store of the repeated bytes moves.</summary>
    private static ReadOnlySpan<byte> RepeatSteps => [0, 16, 16, 15, 16, 15, 12, 14, 16, 9, 10, 11, 12, 13, 14, 15];
}
