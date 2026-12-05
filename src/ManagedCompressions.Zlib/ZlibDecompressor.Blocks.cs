using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using ManagedCompressions.Internal;
using ManagedCompressions.Zlib.Internal;
using static ManagedCompressions.Zlib.Internal.DecodeTables;

namespace ManagedCompressions.Zlib;

/// <summary>The DEFLATE blocks, decoded straight into the destination.</summary>
/// <remarks>
/// <para>
/// The bits are read LSB first into a 64-bit buffer. While the input has <see cref="FastInputMargin"/>
/// bytes left and the output <see cref="FastOutputMargin"/>, a fast loop decodes without checks: it
/// refills with one 8-byte load (libdeflate's branchless refill: the buffer then holds 56 to 63 bits,
/// enough for three literals or one length and distance), and copies matches in 16-byte or 8-byte
/// steps that may write past their end, into the margin. Within it every bit is a bit of the input and
/// every write has room, so the checks it keeps are those of the stream itself.
/// </para>
/// <para>
/// Then a careful loop takes one symbol at a time and checks in zlib-ng's order: it pulls one byte
/// at a time, only when the next code needs it, so that the end of the input is found where zlib-ng
/// finds it; a symbol is decoded and checked before the room for it is.
/// </para>
/// <para>
/// The fast loop keeps the buffer's invariant of libdeflate: the next input byte holds the bit
/// <c>count</c> bits past the buffer's first, and the bits above <c>count</c> are the input's next bits
/// (a refill writes them again, unchanged). The careful loop wants zeros there, and clears them.
/// </para>
/// </remarks>
public sealed unsafe partial class ZlibDecompressor
{
    /// <summary>Two refills of 8 bytes, each of which moves at most 7.</summary>
    private const int FastInputMargin = 32;

    /// <summary>Three literals and a match of 258 bytes, whose copy writes up to 15 bytes past its end.</summary>
    private const int FastOutputMargin = 3 + 258 + 16;

    private const uint LiteralMask = (1u << LiteralBits) - 1;
    private const uint DistanceMask = (1u << DistanceBits) - 1;


    /// <summary>What <see cref="FastLoop"/> returns when less than its margins remain: the careful loop goes on.</summary>
    private const int MarginReached = -1;

    /// <summary>What the loops return at the end of the block; otherwise they return a <see cref="ZlibError"/>.</summary>
    private const int BlockEnded = -2;

    private ZlibError DecodeBlocks(ref byte* inNextRef, byte* inEnd, byte* outStart, ref byte* outNextRef, byte* outEnd)
    {
        byte* inNext = inNextRef;
        byte* outNext = outNextRef;
        ulong bits = 0;
        int count = 0;
        uint* literals = Pointer(_literals);
        uint* distances = Pointer(_distances);
        ZlibError error;
        bool last;
        do
        {
            // The fast loop leaves the input's next bits above count; the careful code wants zeros.
            bits &= (1UL << count) - 1;
            if (!Need(ref bits, ref count, ref inNext, inEnd, 3))
            {
                error = ZlibError.Truncated;
                goto Leave;
            }

            last = (bits & 1) != 0;
            uint type = (uint)(bits >> 1) & 3;
            bits >>= 3;
            count -= 3;
            uint* lit;
            uint* dist;
            if (type == 0)
            {
                error = CopyStored(ref bits, ref count, ref inNext, inEnd, ref outNext, outEnd);
                if (error != ZlibError.None)
                {
                    goto Leave;
                }

                continue;
            }
            else if (type == 1)
            {
                lit = Pointer(FixedLiterals);
                dist = Pointer(FixedDistances);
            }
            else if (type == 2)
            {
                error = ReadDynamicHeader(ref bits, ref count, ref inNext, inEnd, literals, distances);
                if (error != ZlibError.None)
                {
                    goto Leave;
                }

                lit = literals;
                dist = distances;
            }
            else
            {
                error = ZlibError.InvalidBlockType;
                goto Leave;
            }

            int result = FastLoop(lit, dist, ref bits, ref count, ref inNext, inEnd, outStart, ref outNext, outEnd);
            if (result == MarginReached)
            {
                result = CarefulLoop(lit, dist, ref bits, ref count, ref inNext, inEnd, outStart, ref outNext, outEnd);
            }

            if (result != BlockEnded)
            {
                error = (ZlibError)result;
                goto Leave;
            }
        }
        while (!last);

        // The input resumes at the first byte the blocks did not touch: the whole bytes still in the
        // buffer go back, the bits of a byte the last block ended in are dropped.
        inNext -= count >> 3;
        error = ZlibError.None;

    Leave:
        inNextRef = inNext;
        outNextRef = outNext;
        return error;
    }

    /// <summary>
    /// The symbols of a block while the margins last, without checks but the stream's own. The state is
    /// copied into locals, which the JIT keeps in registers, and written back on return.
    /// </summary>
    /// <returns><see cref="BlockEnded"/>, <see cref="MarginReached"/>, or the error that stopped it.</returns>
    private static int FastLoop(uint* lit, uint* dist, ref ulong bitsRef, ref int countRef, ref byte* inNextRef, byte* inEnd, byte* outStart, ref byte* outNextRef, byte* outEnd)
    {
        ulong bits = bitsRef;
        int count = countRef;
        byte* inNext = inNextRef;
        byte* inStart = inNext;
        byte* outNext = outNextRef;
        int result = MarginReached;
        while (inEnd - inNext >= FastInputMargin && outEnd - outNext >= FastOutputMargin)
        {
            Bounds.Within(inNext, 8, inStart, inEnd);
            bits |= Unsafe.ReadUnaligned<ulong>(inNext) << count;
            inNext += (63 - count) >> 3;
            count |= 56;

            uint entry = lit[bits & LiteralMask];
            if ((int)entry < 0)
            {
                bits >>= (byte)entry;
                count -= (byte)entry;
                *outNext++ = (byte)(entry >> 16);
                entry = lit[bits & LiteralMask];
                if ((int)entry < 0)
                {
                    bits >>= (byte)entry;
                    count -= (byte)entry;
                    *outNext++ = (byte)(entry >> 16);
                    entry = lit[bits & LiteralMask];
                    if ((int)entry < 0)
                    {
                        bits >>= (byte)entry;
                        count -= (byte)entry;
                        *outNext++ = (byte)(entry >> 16);
                        continue;
                    }
                }

                // A length, an end or a subtable follows: refill for its code and the distance's. The
                // refill adds bits above the ones the entry was looked up with, which it keeps.
                Bounds.Within(inNext, 8, inStart, inEnd);
                bits |= Unsafe.ReadUnaligned<ulong>(inNext) << count;
                inNext += (63 - count) >> 3;
                count |= 56;
            }

            if ((entry & ExceptionalFlag) != 0)
            {
                if ((entry & SubtableFlag) != 0)
                {
                    bits >>= LiteralBits;
                    count -= LiteralBits;
                    entry = lit[(entry >> 16) + ((uint)bits & ((1u << (int)((entry >> 8) & 0xF)) - 1))];
                    if ((int)entry < 0)
                    {
                        bits >>= (byte)entry;
                        count -= (byte)entry;
                        *outNext++ = (byte)(entry >> 16);
                        continue;
                    }
                }

                if ((entry & ExceptionalFlag) != 0)
                {
                    if ((entry & EndOfBlockFlag) != 0)
                    {
                        bits >>= (byte)entry;
                        count -= (byte)entry;
                        result = BlockEnded;
                        break;
                    }

                    result = (int)ZlibError.InvalidLiteralLengthCode;
                    break;
                }
            }

            int total = (byte)entry;
            uint length = (entry >> 16) + (uint)(LowBits(bits, total) >> (int)((entry >> 8) & 0xF));
            bits >>= total;
            count -= total;

            uint d = dist[bits & DistanceMask];
            if ((d & ExceptionalFlag) != 0)
            {
                if ((d & SubtableFlag) != 0)
                {
                    bits >>= DistanceBits;
                    count -= DistanceBits;
                    d = dist[(d >> 16) + ((uint)bits & ((1u << (int)((d >> 8) & 0xF)) - 1))];
                }

                if ((d & ExceptionalFlag) != 0)
                {
                    result = (int)ZlibError.InvalidDistanceCode;
                    break;
                }
            }

            total = (byte)d;
            nuint distance = (d >> 16) + (uint)(LowBits(bits, total) >> (int)((d >> 8) & 0xF));
            bits >>= total;
            count -= total;
            if (distance > (nuint)(outNext - outStart))
            {
                result = (int)ZlibError.InvalidDistanceTooFarBack;
                break;
            }

            Bounds.Within(outNext, (nint)length + 15, outNext, outEnd);
            CopyMatch(outNext, distance, length);
            outNext += length;
        }

        bitsRef = bits;
        countRef = count;
        inNextRef = inNext;
        outNextRef = outNext;
        return result;
    }

    /// <summary>
    /// The symbols of a block one at a time, near the end of the input or of the output, with zlib-ng's
    /// checks in zlib-ng's order. The state is in locals, as in <see cref="FastLoop"/>.
    /// </summary>
    /// <returns><see cref="BlockEnded"/>, or the error that stopped it.</returns>
    private static int CarefulLoop(uint* lit, uint* dist, ref ulong bitsRef, ref int countRef, ref byte* inNextRef, byte* inEnd, byte* outStart, ref byte* outNextRef, byte* outEnd)
    {
        // Zeros above the buffer's bits.
        int count = countRef;
        ulong bits = bitsRef & ((1UL << count) - 1);
        byte* inNext = inNextRef;
        byte* outNext = outNextRef;
        int result;
        for (;;)
        {
            if (!Decode(lit, LiteralBits, ref bits, ref count, ref inNext, inEnd, out uint entry))
            {
                result = (int)ZlibError.Truncated;
                break;
            }

            int codeLength = (int)((entry >> 8) & 0xF);
            if ((int)entry < 0)
            {
                bits >>= codeLength;
                count -= codeLength;
                if (outNext == outEnd)
                {
                    result = (int)ZlibError.DestinationTooSmall;
                    break;
                }

                *outNext++ = (byte)(entry >> 16);
                continue;
            }

            if ((entry & ExceptionalFlag) != 0)
            {
                if ((entry & EndOfBlockFlag) != 0)
                {
                    bits >>= codeLength;
                    count -= codeLength;
                    result = BlockEnded;
                    break;
                }

                result = (int)ZlibError.InvalidLiteralLengthCode;
                break;
            }

            bits >>= codeLength;
            count -= codeLength;
            int extra = (byte)entry - codeLength;
            if (!Need(ref bits, ref count, ref inNext, inEnd, extra))
            {
                result = (int)ZlibError.Truncated;
                break;
            }

            nuint length = (entry >> 16) + (uint)LowBits(bits, extra);
            bits >>= extra;
            count -= extra;

            if (!Decode(dist, DistanceBits, ref bits, ref count, ref inNext, inEnd, out uint d))
            {
                result = (int)ZlibError.Truncated;
                break;
            }

            if ((d & ExceptionalFlag) != 0)
            {
                result = (int)ZlibError.InvalidDistanceCode;
                break;
            }

            codeLength = (int)((d >> 8) & 0xF);
            bits >>= codeLength;
            count -= codeLength;
            extra = (byte)d - codeLength;
            if (!Need(ref bits, ref count, ref inNext, inEnd, extra))
            {
                result = (int)ZlibError.Truncated;
                break;
            }

            nuint distance = (d >> 16) + (uint)LowBits(bits, extra);
            bits >>= extra;
            count -= extra;

            // zlib-ng checks for room before the distance: a full output stops it first.
            if (outNext == outEnd)
            {
                result = (int)ZlibError.DestinationTooSmall;
                break;
            }

            if (distance > (nuint)(outNext - outStart))
            {
                result = (int)ZlibError.InvalidDistanceTooFarBack;
                break;
            }

            if (length > (nuint)(outEnd - outNext))
            {
                result = (int)ZlibError.DestinationTooSmall;
                break;
            }

            byte* from = outNext - distance;
            byte* end = outNext + length;
            do
            {
                *outNext++ = *from++;
            }
            while (outNext < end);
        }

        bitsRef = bits;
        countRef = count;
        inNextRef = inNext;
        outNextRef = outNext;
        return result;
    }

    /// <summary>
    /// A stored block: LEN and NLEN at the next byte boundary, then LEN bytes. The whole bytes left in
    /// the buffer go back to the input first.
    /// </summary>
    private static ZlibError CopyStored(ref ulong bits, ref int count, ref byte* inNext, byte* inEnd, ref byte* outNext, byte* outEnd)
    {
        bits &= (1UL << count) - 1;
        int skip = count & 7;
        bits >>= skip;
        count -= skip;
        if (!Need(ref bits, ref count, ref inNext, inEnd, 32))
        {
            return ZlibError.Truncated;
        }

        uint length = (uint)bits & 0xFFFF;
        if (length != (((uint)(bits >> 16) & 0xFFFF) ^ 0xFFFF))
        {
            return ZlibError.InvalidStoredBlockLengths;
        }

        bits >>= 32;
        count -= 32;
        inNext -= count >> 3;
        bits = 0;
        count = 0;

        // zlib-ng copies what both sides allow, then stops: on a full output first (the room is
        // reported), or on the end of the input.
        nint have = (nint)(inEnd - inNext);
        nint room = (nint)(outEnd - outNext);
        if (length > have || length > room)
        {
            return room <= have ? ZlibError.DestinationTooSmall : ZlibError.Truncated;
        }

        Buffer.MemoryCopy(inNext, outNext, room, length);
        inNext += length;
        outNext += length;
        return ZlibError.None;
    }

    /// <summary>
    /// The header of a dynamic block: the code lengths of its codes, coded with a code of their own,
    /// and its two decode tables, with zlib-ng's checks in zlib-ng's order.
    /// </summary>
    private ZlibError ReadDynamicHeader(ref ulong bits, ref int count, ref byte* inNext, byte* inEnd, uint* literals, uint* distances)
    {
        bits &= (1UL << count) - 1;
        if (!Need(ref bits, ref count, ref inNext, inEnd, 14))
        {
            return ZlibError.Truncated;
        }

        int literalCount = (int)(bits & 0x1F) + 257;
        int distanceCount = (int)((bits >> 5) & 0x1F) + 1;
        int codeCount = (int)((bits >> 10) & 0xF) + 4;
        bits >>= 14;
        count -= 14;
        if (literalCount > 286 || distanceCount > 30)
        {
            return ZlibError.TooManyLengthOrDistanceSymbols;
        }

        byte* lengths = Pointer(_lengths);
        new Span<byte>(lengths, 19).Clear();
        ReadOnlySpan<byte> order = CodeLengthOrder;
        for (int i = 0; i < codeCount; i++)
        {
            if (!Need(ref bits, ref count, ref inNext, inEnd, 3))
            {
                return ZlibError.Truncated;
            }

            lengths[order[i]] = (byte)(bits & 7);
            bits >>= 3;
            count -= 3;
        }

        uint* codeTable = Pointer(_codeLengths);
        if (!Build(lengths, 19, Kind.CodeLengths, codeTable))
        {
            return ZlibError.InvalidCodeLengthsSet;
        }

        int total = literalCount + distanceCount;
        int have = 0;
        while (have < total)
        {
            uint entry;
            for (;;)
            {
                entry = codeTable[bits & ((1u << CodeLengthBits) - 1)];
                if ((int)(entry & 0xFF) <= count)
                {
                    break;
                }

                if (inNext == inEnd)
                {
                    return ZlibError.Truncated;
                }

                bits |= (ulong)*inNext++ << count;
                count += 8;
            }

            int codeLength = (int)(entry & 0xFF);
            uint value = entry >> 16;
            if (value < 16)
            {
                bits >>= codeLength;
                count -= codeLength;
                lengths[have++] = (byte)value;
                continue;
            }

            int extra = value == 16 ? 2 : value == 17 ? 3 : 7;
            if (!Need(ref bits, ref count, ref inNext, inEnd, codeLength + extra))
            {
                return ZlibError.Truncated;
            }

            bits >>= codeLength;
            count -= codeLength;
            byte repeated = 0;
            if (value == 16)
            {
                if (have == 0)
                {
                    return ZlibError.InvalidBitLengthRepeat;
                }

                repeated = lengths[have - 1];
            }

            int copy = (value == 16 ? 3 : value == 17 ? 3 : 11) + (int)LowBits(bits, extra);
            bits >>= extra;
            count -= extra;
            if (have + copy > total)
            {
                return ZlibError.InvalidBitLengthRepeat;
            }

            new Span<byte>(lengths + have, copy).Fill(repeated);
            have += copy;
        }

        if (lengths[256] == 0)
        {
            return ZlibError.MissingEndOfBlock;
        }

        if (!Build(lengths, literalCount, Kind.LiteralLengths, literals))
        {
            return ZlibError.InvalidLiteralLengthsSet;
        }

        if (!Build(lengths + literalCount, distanceCount, Kind.Distances, distances))
        {
            return ZlibError.InvalidDistancesSet;
        }

        return ZlibError.None;
    }

    /// <summary>
    /// Finds the entry of the next code, pulling one byte at a time until the buffer holds all of the
    /// code's bits, as zlib-ng does: false when the input ends first. The root bits of a code longer than
    /// the root are consumed; the code's own bits, and its extra bits, are left to the caller.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Decode(uint* table, int rootBits, ref ulong bits, ref int count, ref byte* inNext, byte* inEnd, out uint entry)
    {
        uint rootMask = (1u << rootBits) - 1;
        for (;;)
        {
            uint e = table[bits & rootMask];
            if ((e & (ExceptionalFlag | SubtableFlag)) == (ExceptionalFlag | SubtableFlag))
            {
                uint sub = table[(e >> 16) + ((uint)(bits >> rootBits) & ((1u << (int)((e >> 8) & 0xF)) - 1))];
                if (rootBits + (int)((sub >> 8) & 0xF) <= count)
                {
                    bits >>= rootBits;
                    count -= rootBits;
                    entry = sub;
                    return true;
                }
            }
            else if ((int)((e >> 8) & 0xF) <= count)
            {
                entry = e;
                return true;
            }

            if (inNext == inEnd)
            {
                entry = 0;
                return false;
            }

            bits |= (ulong)*inNext++ << count;
            count += 8;
        }
    }

    /// <summary>Pulls bytes until the buffer holds <paramref name="needed"/> bits: false when the input ends first.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Need(ref ulong bits, ref int count, ref byte* inNext, byte* inEnd, int needed)
    {
        while (count < needed)
        {
            if (inNext == inEnd)
            {
                return false;
            }

            bits |= (ulong)*inNext++ << count;
            count += 8;
        }

        return true;
    }

    /// <summary>The low <paramref name="count"/> bits of <paramref name="bits"/>, <paramref name="count"/> below 64.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong LowBits(ulong bits, int count) =>
        Bmi2.X64.IsSupported ? Bmi2.X64.ZeroHighBits(bits, (ulong)count) : bits & ((1UL << count) - 1);

    /// <summary>
    /// Copies a match of <paramref name="length"/> bytes from <paramref name="distance"/> bytes back,
    /// in steps that may write up to 15 bytes past its end. A step reads only bytes written before it:
    /// 16-byte steps from 16 bytes back or more, 8-byte ones from 8 back or more, the byte repeated for
    /// a distance of 1, and one byte at a time below 8.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyMatch(byte* dst, nuint distance, uint length)
    {
        byte* src = dst - distance;
        byte* end = dst + length;
        if (distance >= 16)
        {
            do
            {
                Vector128.Store(Vector128.Load(src), dst);
                src += 16;
                dst += 16;
            }
            while (dst < end);
        }
        else if (distance == 1)
        {
            Vector128<byte> run = Vector128.Create(*src);
            do
            {
                Vector128.Store(run, dst);
                dst += 16;
            }
            while (dst < end);
        }
        else if (distance >= 8)
        {
            do
            {
                Unsafe.WriteUnaligned(dst, Unsafe.ReadUnaligned<ulong>(src));
                src += 8;
                dst += 8;
            }
            while (dst < end);
        }
        else
        {
            do
            {
                *dst++ = *src++;
            }
            while (dst < end);
        }
    }
}
