using System.Runtime.CompilerServices;
using static ManagedCompressions.Zstd.Internal.MatchFinder;

namespace ManagedCompressions.Zstd.Internal;

internal static unsafe partial class FastMatchFinder
{
    /// <summary>The position <paramref name="ip"/> into the table, with its tag.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Insert<THash, TTags>(uint* table, int hashLog, byte* @base, byte* ip)
        where THash : IMatchHash
        where TTags : IEntryTags
    {
        ulong bytes = Read64(ip);
        table[THash.Hash(bytes, hashLog)] = (uint)(ip - @base) + TTags.Short((uint)bytes);
    }

    private static nuint CompressBlockTagged(ref MatchState state, SequenceStore store, uint* rep, byte* source, nuint size) =>
        state.Parameters.MinMatch switch
        {
            5 => CompressBlockTagged<Hash5>(ref state, store, rep, source, size),
            6 => CompressBlockTagged<Hash6>(ref state, store, rep, source, size),
            7 => CompressBlockTagged<Hash7>(ref state, store, rep, source, size),
            _ => CompressBlockTagged<Hash4>(ref state, store, rep, source, size),
        };

    /// <summary><see cref="CompressBlock{THash}"/> over a table of tagged entries (<see cref="EntryTags"/>), on x64.</summary>
    /// <remarks>
    /// The two positions of a round are looked up and stored before anything is compared, as libzstd's would
    /// be whichever of the three compares ends the search: the repeat offset at the next round, then a match
    /// at each. The loop holds few enough values for x64's registers, one limit standing for the end and for
    /// where the step grows.
    /// </remarks>
    private static nuint CompressBlockTagged<THash>(ref MatchState state, SequenceStore store, uint* rep, byte* source, nuint size)
        where THash : IMatchHash
    {
        uint* hashTable = state.HashTable;
        int hashLog = state.Parameters.HashLog;
        int targetLength = state.Parameters.TargetLength;
        nuint stepSize = (nuint)(targetLength + (targetLength == 0 ? 1 : 0) + 1);
        byte* @base = state.Base;
        byte* istart = source;
        uint endIndex = (uint)(istart - @base + (nint)size);
        byte* windowStart = @base + state.LowestPrefixIndex(endIndex);
        byte* iend = istart + size;
        byte* ilimit = iend - HashReadSize;

        Cold coldLocal = default;
        Cold* cold = &coldLocal;
        Expose(cold);
        cold->Anchor = istart;
        cold->Lit = store.Literals;
        cold->Sequence = store.Sequences;
        cold->Counts = store.Counts;

        byte* ip = istart;
        ip += ip == windowStart ? 1 : 0;
        nuint repOffset1 = rep[0];
        cold->RepOffset2 = rep[1];
        {
            uint current = (uint)(ip - @base);
            uint maxRep = current - state.LowestPrefixIndex(current);
            if (cold->RepOffset2 > maxRep)
            {
                cold->Saved2 = cold->RepOffset2;
                cold->RepOffset2 = 0;
            }

            if (repOffset1 > maxRep)
            {
                cold->Saved1 = (uint)repOffset1;
                repOffset1 = 0;
            }
        }

        byte* match;

        // The position the search ended at.
        byte* found;
        uint offBase;
        nuint matchLength;

        while (true)
        {
            // The step separates the rounds, of two positions each; it grows where it reaches nextStep.
            const nuint StepIncrement = 1 << (SearchStrength - 1);
            nuint step = stepSize;
            byte* nextStep = ip + StepIncrement;
            byte* next = ip + step;
            byte* limit = nextStep < ilimit - 1 ? nextStep : ilimit - 1;
            if (next + 1 >= ilimit)
            {
                break;
            }

            while (true)
            {
                // The entries of both positions, each read before its own is written, and after the one before.
                ulong bytes = Read64(ip);
                uint* slot = hashTable + THash.Hash(bytes, hashLog);
                uint distance0 = (uint)(ip - @base) + EntryTags.Short((uint)bytes);
                uint entry = *slot;
                *slot = distance0;
                distance0 -= entry;

                bytes = Read64(ip + 1);
                slot = hashTable + THash.Hash(bytes, hashLog);
                uint distance1 = (uint)(ip + 1 - @base) + EntryTags.Short((uint)bytes);
                entry = *slot;
                *slot = distance1;
                distance1 -= entry;

                // The repeat offset at the next round's first position. It is 0 (invalid) only before the
                // block's first match, when the candidate is that position itself.
                byte* repeat = next - repOffset1;
                if (Read32(repeat) == Read32(next) && repeat != next)
                {
                    found = ip;
                    matchLength = next[-1] == repeat[-1] ? 1u : 0u;
                    ip = next - matchLength;
                    match = repeat - matchLength;
                    offBase = RepeatCode1;
                    matchLength += 4;
                    goto Match;
                }

                if (distance0 <= (uint)(ip - windowStart))
                {
                    match = ip - distance0;
                    if (Read32(match) == Read32(ip))
                    {
                        found = ip;
                        goto Offset;
                    }
                }

                if (distance1 <= (uint)(ip + 1 - windowStart))
                {
                    match = ip + 1 - distance1;
                    if (Read32(match) == Read32(ip + 1))
                    {
                        // Not past where the search resumes: a match is four bytes at least.
                        if (step <= 4)
                        {
                            Insert<THash, EntryTags>(hashTable, hashLog, @base, next);
                        }

                        ip++;
                        found = ip;
                        goto Offset;
                    }
                }

                ip = next;
                next += step;
                if (next >= limit)
                {
                    if (next >= nextStep)
                    {
                        step++;
                        nextStep += StepIncrement;
                    }

                    if (next + 1 >= ilimit)
                    {
                        goto Cleanup;
                    }

                    limit = nextStep < ilimit - 1 ? nextStep : ilimit - 1;
                }
            }

        Offset:
            cold->RepOffset2 = (uint)repOffset1;
            repOffset1 = (nuint)(ip - match);
            offBase = OffsetToOffBase((uint)repOffset1);
            matchLength = 4;

            // The match extended backward.
            {
                byte* anchor = cold->Anchor;
                while (((ip > anchor) & (match > windowStart)) && ip[-1] == match[-1])
                {
                    ip--;
                    match--;
                    matchLength++;
                }
            }

        Match:
            matchLength += Count(ip + matchLength, match + matchLength, iend);
            {
                byte* anchor = cold->Anchor;
                byte* lit = cold->Lit;
                SequenceRecord* sequence = cold->Sequence;
                SequenceStore.Store(ref lit, ref sequence, cold->Counts, (nuint)(ip - anchor), anchor, iend, offBase, matchLength);
                cold->Lit = lit;
                cold->Sequence = sequence;
            }

            ip += matchLength;
            cold->Anchor = ip;
            if (ip > ilimit)
            {
                continue;
            }

            // Two positions of the match into the table, and the second repeat offset tried at once.
            Insert<THash, EntryTags>(hashTable, hashLog, @base, found + 2);
            Insert<THash, EntryTags>(hashTable, hashLog, @base, ip - 2);

            uint repOffset2 = cold->RepOffset2;
            if (repOffset2 > 0)
            {
                while (ip <= ilimit && Read32(ip) == Read32(ip - repOffset2))
                {
                    nuint repLength = Count(ip + 4, ip + 4 - repOffset2, iend) + 4;
                    uint other = repOffset2;
                    repOffset2 = (uint)repOffset1;
                    repOffset1 = other;
                    Insert<THash, EntryTags>(hashTable, hashLog, @base, ip);
                    ip += repLength;
                    SequenceRecord* sequence = cold->Sequence;
                    SequenceStore.StoreOnly(ref sequence, cold->Counts, 0, RepeatCode1, repLength);
                    cold->Sequence = sequence;
                    cold->Anchor = ip;
                }

                cold->RepOffset2 = repOffset2;
            }
        }

    Cleanup:
        {
            uint offsetSaved1 = cold->Saved1;
            uint offsetSaved2 = offsetSaved1 != 0 && repOffset1 != 0 ? offsetSaved1 : cold->Saved2;
            rep[0] = repOffset1 != 0 ? (uint)repOffset1 : offsetSaved1;
            rep[1] = cold->RepOffset2 != 0 ? cold->RepOffset2 : offsetSaved2;
            store.Literals = cold->Lit;
            store.Sequences = cold->Sequence;
            return (nuint)(iend - cold->Anchor);
        }
    }
}
