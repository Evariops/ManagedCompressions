using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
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
/// enough for three literals or one length and distance), and copies matches in steps of up to 32
/// bytes that may write past their end, into the margin. Within it every bit is a bit of the input and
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
    /// <summary>
    /// The refill before the loop and the two of an iteration, each of which reads 8 bytes and moves
    /// at most 7: 22 bytes.
    /// </summary>
    internal const int FastInputMargin = 32;

    /// <summary>
    /// Three literals, or two and a match of 258 bytes, whose copy writes up to 31 bytes past its end.
    /// </summary>
    internal const int FastOutputMargin = 3 + 258 + 32;

    private const uint LiteralMask = (1u << LiteralBits) - 1;
    private const uint DistanceMask = (1u << DistanceBits) - 1;


    /// <summary>What <see cref="FastLoop"/> returns when less than its margins remain: the careful loop goes on.</summary>
    internal const int MarginReached = -1;

    /// <summary>What the loops return at the end of the block; otherwise they return a <see cref="ZlibError"/>.</summary>
    internal const int BlockEnded = -2;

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

            int result = FastLoop(lit, dist, ref bits, ref count, ref inNext, inEnd, outStart, ref outNext, outEnd, default(NoHistory));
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
    /// <remarks>
    /// <para>
    /// As libdeflate's fast loop: the entry of the next code is looked up before the bits of the one
    /// before are put to use, a length's and a distance's extra bits are taken from the buffer as it
    /// was before their entry was consumed, and the entry after a match is looked up, and the buffer
    /// refilled, before the match is copied, so that the copy overlaps the next lookup. After a refill
    /// the buffer holds 64 bits of the input, one more at least than <c>count</c>: a lookup may reach
    /// one bit past the ones the code consumes. The budget, from the 56 bits of a refill: two literals
    /// (22 bits) and a length (20, with a subtable and extra bits) leave 14, enough to look up a
    /// distance's entry (8); the distance (up to 28 bits, 21 without a subtable) is consumed after
    /// another refill unless the buffer holds enough for it and the next code's lookup (11).
    /// </para>
    /// <para>
    /// A match may reach before <paramref name="outStart"/> into <paramref name="history"/>, the output
    /// of the calls before, when the history has it: a streaming decoder's window. The one-shot decoder
    /// has none (<see cref="NoHistory"/>), and the code for it is compiled away.
    /// </para>
    /// </remarks>
    /// <returns><see cref="BlockEnded"/>, <see cref="MarginReached"/>, or the error that stopped it.</returns>
    internal static int FastLoop<THistory>(uint* lit, uint* dist, ref ulong bitsRef, ref int countRef, ref byte* inNextRef, byte* inEnd, byte* outStart, ref byte* outNextRef, byte* outEnd, THistory history)
        where THistory : struct, IHistory
    {
        byte* inNext = inNextRef;
        byte* outNext = outNextRef;
        if (inEnd - inNext < FastInputMargin || outEnd - outNext < FastOutputMargin)
        {
            return MarginReached;
        }

        ulong bits = bitsRef;
        int count = countRef;
        byte* inStart = inNext;
        byte* inLimit = inEnd - FastInputMargin;
        byte* outLimit = outEnd - FastOutputMargin;
        int result = MarginReached;

        Bounds.Within(inNext, 8, inStart, inEnd);
        bits |= Unsafe.ReadUnaligned<ulong>(inNext) << count;
        inNext += (63 - count) >> 3;
        count |= 56;
        uint entry = lit[bits & LiteralMask];
        do
        {
            ulong saved = bits;
            bits >>= (byte)entry;
            count -= (byte)entry;
            if ((int)entry < 0)
            {
                uint literal = entry >> 16;
                entry = lit[bits & LiteralMask];
                saved = bits;
                bits >>= (byte)entry;
                count -= (byte)entry;
                *outNext++ = (byte)literal;
                if ((int)entry < 0)
                {
                    literal = entry >> 16;
                    entry = lit[bits & LiteralMask];
                    saved = bits;
                    bits >>= (byte)entry;
                    count -= (byte)entry;
                    *outNext++ = (byte)literal;
                    if ((int)entry < 0)
                    {
                        literal = entry >> 16;
                        entry = lit[bits & LiteralMask];
                        Bounds.Within(inNext, 8, inStart, inEnd);
                        bits |= Unsafe.ReadUnaligned<ulong>(inNext) << count;
                        inNext += (63 - count) >> 3;
                        count |= 56;
                        *outNext++ = (byte)literal;
                        continue;
                    }
                }
            }

            if ((entry & ExceptionalFlag) != 0)
            {
                // The root bits of a code longer than the root are consumed: its subtable's entry follows.
                if ((entry & SubtableFlag) == 0)
                {
                    result = (entry & EndOfBlockFlag) != 0 ? BlockEnded : (int)ZlibError.InvalidLiteralLengthCode;
                    break;
                }

                entry = lit[(entry >> 16) + ((uint)bits & ((1u << (int)((entry >> 8) & 0xF)) - 1))];
                saved = bits;
                bits >>= (byte)entry;
                count -= (byte)entry;
                if ((int)entry < 0)
                {
                    uint literal = entry >> 16;
                    entry = lit[bits & LiteralMask];
                    Bounds.Within(inNext, 8, inStart, inEnd);
                    bits |= Unsafe.ReadUnaligned<ulong>(inNext) << count;
                    inNext += (63 - count) >> 3;
                    count |= 56;
                    *outNext++ = (byte)literal;
                    continue;
                }

                if ((entry & ExceptionalFlag) != 0)
                {
                    result = (entry & EndOfBlockFlag) != 0 ? BlockEnded : (int)ZlibError.InvalidLiteralLengthCode;
                    break;
                }
            }

            uint length = (entry >> 16) + (uint)(LowBits(saved, (byte)entry) >> (int)((entry >> 8) & 0xF));

            // A distance takes up to 15 bits of code and 13 extra, after which the next code's entry
            // is looked up: refill when the buffer may hold less.
            uint d = dist[bits & DistanceMask];
            if ((d & ExceptionalFlag) != 0)
            {
                if (count < 28 + LiteralBits - 1)
                {
                    Bounds.Within(inNext, 8, inStart, inEnd);
                    bits |= Unsafe.ReadUnaligned<ulong>(inNext) << count;
                    inNext += (63 - count) >> 3;
                    count |= 56;
                }

                // An invalid code's bits are consumed before it is refused, as zlib-ng does: the streaming
                // decoder reports the input taken.
                if ((d & SubtableFlag) == 0)
                {
                    bits >>= (byte)d;
                    count -= (byte)d;
                    result = (int)ZlibError.InvalidDistanceCode;
                    break;
                }

                bits >>= DistanceBits;
                count -= DistanceBits;
                d = dist[(d >> 16) + ((uint)bits & ((1u << (int)((d >> 8) & 0xF)) - 1))];
                if ((d & ExceptionalFlag) != 0)
                {
                    bits >>= (byte)d;
                    count -= (byte)d;
                    result = (int)ZlibError.InvalidDistanceCode;
                    break;
                }
            }
            else if (count < DistanceBits + 13 + LiteralBits - 1)
            {
                Bounds.Within(inNext, 8, inStart, inEnd);
                bits |= Unsafe.ReadUnaligned<ulong>(inNext) << count;
                inNext += (63 - count) >> 3;
                count |= 56;
            }

            saved = bits;
            bits >>= (byte)d;
            count -= (byte)d;
            nuint distance = (d >> 16) + (uint)(LowBits(saved, (byte)d) >> (int)((d >> 8) & 0xF));
            nuint produced = (nuint)(outNext - outStart);
            if (distance > produced && (!THistory.Enabled || distance - produced > history.Available))
            {
                result = (int)ZlibError.InvalidDistanceTooFarBack;
                break;
            }

            byte* to = outNext;
            outNext += length;
            entry = lit[bits & LiteralMask];
            Bounds.Within(inNext, 8, inStart, inEnd);
            bits |= Unsafe.ReadUnaligned<ulong>(inNext) << count;
            inNext += (63 - count) >> 3;
            count |= 56;

            Bounds.Within(to, (nint)length + 31, to, outEnd);
            if (THistory.Enabled && distance > produced)
            {
                history.Copy(to, distance - produced, distance, length);
                continue;
            }

            CopyMatch(to, distance, outNext);
        }
        while (inNext < inLimit && outNext < outLimit);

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
            // A code and its extra bits take up to 14 bits. Far from the end of the input, one 8-byte
            // load refills the buffer, the bits above count the input's next ones, which a byte pulled
            // below writes again unchanged; near it, the bytes come one at a time, as zlib-ng pulls them.
            if (count < 14 && inEnd - inNext >= 8)
            {
                bits |= Unsafe.ReadUnaligned<ulong>(inNext) << count;
                inNext += (63 - count) >> 3;
                count |= 56;
            }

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
    internal static bool Decode(uint* table, int rootBits, ref ulong bits, ref int count, ref byte* inNext, byte* inEnd, out uint entry)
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
    internal static bool Need(ref ulong bits, ref int count, ref byte* inNext, byte* inEnd, int needed)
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
    internal static ulong LowBits(ulong bits, int count) =>
        Bmi2.X64.IsSupported ? Bmi2.X64.ZeroHighBits(bits, (ulong)count) : bits & ((1UL << count) - 1);

    /// <summary>
    /// Copies a match from <paramref name="distance"/> bytes back up to <paramref name="end"/>, in steps
    /// that may write up to 31 bytes past it. A step reads only bytes written before it: 32-byte steps
    /// from 32 bytes back or more, 16-byte ones from 16 back, 8-byte ones from 8 back. Below 8, the
    /// distance's bytes repeated into a 16-byte pattern, as zlib-ng's <c>chunkmemset</c> does, stored
    /// again every multiple of the distance; without a byte shuffle, 8-byte steps that each move by the
    /// distance, as libdeflate does.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void CopyMatch(byte* dst, nuint distance, byte* end)
    {
        byte* src = dst - distance;
        if (distance >= 16)
        {
            if (distance >= 32 && Vector256.IsHardwareAccelerated)
            {
                do
                {
                    Vector256.Store(Vector256.Load(src), dst);
                    src += 32;
                    dst += 32;
                }
                while (dst < end);
                return;
            }

            do
            {
                Vector128.Store(Vector128.Load(src), dst);
                src += 16;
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
        else if (Ssse3.IsSupported || AdvSimd.Arm64.IsSupported)
        {
            // The load reaches past the distance's bytes, into bytes not yet written; the indices,
            // all below the distance, leave those out.
            Vector128<byte> indices = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(PatternIndices), distance * 16);
            Vector128<byte> pattern = Ssse3.IsSupported
                ? Ssse3.Shuffle(Vector128.Load(src), indices)
                : AdvSimd.Arm64.VectorTableLookup(Vector128.Load(src), indices);
            nuint step = PatternSteps[(int)distance];
            do
            {
                Vector128.Store(pattern, dst);
                dst += step;
            }
            while (dst < end);
        }
        else
        {
            do
            {
                Unsafe.WriteUnaligned(dst, Unsafe.ReadUnaligned<ulong>(src));
                src += distance;
                dst += distance;
            }
            while (dst < end);
        }
    }

    /// <summary>For each distance below 8, the index of each of 16 bytes into the distance's bytes: <c>i % distance</c>.</summary>
    private static ReadOnlySpan<byte> PatternIndices =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1,
        0, 1, 2, 0, 1, 2, 0, 1, 2, 0, 1, 2, 0, 1, 2, 0,
        0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3,
        0, 1, 2, 3, 4, 0, 1, 2, 3, 4, 0, 1, 2, 3, 4, 0,
        0, 1, 2, 3, 4, 5, 0, 1, 2, 3, 4, 5, 0, 1, 2, 3,
        0, 1, 2, 3, 4, 5, 6, 0, 1, 2, 3, 4, 5, 6, 0, 1,
    ];

    /// <summary>For each distance below 8, how far a pattern of 16 bytes moves: the largest multiple of the distance up to 16.</summary>
    private static ReadOnlySpan<byte> PatternSteps => [0, 16, 16, 15, 16, 15, 12, 14];
}
