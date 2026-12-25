using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using static ManagedCompressions.Zstd.Internal.MatchFinder;

namespace ManagedCompressions.Zstd.Internal;

/// <summary>
/// <see cref="RowSearch{THash, TRow, TDictionary}"/> over entries that hold their own tag
/// (<see cref="EntryTags"/>): the same candidates, from a single table.
/// </summary>
/// <remarks>
/// <para>
/// libzstd keeps the tags in a table of their own: a position inserted writes a line of each, a position
/// searched reads a line of each, and the two tables together outgrow the second level of cache at level 5
/// already. Here an entry has its tag in its top byte, and a row of 16 is one line, all that an insertion
/// touches.
/// </para>
/// <para>
/// libzstd's rows are circular, from a head that every insertion moves and every search turns the row by. Here
/// they are in order, the newest first: an insertion moves the others by one place, an instruction for 16.
/// </para>
/// <para>
/// The entries are compared as a whole: what a search looks for, <c>current + tag</c>, less an entry, is the
/// distance when the tags are the same, so that a single compare a vector gives the candidates within the
/// window, where libzstd stops at the first below it: the entries of a row being the newest first, those past
/// it are below too.
/// </para>
/// <para>
/// An attached dictionary keeps libzstd's rows, prepared once for every frame: they are searched after the
/// frame's, as <see cref="RowSearch{THash, TRow, TDictionary}"/> does.
/// </para>
/// </remarks>
internal readonly unsafe struct PackedRowSearch<THash, TRow, TDictionary> : ILazySearch
    where THash : IMatchHash
    where TRow : IRowLog
    where TDictionary : IDictionaryMode
{
    /// <summary>libzstd's <c>kSkipThreshold</c>: past this many positions to insert, most are skipped.</summary>
    private const uint SkipThreshold = 384;

    /// <summary>
    /// How far ahead of the insertion the hashes are computed and their rows prefetched: twice libzstd's, for
    /// the tables of levels 7 and up, which lie past the second level of cache.
    /// </summary>
    private const int Ahead = LazyMatchFinder.PackedRowHashCacheSize;

    public static bool UsesRows => true;

    public static int DictionaryMode => TDictionary.Mode;

    public static bool LinksAhead => false;

    public static void Link(ref MatchState state, byte* limit)
    {
    }

    public static void Unlink(ref MatchState state)
    {
    }

    public static void Fill(ref MatchState state, byte* ip)
    {
        Prepare(ref state);
        uint target = (uint)(ip - state.Base);
        InsertAll(ref state, state.NextToUpdate, target);
        state.NextToUpdate = target;
    }

    public static void Prepare(ref MatchState state) => RowSearch<THash, TRow, TDictionary>.Prepare(ref state);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static nuint FindBestMatch(ref MatchState state, byte* ip, byte* end, ref nuint offBase)
    {
        byte* @base = state.Base;
        uint* table = state.HashTable;
        uint current = (uint)(ip - @base);

        // An attached dictionary's row, its misses hidden behind the frame's own search.
        nuint dictionaryHash = 0;
        if (TDictionary.Mode == AttachedDictionary.Value)
        {
            uint read = 0;
            dictionaryHash = RowSearch<THash, TRow, TDictionary>.DictionaryHash(ref state, ip, ref read);
        }

        // The positions before ip into their rows, then ip's hash, from the cache; while skipping, ip's hash alone.
        nuint hash;
        if (!state.LazySkipping)
        {
            uint index = state.NextToUpdate;
            if (current - index > SkipThreshold || ip > end - (Ahead + sizeof(ulong)))
            {
                index = UpdateRarely(ref state, index, ip, end);
                if (index == current)
                {
                    hash = state.HashCache[current & (Ahead - 1)];
                    goto Search;
                }
            }

            uint* cache = state.HashCache;
            ulong multiplier = state.RowHashMultiplier;
            ulong salt = state.RowHashSalt;
            int shift = state.RowHashShift;
            for (; index < current; index++)
            {
                nuint indexHash = NextCachedHash(cache, @base, index, multiplier, salt, shift, table);
                Insert(table + RowOf(indexHash), index + ((uint)indexHash << EntryTags.Shift));
            }

            hash = NextCachedHash(cache, @base, current, multiplier, salt, shift, table);
        }
        else
        {
            hash = Hash(ref state, ip);
        }

    Search:
        state.NextToUpdate = current + 1;
        uint* row = table + RowOf(hash);
        uint tag = (uint)hash << EntryTags.Shift;
        ulong matches = Candidates(row, current + tag, current - state.LowestMatchIndex(current));
        nuint bestLength = 4 - 1;
        if (matches == 0)
        {
            Insert(row, current + tag);
            return TDictionary.Mode != AttachedDictionary.Value
                ? bestLength
                : RowSearch<THash, TRow, TDictionary>.SearchDictionary(ref state, ip, end, ref offBase, bestLength, state.RowAttempts, dictionaryHash);
        }

        // The candidates, newest first, up to the attempts allowed, gathered before they are compared, as
        // libzstd does, so that their misses overlap.
        uint* candidates = state.Candidates;
        nuint count = 0;
        nuint attempts = state.RowAttempts;
        do
        {
            uint matchIndex = row[(uint)BitOperations.TrailingZeroCount(matches)] - tag;
            matches &= matches - 1;
            candidates[count] = matchIndex;
            count++;
            Sse.Prefetch0((TDictionary.Mode == ExtDictionary.Value && matchIndex < state.DictLimit ? state.DictionaryBase : @base) + matchIndex);
        }
        while (matches != 0 && count != attempts);

        Insert(row, current + tag);
        for (nuint k = 0; k < count; k++)
        {
            uint matchIndex = candidates[k];
            nuint length;
            if (TDictionary.Mode != ExtDictionary.Value || matchIndex >= state.DictLimit)
            {
                byte* match = @base + matchIndex;

                // The four bytes that end one past the best length: a longer match has them.
                if (Read32(match + bestLength - 3) != Read32(ip + bestLength - 3))
                {
                    continue;
                }

                length = Count(ip, match, end);
            }
            else
            {
                // An extDict's index, below the prefix.
                byte* match = state.DictionaryBase + matchIndex;
                if (Read32(match) != Read32(ip))
                {
                    continue;
                }

                length = Count2Segments(ip + 4, match + 4, end, state.DictionaryBase + state.DictLimit, @base + state.DictLimit) + 4;
            }

            if (length > bestLength)
            {
                bestLength = length;
                offBase = OffsetToOffBase(current - matchIndex);
                if (ip + length == end)
                {
                    // The longest possible, and reading further would pass the end.
                    return bestLength;
                }
            }
        }

        return TDictionary.Mode != AttachedDictionary.Value
            ? bestLength
            : RowSearch<THash, TRow, TDictionary>.SearchDictionary(ref state, ip, end, ref offBase, bestLength, state.RowAttempts - (uint)count, dictionaryHash);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nuint Hash(ref MatchState state, byte* ip) =>
        (nuint)(((Read64(ip) * state.RowHashMultiplier) ^ state.RowHashSalt) >> state.RowHashShift);

    public static void FillHashCache(ref MatchState state, uint index, byte* limit)
    {
        byte* @base = state.Base;
        uint* cache = state.HashCache;
        uint available = @base + index > limit ? 0 : (uint)(limit - (@base + index) + 1);
        uint end = index + Math.Min(Ahead, available);
        for (; index < end; index++)
        {
            nuint hash = Hash(ref state, @base + index);
            cache[index & (Ahead - 1)] = (uint)hash;
            PrefetchRow(state.HashTable + RowOf(hash));
        }
    }

    /// <summary>
    /// The rare parts of an insertion. After a match so long that most of its positions are skipped, as in libzstd's
    /// <c>ZSTD_row_update_internal</c>: its first 96 inserted, the cache filled again at its last 32. And in the last
    /// bytes of a block, where the hashes computed ahead would be of bytes past its end: none is.
    /// </summary>
    /// <returns>Where the insertion resumes: the first of the last 32, or <paramref name="ip"/>, its hash in the cache.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint UpdateRarely(ref MatchState state, uint index, byte* ip, byte* end)
    {
        const uint MaxMatchStartPositionsToUpdate = 96;
        const uint MaxMatchEndPositionsToUpdate = 32;
        uint current = (uint)(ip - state.Base);
        if (current - index > SkipThreshold)
        {
            InsertAll(ref state, index, index + MaxMatchStartPositionsToUpdate);
            index = current - MaxMatchEndPositionsToUpdate;
        }

        if (end - ip < Ahead + sizeof(ulong))
        {
            InsertAll(ref state, index, current);
            index = current;
        }

        FillHashCache(ref state, index, ip + 1);
        return index;
    }

    /// <summary>The positions from <paramref name="index"/> to <paramref name="end"/>, hashed without the cache.</summary>
    private static void InsertAll(ref MatchState state, uint index, uint end)
    {
        for (; index < end; index++)
        {
            nuint hash = Hash(ref state, state.Base + index);
            Insert(state.HashTable + RowOf(hash), index + ((uint)hash << EntryTags.Shift));
        }
    }

    /// <summary>The hash of <paramref name="index"/>, from the cache, which takes that of a position further, its row on its way.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nuint NextCachedHash(uint* cache, byte* @base, uint index, ulong multiplier, ulong salt, int shift, uint* table)
    {
        uint* slot = cache + (index & (Ahead - 1));
        nuint hash = *slot;
        nuint next = (nuint)(((Read64(@base + index + Ahead) * multiplier) ^ salt) >> shift);
        *slot = (uint)next;
        PrefetchRow(table + RowOf(next));
        return hash;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PrefetchRow(uint* row)
    {
        Sse.Prefetch0(row);
        if (TRow.Log >= 5)
        {
            Sse.Prefetch0(row + 16);
        }

        if (TRow.Log == 6)
        {
            Sse.Prefetch0(row + 32);
            Sse.Prefetch0(row + 48);
        }
    }

    /// <summary>A new entry in its row, the others moved by one place, the last one out.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Insert(uint* row, uint entry)
    {
        if (Avx512F.IsSupported && Vector512.IsHardwareAccelerated)
        {
            Vector512<uint> newer = InsertInto(row, Vector512.Create(entry));
            if (TRow.Log >= 5)
            {
                newer = InsertInto(row + 16, newer);
            }

            if (TRow.Log == 6)
            {
                newer = InsertInto(row + 32, newer);
                InsertInto(row + 48, newer);
            }

            return;
        }

        Vector256<uint> last = InsertInto(row, Vector256.Create(entry));
        last = InsertInto(row + 8, last);
        if (TRow.Log >= 5)
        {
            last = InsertInto(row + 16, last);
            last = InsertInto(row + 24, last);
        }

        if (TRow.Log == 6)
        {
            last = InsertInto(row + 32, last);
            last = InsertInto(row + 40, last);
            last = InsertInto(row + 48, last);
            InsertInto(row + 56, last);
        }
    }

    /// <summary>Sixteen entries moved by one place, the last of <paramref name="before"/> at theirs.</summary>
    /// <returns>The sixteen as they were.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<uint> InsertInto(uint* entries, Vector512<uint> before)
    {
        Vector512<uint> moved = Vector512.Load(entries);
        Avx512F.AlignRight32(moved, before, 15).Store(entries);
        return moved;
    }

    /// <summary>
    /// Eight entries moved by one place, the first of <paramref name="before"/> at theirs.
    /// </summary>
    /// <returns>The eight as they were, the last one first.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> InsertInto(uint* entries, Vector256<uint> before)
    {
        Vector256<uint> rotated = Avx2.PermuteVar8x32(Vector256.Load(entries), Vector256.Create(7u, 0, 1, 2, 3, 4, 5, 6));
        Avx2.Blend(rotated, before, 1).Store(entries);
        return rotated;
    }

    /// <summary>The first place of a hash's row: its bits above the tag, times the places of a row, as one shift and one mask.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nuint RowOf(nuint hash) => (hash >> (LazyMatchFinder.RowHashTagBits - TRow.Log)) & ~(((nuint)1 << TRow.Log) - 1);

    /// <summary>
    /// A bit for each entry at most <paramref name="farthest"/> less than <paramref name="wanted"/>, the newest
    /// first; none for the last place, one more than libzstd's rows hold.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Candidates(uint* row, uint wanted, uint farthest)
    {
        uint first = Within(row, wanted, farthest);
        if (TRow.Log == 4)
        {
            return first & (uint.MaxValue >> 17);
        }

        uint second = Within(row + 16, wanted, farthest);
        if (TRow.Log == 5)
        {
            return (first | (second << 16)) & (uint.MaxValue >> 1);
        }

        uint last = Within(row + 32, wanted, farthest) | (Within(row + 48, wanted, farthest) << 16);
        return (first | (second << 16) | ((ulong)last << 32)) & (ulong.MaxValue >> 1);
    }

    /// <summary>A bit for each of 16 entries at most <paramref name="farthest"/> less than <paramref name="wanted"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Within(uint* entries, uint wanted, uint farthest)
    {
        if (Avx512F.IsSupported && Vector512.IsHardwareAccelerated)
        {
            return (uint)Vector512.LessThanOrEqual(Vector512.Create(wanted) - Vector512.Load(entries), Vector512.Create(farthest)).ExtractMostSignificantBits();
        }

        Vector256<uint> wanted256 = Vector256.Create(wanted);
        Vector256<uint> farthest256 = Vector256.Create(farthest);
        return Vector256.LessThanOrEqual(wanted256 - Vector256.Load(entries), farthest256).ExtractMostSignificantBits()
            | (Vector256.LessThanOrEqual(wanted256 - Vector256.Load(entries + 8), farthest256).ExtractMostSignificantBits() << 8);
    }
}
