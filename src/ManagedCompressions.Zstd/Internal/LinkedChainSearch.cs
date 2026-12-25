using System;
using System.Runtime.CompilerServices;
using static ManagedCompressions.Zstd.Internal.MatchFinder;

namespace ManagedCompressions.Zstd.Internal;

/// <summary>When a block's positions can be linked ahead of the search: <see cref="LinkedChainSearch{THash}"/>.</summary>
internal static unsafe class LinkedChains
{
    /// <summary>
    /// Whether every position linked in a block that ends at <paramref name="end"/>, up to eight bytes
    /// before it, has a place of its own in the chain table, and the window reaches them all.
    /// </summary>
    public static bool Fit(ref MatchState state, byte* end)
    {
        nint span = (nint)(end - 8 - state.Base) - (nint)state.LowLimit;
        return span < (nint)1 << Math.Min(state.Parameters.ChainLog, state.Parameters.WindowLog);
    }
}

/// <summary>
/// <see cref="HashChainSearch{THash, TDictionary}"/> without a dictionary, over a content that fits the
/// chain table, as those of 16 KiB and less do: the same candidates, from links made ahead of the search.
/// </summary>
/// <remarks>
/// A link depends on the positions before its own only. libzstd makes those up to a position when it
/// searches there, a few at a time, in a loop whose end is mispredicted; many in a row overlap in the
/// processor, and the search finds its first candidate, or that there is none, in the chain table, with
/// neither a hash nor the hash table. Where libzstd inserts only the positions it searches, or takes
/// stock of the last one it inserted, the links made ahead are undone (<see cref="Unlink"/>).
/// </remarks>
internal readonly unsafe struct LinkedChainSearch<THash> : ILazySearch
    where THash : IMatchHash
{
    /// <summary>The positions linked at a time, past the one searched.</summary>
    private const uint LinkedAhead = 2048;

    public static bool UsesRows => false;

    public static int DictionaryMode => NoDictionary.Mode;

    public static bool LinksAhead => true;

    public static void Fill(ref MatchState state, byte* ip) => throw new NotSupportedException();

    public static void Prepare(ref MatchState state)
    {
    }

    public static void FillHashCache(ref MatchState state, uint index, byte* limit)
    {
    }

    public static void Link(ref MatchState state, byte* limit)
    {
        state.LinkLimit = (uint)(limit - state.Base);
        state.Searched = state.NextToUpdate;
    }

    /// <summary>A link is the position its hash had before: put back from the last to the first, the hash table is as it was.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Unlink(ref MatchState state)
    {
        uint* hashTable = state.HashTable;
        int hashLog = state.Parameters.HashLog;
        uint* chainTable = state.ChainTable;
        uint chainMask = (1u << state.Parameters.ChainLog) - 1;
        byte* @base = state.Base;
        uint first = state.Searched;
        for (uint index = state.NextToUpdate; index > first;)
        {
            index--;
            hashTable[THash.Hash(Read64(@base + index), hashLog)] = chainTable[index & chainMask];
        }

        state.NextToUpdate = first;
    }

    /// <summary>The positions up to <paramref name="current"/>, included, into the chains, and some after.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LinkAhead(ref MatchState state, uint current)
    {
        uint* hashTable = state.HashTable;
        int hashLog = state.Parameters.HashLog;
        uint* chainTable = state.ChainTable;
        uint chainMask = (1u << state.Parameters.ChainLog) - 1;
        byte* @base = state.Base;
        uint end = Math.Min(current + LinkedAhead, state.LinkLimit) + 1;
        for (uint index = state.NextToUpdate; index < end; index++)
        {
            nuint hash = THash.Hash(Read64(@base + index), hashLog);
            chainTable[index & chainMask] = hashTable[hash];
            hashTable[hash] = index;
        }

        state.NextToUpdate = end;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nuint FindBestMatch(ref MatchState state, byte* ip, byte* end, ref nuint offBase)
    {
        uint current = (uint)(ip - state.Base);
        if (state.LazySkipping)
        {
            return FindSkipping(ref state, ip, end, ref offBase);
        }

        if (current >= state.NextToUpdate)
        {
            LinkAhead(ref state, current);
        }

        state.Searched = current;
        nuint matchIndex = state.ChainTable[current & ((1u << state.Parameters.ChainLog) - 1)];
        return matchIndex < state.LowLimit ? 3 : Walk(ref state, ip, end, matchIndex, ref offBase);
    }

    /// <summary>While libzstd skips: only the first position past the last search is inserted, and the search starts from the hash table.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nuint FindSkipping(ref MatchState state, byte* ip, byte* end, ref nuint offBase)
    {
        nuint matchIndex = HashChainSearch<THash, NoDictionary>.InsertAndFindFirstIndex(ref state, ip);
        state.Searched = state.NextToUpdate;
        return matchIndex < state.LowLimit ? 3 : Walk(ref state, ip, end, matchIndex, ref offBase);
    }

    /// <summary>The search from the chain's first candidate, <paramref name="matchIndex"/>, a method of its own whose loop has the registers to itself.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nuint Walk(ref MatchState state, byte* ip, byte* end, nuint matchIndex, ref nuint offBase)
    {
        uint* chainTable = state.ChainTable;
        nuint chainMask = (1u << state.Parameters.ChainLog) - 1;
        nuint lowLimit = state.LowLimit;
        uint attempts = 1u << state.Parameters.SearchLog;
        byte* @base = state.Base;
        nuint bestLength = 4 - 1;
        nuint best = 0;

        // The four bytes that end one past the best length: a longer match has them.
        byte* tails = @base;
        uint tail = Read32(ip);
        do
        {
            if (Read32(tails + matchIndex) == tail)
            {
                nuint length = Count(ip, @base + matchIndex, end);
                if (length > bestLength)
                {
                    bestLength = length;
                    best = matchIndex;
                    if (ip + length == end)
                    {
                        // The longest possible, and reading further would pass the end.
                        break;
                    }

                    tails = @base + length - 3;
                    tail = Read32(ip + length - 3);
                }
            }

            matchIndex = chainTable[matchIndex & chainMask];
        }
        while (matchIndex >= lowLimit && --attempts != 0);

        if (best != 0)
        {
            offBase = OffsetToOffBase((uint)(ip - @base) - (uint)best);
        }

        return bestLength;
    }
}
