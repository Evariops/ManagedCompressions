using System;
using System.Runtime.CompilerServices;
using static ManagedCompressions.Lz4.Internal.Lz4Common;

namespace ManagedCompressions.Lz4.Internal;

internal sealed unsafe partial class Lz4HighEncoder
{
    /// <summary>What the search of level 2 does not touch, in the frame, where the JIT keeps it out of the loop's registers.</summary>
    private struct MidCold
    {
        public byte* Anchor;
        public byte* Op;
        public byte* End;
        public byte* OutputEnd;

        /// <summary>The first byte a match may reach back to.</summary>
        public byte* Low;
    }

    /// <summary>Its address given away: the values stay in memory.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Expose(MidCold* cold)
    {
    }

    /// <summary>
    /// Level 2 without a dictionary, <see cref="CompressMid{TLimit, TExt}"/>'s blocks: positions counted from
    /// <paramref name="base"/>, those of the block and of the history right before it from <paramref name="lowest"/> on.
    /// </summary>
    /// <remarks>
    /// A search is only that of a match of four bytes, whose length waits for its end; both hashes come from
    /// one read, and both entries are read at once. A candidate's bytes are compared before its distance:
    /// they seldom match, while the distance is a branch nothing foretells.
    /// </remarks>
    private static int CompressMidAlone<TLimit>(uint* hash4Table, byte* @base, uint lowest, byte* src, int srcSize, byte* dst, int maxOutputSize)
        where TLimit : struct, ILimit
    {
        MidCold coldLocal = default;
        MidCold* cold = &coldLocal;
        Expose(cold);
        cold->Anchor = src;
        cold->Op = dst;
        cold->End = src + srcSize;
        cold->OutputEnd = dst + maxOutputSize;
        cold->Low = @base + lowest;
        uint* hash8Table = hash4Table + MidHashTableSize;
        byte* ip = src;
        byte* mflimit = src + srcSize - MatchFindLimit;
        if (srcSize < MinLength)
        {
            goto LastLiteralsLabel;
        }

        while (ip <= mflimit)
        {
            byte* match;
            uint index;
            {
                byte* anchor = cold->Anchor;
                while (true)
                {
                    // The long match first, then the short one, whose entry is left as it was after a long one.
                    ulong bytes = Read64(ip);
                    nuint h8 = (nuint)((bytes * unchecked(58295818150454627UL << 8)) >> (64 - MidHashLog));
                    index = (uint)(ip - @base);
                    nuint h4 = (nuint)((bytes * (2654435761UL << 32)) >> (64 - MidHashLog));
                    uint near = hash4Table[h4];
                    uint position = hash8Table[h8];
                    hash8Table[h8] = index;
                    if (position >= lowest)
                    {
                        match = @base + position;
                        AssertCandidate(match, cold->Low, ip, cold->End);
                        if (Read32(match) == (uint)bytes && index - position <= MaxDistance)
                        {
                            break;
                        }
                    }

                    position = near;
                    hash4Table[h4] = index;
                    if (position >= lowest)
                    {
                        match = @base + position;
                        AssertCandidate(match, cold->Low, ip, cold->End);
                        if (Read32(match) == (uint)bytes && index - position <= MaxDistance)
                        {
                            break;
                        }
                    }

                    // No match: faster over incompressible data.
                    ip += 1 + ((ip - anchor) >> 9);
                    if (ip > mflimit)
                    {
                        goto LastLiteralsLabel;
                    }
                }
            }

            byte* matchlimit = cold->End - LastLiterals;
            uint matchLength = Count(ip, match, matchlimit);

            // A short match: one look at ip + 1 for a longer one, other than ip itself.
            if (matchLength < 8 && ip < mflimit)
            {
                nuint h8 = MidHash8(ip + 1);
                uint position = hash8Table[h8];
                if (position >= lowest && index + 1 - position <= MaxDistance && position != index)
                {
                    AssertCandidate(@base + position, cold->Low, ip + 1, cold->End);
                    uint longer = Count(ip + 1, @base + position, matchlimit);
                    if (longer > matchLength)
                    {
                        hash8Table[h8] = index + 1;
                        ip++;
                        match = @base + position;
                        matchLength = longer;
                    }
                }
            }

            // Catch back, then the tables filled with the beginning of the match, and with its end.
            {
                byte* anchor = cold->Anchor;
                byte* low = cold->Low;
                while (ip > anchor && match > low && ip[-1] == match[-1])
                {
                    ip--;
                    match--;
                    matchLength++;
                }

                uint start = (uint)(ip - @base);
                hash8Table[MidHash8(ip + 1)] = start + 1;
                hash8Table[MidHash8(ip + 2)] = start + 2;
                hash4Table[MidHash4(ip + 1)] = start + 1;
                byte* op = cold->Op;
                int offset = (int)(ip - match);
                if (!EncodeSequence<TLimit>(ref ip, ref op, ref anchor, (int)matchLength, offset, cold->OutputEnd))
                {
                    return 0;
                }

                cold->Op = op;
                cold->Anchor = anchor;
            }

            if (ip - 2 < cold->End - 8)
            {
                uint end = (uint)(ip - @base);
                if (ip - cold->Low > 5)
                {
                    hash8Table[MidHash8(ip - 5)] = end - 5;
                }

                hash8Table[MidHash8(ip - 3)] = end - 3;
                hash8Table[MidHash8(ip - 2)] = end - 2;
                hash4Table[MidHash4(ip - 2)] = end - 2;
                hash4Table[MidHash4(ip - 1)] = end - 1;
            }
        }

    LastLiteralsLabel:
        return EncodeLastLiterals<TLimit>(cold->Op, cold->OutputEnd, cold->Anchor, cold->End, dst);
    }
}
