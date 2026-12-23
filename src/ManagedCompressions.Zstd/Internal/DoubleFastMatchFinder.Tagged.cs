using System.Runtime.CompilerServices;
using static ManagedCompressions.Zstd.Internal.MatchFinder;

namespace ManagedCompressions.Zstd.Internal;

internal static unsafe partial class DoubleFastMatchFinder
{
    /// <summary>The position <paramref name="index"/> into the long table, <paramref name="shift"/> being 64 less its log.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InsertLong<TTags>(uint* table, int shift, ulong bytes, uint index)
        where TTags : IEntryTags
    {
        ulong product = bytes * Hash8.Multiplier;
        table[product >> shift] = index + TTags.Long(product);
    }

    /// <summary>The position <paramref name="index"/> into the short table.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InsertShort<THash, TTags>(uint* table, int hashLog, ulong bytes, uint index)
        where THash : IMatchHash
        where TTags : IEntryTags =>
        table[THash.Hash(bytes, hashLog)] = index + TTags.Short((uint)bytes);

    /// <summary><see cref="CompressBlock{THash, TFilter}"/> over tables of tagged entries (<see cref="EntryTags"/>), on x64.</summary>
    /// <remarks>
    /// The loop holds few enough values for x64's registers, and few enough shifts, which only two of
    /// its ports take: the tags are masked in place, the four bytes at ip + 1 read again rather than
    /// shifted out of the eight at ip, and one limit stands for the end and for where the step grows.
    /// </remarks>
    private static nuint CompressBlockTagged<THash>(ref MatchState state, SequenceStore store, uint* rep, byte* source, nuint size)
        where THash : IMatchHash
    {
        uint* hashLong = state.HashTable;
        int shiftLong = 64 - state.Parameters.HashLog;
        uint* hashSmall = state.ChainTable;
        int hashLogSmall = state.Parameters.ChainLog;
        byte* @base = state.Base;
        byte* istart = source;
        uint endIndex = (uint)(istart - @base + (nint)size);
        nuint prefixLowestIndex = state.LowestPrefixIndex(endIndex);
        byte* ilimit = istart + size - HashReadSize;
        byte* windowStart = @base + prefixLowestIndex;

        Cold cold = default;
        Expose(&cold);
        cold.Anchor = istart;
        cold.End = istart + size;
        cold.Lit = store.Literals;
        cold.Sequence = store.Sequences;
        cold.Counts = store.Counts;

        nuint offset1 = rep[0];
        cold.Offset2 = rep[1];

        nuint matchLength;

        // How many positions to search before the step grows, and where it grows next.
        const nuint StepIncrement = 1 << SearchStrength;
        byte* nextStep;
        nuint step;

        // Below it, the position after ip is searched next, the step as it is.
        byte* limit;

        // A long hash, its tag, and the entry it finds.
        nuint hashLong0;
        nuint hashLong1;
        uint tagLong0;
        uint tagLong1;
        uint found0;
        byte* match;

        byte* ip = istart;
        ip += ip == @base + prefixLowestIndex ? 1 : 0;
        {
            uint start = (uint)(ip - @base);
            uint windowLow = state.LowestPrefixIndex(start);
            uint maxRep = start - windowLow;
            if (cold.Offset2 > maxRep)
            {
                cold.Saved2 = cold.Offset2;
                cold.Offset2 = 0;
            }

            if (offset1 > maxRep)
            {
                cold.Saved1 = (uint)offset1;
                offset1 = 0;
            }
        }

    // ---- one round per sequence stored
    Start:
        step = 1;
        nextStep = ip + StepIncrement;
        if (ip + step > ilimit)
        {
            goto Cleanup;
        }

        limit = nextStep < ilimit ? nextStep : ilimit;

        // The eight bytes at ip, read once for its two hashes and its two compares.
        ulong ipBytes = Read64(ip);
        hashLong0 = (nuint)(ipBytes * Hash8.Multiplier);
        tagLong0 = EntryTags.Long(hashLong0);
        hashLong0 >>= shiftLong;
        found0 = hashLong[hashLong0];

        // ---- one round per position searched
        while (true)
        {
            nuint hashShort0 = THash.Hash(ipBytes, hashLogSmall);
            uint distanceLong = (uint)(ip - @base);
            uint distanceShort = distanceLong + EntryTags.Short((uint)ipBytes);
            distanceLong += tagLong0;
            uint foundShort = hashSmall[hashShort0];
            hashLong[hashLong0] = distanceLong;
            hashSmall[hashShort0] = distanceShort;

            // The tags' difference is above the distance: within the window only when they are the same.
            distanceLong -= found0;
            distanceShort -= foundShort;

            // The repeat offset at ip + 1. It is 0 (invalid) only before the block's first match,
            // when the candidate is ip itself: compared with ip, it is not a test the JIT hoists and
            // keeps in a register.
            byte* repeat = ip - offset1;
            if (Read32(repeat + 1) == Read32(ip + 1) && repeat != ip)
            {
                cold.Current = (uint)(ip - @base);
                matchLength = Count(ip + 1 + 4, repeat + 1 + 4, cold.End) + 4;
                ip++;
                byte* anchor = cold.Anchor;
                byte* lit = cold.Lit;
                SequenceRecord* sequence = cold.Sequence;
                SequenceStore.Store(ref lit, ref sequence, cold.Counts, (nuint)(ip - anchor), anchor, cold.End, RepeatCode1, matchLength);
                cold.Lit = lit;
                cold.Sequence = sequence;
                goto MatchStored;
            }

            ulong ip1Bytes = Read64(ip + step);
            hashLong1 = (nuint)(ip1Bytes * Hash8.Multiplier);
            tagLong1 = EntryTags.Long(hashLong1);
            hashLong1 >>= shiftLong;

            // A long match at ip.
            if (distanceLong <= (uint)(ip - windowStart))
            {
                match = ip - distanceLong;
                if (Read64(match) == ipBytes)
                {
                    cold.Current = (uint)(ip - @base);
                    matchLength = Count(ip + 8, match + 8, cold.End) + 8;
                    goto ExtendBackward;
                }
            }

            found0 = hashLong[hashLong1];

            // A short match at ip.
            if (distanceShort <= (uint)(ip - windowStart))
            {
                match = ip - distanceShort;
                if (Read32(match) == (uint)ipBytes)
                {
                    cold.Current = (uint)(ip - @base);
                    goto SearchNextLong;
                }
            }

            ip += step;
            ipBytes = ip1Bytes;
            hashLong0 = hashLong1;
            tagLong0 = tagLong1;
            if (ip >= limit)
            {
                if (ip >= nextStep)
                {
                    step++;
                    nextStep += StepIncrement;
                }

                if (ip + step > ilimit)
                {
                    break;
                }

                limit = nextStep < ilimit - step + 1 ? nextStep : ilimit - step + 1;
            }
        }

    Cleanup:
        {
            uint offsetSaved1 = cold.Saved1;
            uint offsetSaved2 = offsetSaved1 != 0 && offset1 != 0 ? offsetSaved1 : cold.Saved2;
            rep[0] = offset1 != 0 ? (uint)offset1 : offsetSaved1;
            rep[1] = cold.Offset2 != 0 ? cold.Offset2 : offsetSaved2;
            store.Literals = cold.Lit;
            store.Sequences = cold.Sequence;
            return (nuint)(cold.End - cold.Anchor);
        }

    SearchNextLong:
        // A short match: a long one at ip + 1 may be better.
        matchLength = Count(ip + 4, match + 4, cold.End) + 4;
        {
            byte* ip1 = ip + step;
            uint distance1 = (uint)(ip1 - @base) + tagLong1 - found0;
            if (distance1 < (uint)(ip1 - windowStart))
            {
                byte* matchLong1 = ip1 - distance1;
                if (Read64(matchLong1) == Read64(ip1))
                {
                    nuint length1 = Count(ip1 + 8, matchLong1 + 8, cold.End) + 8;
                    if (length1 > matchLength)
                    {
                        ip = ip1;
                        matchLength = length1;
                        match = matchLong1;
                    }
                }
            }
        }

    ExtendBackward:
        {
            byte* anchor = cold.Anchor;
            while (((ip > anchor) & (match > windowStart)) && ip[-1] == match[-1])
            {
                ip--;
                match--;
                matchLength++;
            }

            cold.Offset2 = (uint)offset1;
            offset1 = (nuint)(ip - match);
            if (step < 4)
            {
                // ip1 is before where the search resumes: a match is four bytes at least.
                hashLong[hashLong1] = cold.Current + (uint)step + tagLong1;
            }

            // The cursors in locals while they are used: in the frame, the JIT reloaded them after
            // every store the records take, which may alias them.
            byte* lit = cold.Lit;
            SequenceRecord* sequence = cold.Sequence;
            SequenceStore.Store(ref lit, ref sequence, cold.Counts, (nuint)(ip - anchor), anchor, cold.End, OffsetToOffBase((uint)offset1), matchLength);
            cold.Lit = lit;
            cold.Sequence = sequence;
        }

    MatchStored:
        ip += matchLength;
        cold.Anchor = ip;

        if (ip <= ilimit)
        {
            // Complementary insertions, then the second repeat offset tried at once.
            uint indexToInsert = cold.Current + 2;
            ulong insertBytes = Read64(@base + indexToInsert);
            InsertLong<EntryTags>(hashLong, shiftLong, insertBytes, indexToInsert);
            InsertLong<EntryTags>(hashLong, shiftLong, Read64(ip - 2), (uint)(ip - 2 - @base));
            InsertShort<THash, EntryTags>(hashSmall, hashLogSmall, insertBytes, indexToInsert);
            InsertShort<THash, EntryTags>(hashSmall, hashLogSmall, Read64(ip - 1), (uint)(ip - 1 - @base));

            uint offset2 = cold.Offset2;
            while (ip <= ilimit && ((offset2 > 0) & (Read32(ip) == Read32(ip - offset2))))
            {
                nuint repLength = Count(ip + 4, ip + 4 - offset2, cold.End) + 4;
                (offset1, offset2) = (offset2, (uint)offset1);
                ulong repBytes = Read64(ip);
                InsertShort<THash, EntryTags>(hashSmall, hashLogSmall, repBytes, (uint)(ip - @base));
                InsertLong<EntryTags>(hashLong, shiftLong, repBytes, (uint)(ip - @base));
                SequenceRecord* sequence = cold.Sequence;
                SequenceStore.StoreOnly(ref sequence, cold.Counts, 0, RepeatCode1, repLength);
                cold.Sequence = sequence;
                ip += repLength;
                cold.Anchor = ip;
            }

            cold.Offset2 = offset2;
        }

        goto Start;
    }
}
