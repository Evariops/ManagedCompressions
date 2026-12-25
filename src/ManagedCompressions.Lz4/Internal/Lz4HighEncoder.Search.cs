using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using ManagedCompressions.Internal;
using static ManagedCompressions.Lz4.Internal.Lz4Common;

namespace ManagedCompressions.Lz4.Internal;

/// <summary>
/// The hash chains made ahead of the search, and the search of a block without a dictionary, which most
/// blocks are: the candidates lz4 looks at, in its order, as many of them, so that the output is the same.
/// </summary>
internal sealed unsafe partial class Lz4HighEncoder
{
    /// <summary>The positions linked at a time, ahead of the one searched: their links stay in the first-level cache until then.</summary>
    private const int LinkedAhead = 2048;

    /// <summary>
    /// Links the positions up to <paramref name="ipIndex"/>, included, and some after, as far as the block
    /// has four bytes to hash. A link depends on the positions before it only: lz4 makes those up to a
    /// position when it searches there, a few at a time, in a loop whose end is mispredicted. Many in a row
    /// overlap in the processor, and the search finds its first candidate with neither a hash nor a table.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void LinkAhead(uint ipIndex)
    {
        uint hashed = (uint)(_end - _prefixStart) + _prefixIndex - (MinMatch - 1);
        Insert(_prefixStart + (Math.Min(ipIndex + LinkedAhead, hashed) - _prefixIndex));
    }

    /// <summary>
    /// The first position from <paramref name="ip"/> on with a position of the same hash before it in the
    /// block, near enough for a match; past <paramref name="mflimit"/> when there is none. In a small block,
    /// or one that hardly compresses, most have none: their links show it sixteen at a time.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte* NextCandidate(byte* ip, byte* mflimit)
    {
        ushort* links = _chainTable;
        byte* start = _prefixStart;
        for (; ip <= mflimit; ip++)
        {
            nint before = (nint)(ip - start);
            uint index = (uint)before + _prefixIndex;
            if (index >= _nextToUpdate)
            {
                LinkAhead(index);
            }

            if (links[index & ChainMask] <= before)
            {
                break;
            }

            // The links of the sixteen positions after, while they are made and in a row in the table, each
            // against the positions its own has before it.
            uint next = (index + 1) & ChainMask;
            if (Vector256.IsHardwareAccelerated && index + 17 <= _nextToUpdate && next <= ChainTableSize - 16 && before < MaxDistance - 17)
            {
                Vector256<ushort> positions = Vector256.Create((ushort)(before + 1)) + Vector256<ushort>.Indices;
                uint candidates = Vector256.LessThanOrEqual(Vector256.Load(links + next), positions).ExtractMostSignificantBits();
                ip += Math.Min(BitOperations.TrailingZeroCount(candidates), 16);
            }
        }

        return ip;
    }

    /// <summary>Whether four bytes are one, repeated: the pattern lz4 analyzes, rather than follow a chain a position at a time.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsOneByte(uint pattern) => pattern == (byte)pattern * 0x01010101u;

    /// <summary>
    /// Whether the run of a byte that <see cref="IsOneByte"/> found at <paramref name="ip"/> is of
    /// <see cref="LongRun"/> bytes at least, up to <paramref name="iHighLimit"/>. On a shorter one, levels 9
    /// and 10 follow the chain, as on any other position.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsLongRun(byte* ip, byte* iHighLimit)
    {
        if (iHighLimit - ip < LongRun)
        {
            return false;
        }

        ulong run = (byte)Read32(ip) * 0x0101010101010101UL;
        return ((Read64(ip) ^ run) | (Read64(ip + 8) ^ run) | (Read64(ip + 16) ^ run)) == 0;
    }

    /// <summary>
    /// <see cref="InsertAndGetWiderMatch"/> of levels 3 to 9. Without a dictionary nor a pattern to analyze,
    /// a method of its own does it, whose loop has the registers to itself.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Match Search<TPattern, TExt>(byte* ip, byte* iLowLimit, byte* iHighLimit, int longest, int attempts)
        where TPattern : struct, IFlag
        where TExt : struct, IFlag
    {
        if (TExt.On || _usingDictCtx || (TPattern.On && IsOneByte(Read32(ip)) && IsLongRun(ip, iHighLimit)))
        {
            return SearchAll<TPattern, TExt>(ip, iLowLimit, iHighLimit, longest, attempts);
        }

        return ip == iLowLimit
            ? SearchFrom<No>(ip, iHighLimit, attempts)
            : SearchAround(ip, iLowLimit, iHighLimit, longest, attempts);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Match SearchAll<TPattern, TExt>(byte* ip, byte* iLowLimit, byte* iHighLimit, int longest, int attempts)
        where TPattern : struct, IFlag
        where TExt : struct, IFlag => InsertAndGetWiderMatch<TPattern, No, No, TExt>(ip, iLowLimit, iHighLimit, longest, attempts);

    /// <summary>
    /// The longest match that starts at <paramref name="ip"/>, of four bytes at least. With
    /// <typeparamref name="TSwap"/>, the optimal parser's chain swap: past a longer match, the search
    /// follows the chain of whichever of its positions reaches furthest back.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private Match SearchFrom<TSwap>(byte* ip, byte* iHighLimit, int attempts)
        where TSwap : struct, IFlag
    {
        byte* start = _prefixStart;
        uint index = (uint)(ip - start) + _prefixIndex;
        if (index >= _nextToUpdate)
        {
            LinkAhead(index);
        }

        ushort* links = _chainTable;
        int longest = MinMatch - 1;
        int offset = 0;
        int maxLength = (int)(iHighLimit - ip);

        // The candidates are the positions of the chain, moved back by shift, from lowest on. Past the
        // farthest a match reaches, a link says the farthest: a position there has not the same four bytes,
        // or it would have the same hash.
        uint shift = 0;
        uint lowest = index - (uint)Math.Min(ip - start, MaxDistance);
        uint position = index - links[index & ChainMask];

        // The four bytes a longer match ends with, at first the first four, and where they are from a candidate.
        uint bytes = Read32(ip);
        byte* tails = ip - index;
        while (position >= lowest)
        {
            if (Read32(tails + position) == bytes)
            {
                uint candidate = position - shift;
                byte* match = ip - (index - candidate);
                AssertCandidate(match, start, ip, iHighLimit + LastLiterals);
                int length = (int)CountInline(ip, match, iHighLimit);
                if (length > longest)
                {
                    longest = length;
                    offset = (int)(index - candidate);
                    if (length >= maxLength)
                    {
                        break;
                    }

                    tails = ip - index - shift + length - 3;
                    bytes = Read32(ip + length - 3);
                    if (TSwap.On && length <= offset)
                    {
                        const int KTrigger = 4;
                        uint furthest = 1;
                        uint chosen = 0;
                        uint end = (uint)(length - MinMatch + 1);
                        uint step = 1;
                        uint accel = 1 << KTrigger;
                        for (uint pos = 0; pos < end; pos += step)
                        {
                            uint link = links[(candidate + pos) & ChainMask];
                            step = accel++ >> KTrigger;
                            if (link > furthest)
                            {
                                furthest = link;
                                chosen = pos;
                                accel = 1 << KTrigger;
                            }
                        }

                        if (furthest > 1)
                        {
                            position = candidate + chosen;
                            lowest = lowest - shift + chosen;
                            tails = ip - index - chosen + length - 3;
                            shift = chosen;
                        }
                    }
                }
            }

            if (--attempts == 0)
            {
                break;
            }

            position -= links[position & ChainMask];
        }

        // Field by field: a constructor may stay a call.
        Match result;
        result.Length = longest;
        result.Offset = offset;
        result.Back = 0;
        return result;
    }

    /// <summary>
    /// The longest match around <paramref name="ip"/>, which may start up to <paramref name="iLowLimit"/>
    /// before it, longer than <paramref name="longest"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private Match SearchAround(byte* ip, byte* iLowLimit, byte* iHighLimit, int longest, int attempts)
    {
        byte* start = _prefixStart;
        uint index = (uint)(ip - start) + _prefixIndex;
        if (index >= _nextToUpdate)
        {
            LinkAhead(index);
        }

        ushort* links = _chainTable;
        int offset = 0;
        int back = 0;
        int lookBack = (int)(ip - iLowLimit);
        int maxLength = (int)(iHighLimit - iLowLimit);
        uint lowest = longest < maxLength ? index - (uint)Math.Min(ip - start, MaxDistance) : uint.MaxValue;
        uint position = index - links[index & ChainMask];

        // The four bytes a longer match ends with, wherever it starts, but no earlier than ip.
        byte* candidates = ip - index;
        nint tail = Math.Max(0, longest - lookBack - 3);
        uint bytes = Read32(ip + tail);
        while (position >= lowest)
        {
            if (Read32(candidates + tail + position) == bytes)
            {
                byte* match = candidates + position;
                AssertCandidate(match, start, ip, iHighLimit + LastLiterals);
                int length = (int)CountInline(ip, match, iHighLimit);
                if (length >= MinMatch)
                {
                    int before = CountBack(ip, match, iLowLimit, start);
                    length -= before;
                    if (length > longest)
                    {
                        longest = length;
                        offset = (int)(index - position);
                        back = before;
                        if (length >= maxLength)
                        {
                            break;
                        }

                        tail = Math.Max(0, longest - lookBack - 3);
                        bytes = Read32(ip + tail);
                    }
                }
            }

            if (--attempts == 0)
            {
                break;
            }

            position -= links[position & ChainMask];
        }

        Match result;
        result.Length = longest;
        result.Offset = offset;
        result.Back = back;
        return result;
    }
}
