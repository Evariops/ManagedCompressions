using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;

namespace ManagedCompressions.Zstd.Internal;

/// <summary>
/// libzstd's <c>ZSTD_window_t</c> and the tables of its <c>ZSTD_MatchState_t</c>, for a frame whose
/// whole source is in memory: an index is a position relative to <see cref="Base"/>.
/// </summary>
/// <remarks>
/// <para>
/// A frame's first byte has the index the previous frame ended at, as libzstd's context continues
/// its indices from one frame to the next: the entries the tables keep from earlier frames then lie
/// below the frame's <see cref="DictLimit"/>, invalid without clearing the tables. They are cleared
/// only when the indices restart, near the top of their range.
/// </para>
/// <para>
/// <see cref="Base"/> points that many bytes before the source, which is pinned: it is never read
/// below <see cref="DictLimit"/>.
/// </para>
/// </remarks>
internal unsafe struct MatchState
{
    public byte* Base;

    /// <summary>The lowest index of the prefix the matches may reach.</summary>
    public uint DictLimit;

    public uint LowLimit;

    public uint NextToUpdate;

    /// <summary>
    /// libzstd's <c>window.dictBase</c>: the base of the indices from <see cref="LowLimit"/> up to
    /// <see cref="DictLimit"/>, a segment apart from the source (a dictionary loaded into the tables,
    /// or copied there): libzstd's extDict.
    /// </summary>
    public byte* DictionaryBase;

    /// <summary>libzstd's <c>window.nextSrc</c>, as an index: where the window's bytes end.</summary>
    public uint End;

    /// <summary>
    /// libzstd's <c>loadedDictEnd</c>: the end of a dictionary's indices, while the frame may still
    /// reach it; 0 without one.
    /// </summary>
    public uint LoadedDictEnd;

    /// <summary>
    /// libzstd's <c>dictMatchState</c>: a prepared dictionary's own state, searched in place beside
    /// the frame's tables (attached), while the frame may reach it; null otherwise.
    /// </summary>
    public MatchState* Dictionary;

    public uint* HashTable;

    /// <summary>The second table: the short hashes of the double-fast strategy, the chains of the lazy ones.</summary>
    public uint* ChainTable;

    /// <summary>The row-based match finder's tags, a byte beside each entry of <see cref="HashTable"/>.</summary>
    public byte* TagTable;

    /// <summary>libzstd's <c>hashTable3</c>: the optimal parser's 3-byte hashes, for a minimum length of 3.</summary>
    public uint* HashTable3;

    /// <summary>libzstd's <c>hashLog3</c>.</summary>
    public int HashLog3;

    /// <summary>libzstd's <c>hashCache</c>: the row hashes of the next positions.</summary>
    public uint* HashCache;

    /// <summary>libzstd's <c>rowHashLog</c>: the hash log less the row log, the bits that pick a row.</summary>
    public int RowHashLog;

    /// <summary>
    /// The row hash's multiplier, for the minimum length: a field the JIT cannot fold into a
    /// constant, which it rebuilt in three instructions at every position of a loop.
    /// </summary>
    public ulong RowHashMultiplier;

    /// <summary>
    /// libzstd's <c>hashSalt</c>: XORed into the row hashes before their shift, a new one each frame
    /// (see <see cref="RowSearch{THash, TRow, TDictionary}"/>); 0 for a prepared dictionary's tables
    /// and for a frame that copies them.
    /// </summary>
    public ulong RowHashSalt;

    /// <summary>The row hash's shift: 64 less its bits, the row's and the tag's.</summary>
    public int RowHashShift;

    /// <summary>The candidates a row search compares at most: 2^searchLog, capped at the row's entries.</summary>
    public uint RowAttempts;

    /// <summary>Room for a row search's candidates, 64 at most.</summary>
    public uint* Candidates;

    /// <summary>libzstd's <c>lazySkipping</c>: the lazy parser inserts only the positions it searches.</summary>
    public bool LazySkipping;

    /// <summary>The last position the linked chains link, whose eight bytes end the block (<see cref="LinkedChainSearch{THash}"/>).</summary>
    public uint LinkLimit;

    /// <summary>Whether the entries of the fast strategies or of the rows carry a tag of the bytes they were stored for (<see cref="EntryTags"/>).</summary>
    public bool Tagged;

    /// <summary>The position of the last search in the linked chains: libzstd's <c>nextToUpdate</c>, theirs being ahead.</summary>
    public uint Searched;

    /// <summary>
    /// Where the row-based match finder's reads ahead end up, in place of libzstd's prefetches: kept,
    /// so that the JIT keeps the loads.
    /// </summary>
    public uint Touched;

    /// <summary>
    /// The cost of a literal of the block, in sixteenths of a bit, as its bytes' entropy estimates it:
    /// what an experimental match filter (<see cref="EntropyMatchFilter"/>) weighs a match against.
    /// </summary>
    public uint LiteralCost16;

    public CompressionParameters Parameters;

    /// <summary>
    /// libzstd's <c>ZSTD_getLowestPrefixIndex</c>: the lowest index a match from
    /// <paramref name="current"/> may reach in the prefix, within the window; with a dictionary, the
    /// prefix's start, the dictionary being valid as long as it is within the window at all.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly uint LowestPrefixIndex(uint current)
    {
        uint maxDistance = 1u << Parameters.WindowLog;
        uint withinWindow = current - DictLimit > maxDistance ? current - maxDistance : DictLimit;
        return LoadedDictEnd != 0 ? DictLimit : withinWindow;
    }

    /// <summary>
    /// libzstd's <c>ZSTD_getLowestMatchIndex</c>: as <see cref="LowestPrefixIndex"/>, from
    /// <see cref="LowLimit"/>, an extDict included.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly uint LowestMatchIndex(uint current)
    {
        uint maxDistance = 1u << Parameters.WindowLog;
        uint withinWindow = current - LowLimit > maxDistance ? current - maxDistance : LowLimit;
        return LoadedDictEnd != 0 ? LowLimit : withinWindow;
    }

    /// <summary>
    /// The lowest index within the window from <paramref name="current"/>, a dictionary or not: what
    /// libzstd's <c>ZSTD_insertDUBT1</c> computes for itself.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly uint LowestIndexInWindow(uint current)
    {
        uint maxDistance = 1u << Parameters.WindowLog;
        return current - LowLimit > maxDistance ? current - maxDistance : LowLimit;
    }

    /// <summary>
    /// libzstd's <c>ZSTD_window_enforceMaxDist</c>: the window moves up so that it ends at
    /// <paramref name="blockEnd"/>, which libzstd passes the block's start as; once it moves past a
    /// dictionary's end, the dictionary is dropped.
    /// </summary>
    public void EnforceMaxDistance(byte* blockEnd)
    {
        uint blockEndIndex = (uint)(blockEnd - Base);
        uint maxDistance = 1u << Parameters.WindowLog;
        if (blockEndIndex > maxDistance + LoadedDictEnd)
        {
            uint newLowLimit = blockEndIndex - maxDistance;
            if (LowLimit < newLowLimit)
            {
                LowLimit = newLowLimit;
            }

            if (DictLimit < LowLimit)
            {
                DictLimit = LowLimit;
            }

            LoadedDictEnd = 0;
            Dictionary = null;
        }
    }

    /// <summary>
    /// libzstd's <c>ZSTD_checkDictValidity</c> at a block's end: the dictionary dropped for the whole
    /// block when the block reaches past the window from its end, or when the window no longer follows
    /// it.
    /// </summary>
    public void CheckDictionaryValidity(byte* blockEnd)
    {
        uint blockEndIndex = (uint)(blockEnd - Base);
        uint maxDistance = 1u << Parameters.WindowLog;
        if (blockEndIndex > LoadedDictEnd + maxDistance || LoadedDictEnd != DictLimit)
        {
            LoadedDictEnd = 0;
            Dictionary = null;
        }
    }
}

/// <summary>
/// libzstd's <c>ZSTD_dictMode_e</c>, as a type argument of the searches: none, an extDict below the
/// prefix (a segment of its own, read from <see cref="MatchState.DictionaryBase"/>), or a prepared
/// dictionary attached (<see cref="MatchState.Dictionary"/>).
/// </summary>
internal interface IDictionaryMode
{
    static abstract int Mode { get; }
}

internal readonly struct NoDictionary : IDictionaryMode
{
    public const int Value = 0;

    public static int Mode => Value;
}

internal readonly struct ExtDictionary : IDictionaryMode
{
    public const int Value = 1;

    public static int Mode => Value;
}

internal readonly struct AttachedDictionary : IDictionaryMode
{
    public const int Value = 2;

    public static int Mode => Value;
}

/// <summary>
/// Whether a binary tree has outgrown the caches, as a type argument of its walks: then each node, and
/// the bytes of its position, are prefetched ahead of the walk (<see cref="MatchFinder.PrefetchNode"/>).
/// In a tree the L2 cache holds, the prefetches would only cost their instructions.
/// </summary>
internal interface ITreeReach
{
    static abstract bool Prefetch { get; }
}

internal readonly struct CachedTree : ITreeReach
{
    public static bool Prefetch => false;
}

internal readonly struct FarTree : ITreeReach
{
    public static bool Prefetch => true;
}

/// <summary>
/// A hash of the next bytes of the source: libzstd's <c>ZSTD_hashPtr</c> for one length, from the
/// eight bytes there, read once by the match finder for every use it has of them.
/// </summary>
internal unsafe interface IMatchHash : IPositionHash
{
    /// <summary>The prime, shifted so that the hash is the top bits of the eight bytes times it.</summary>
    static abstract ulong Multiplier { get; }
}

/// <summary>Any hash of the eight bytes at a position.</summary>
internal interface IPositionHash
{
    static abstract nuint Hash(ulong bytes, int hashLog);
}

/// <summary>
/// libzstd's <c>ZSTD_hash4Ptr</c>, <c>(u * prime) &gt;&gt; (32 - h)</c> in 32 bits, as
/// <c>(u * (prime &lt;&lt; 32)) &gt;&gt; (64 - h)</c> in 64: the same bits, without the zero extension
/// the JIT put after a 32-bit hash.
/// </summary>
internal readonly struct Hash4 : IMatchHash
{
    public static ulong Multiplier => 2654435761UL << 32;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nuint Hash(ulong bytes, int hashLog) => (nuint)((bytes * Multiplier) >> (64 - hashLog));
}

/// <summary>
/// libzstd's <c>ZSTD_hash5Ptr</c>: <c>(u &lt;&lt; 24) * prime</c>, as <c>u * (prime &lt;&lt; 24)</c>, equal
/// modulo 2^64 and a shift shorter (clang finds it; the JIT does not).
/// </summary>
internal readonly struct Hash5 : IMatchHash
{
    public static ulong Multiplier => 889523592379UL << 24;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nuint Hash(ulong bytes, int hashLog) => (nuint)((bytes * Multiplier) >> (64 - hashLog));
}

/// <summary>libzstd's <c>ZSTD_hash6Ptr</c>, the shift folded into the prime as for <see cref="Hash5"/>.</summary>
internal readonly struct Hash6 : IMatchHash
{
    public static ulong Multiplier => 227718039650203UL << 16;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nuint Hash(ulong bytes, int hashLog) => (nuint)((bytes * Multiplier) >> (64 - hashLog));
}

/// <summary>libzstd's <c>ZSTD_hash7Ptr</c>, the shift folded into the prime as for <see cref="Hash5"/>.</summary>
internal readonly struct Hash7 : IMatchHash
{
    public static ulong Multiplier => 58295818150454627UL << 8;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nuint Hash(ulong bytes, int hashLog) => (nuint)((bytes * Multiplier) >> (64 - hashLog));
}

/// <summary>libzstd's <c>ZSTD_hash8Ptr</c>.</summary>
internal readonly struct Hash8 : IMatchHash
{
    public static ulong Multiplier => 0xCF1BBCDCB7A56463UL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nuint Hash(ulong bytes, int hashLog) => (nuint)((bytes * Multiplier) >> (64 - hashLog));
}

/// <summary>What the match finders share.</summary>
internal static unsafe class MatchFinder
{
    /// <summary>
    /// How many positions ahead the head of a hash's tree is prefetched, then, once it is there to be read,
    /// the node and the bytes it points to.
    /// </summary>
    public const int PrefetchHeadAhead = 6;

    public const int PrefetchRootAhead = 2;

    /// <summary>
    /// The positions from which a tree is a <see cref="FarTree"/>: 512 KiB of tree, at eight bytes each,
    /// beside the hashes and the source it points into.
    /// </summary>
    private const uint FarTreePositions = 1 << 16;

    /// <summary>
    /// Whether the binary tree searched at <paramref name="ip"/> has outgrown the caches. Never
    /// on Arm64, where .NET has no prefetch.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsFarTree(ref MatchState state, byte* ip) =>
        Sse.IsSupported && Math.Min((uint)(ip - state.Base) - state.LowLimit, 1u << (state.Parameters.ChainLog - 1)) >= FarTreePositions;

    /// <summary>
    /// Brings on their way the node of <paramref name="index"/>, and its position's first bytes, before
    /// the walk that may go through it. Any index will do: a prefetch reads nothing and never faults.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PrefetchNode(byte* @base, uint* tree, nuint treeMask, nuint index)
    {
        if (Sse.IsSupported)
        {
            Sse.Prefetch0(@base + index);
            Sse.Prefetch0(tree + (2 * (index & treeMask)));
        }
    }

    /// <summary>
    /// Brings on their way the roots of the next positions' trees: the head of the hash of a position
    /// ahead, and what the head of a nearer one, prefetched a few positions ago, points to.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PrefetchRoots<THash>(ref MatchState state, byte* ip, byte* end)
        where THash : IPositionHash
    {
        if (Sse.IsSupported && end - ip >= PrefetchHeadAhead + sizeof(ulong))
        {
            uint* hashTable = state.HashTable;
            int hashLog = state.Parameters.HashLog;
            Sse.Prefetch0(hashTable + THash.Hash(Read64(ip + PrefetchHeadAhead), hashLog));
            uint near = hashTable[THash.Hash(Read64(ip + PrefetchRootAhead), hashLog)];
            PrefetchNode(state.Base, state.ChainTable, (1u << (state.Parameters.ChainLog - 1)) - 1, near);
        }
    }

    /// <summary>libzstd's <c>HASH_READ_SIZE</c>: a hash reads eight bytes, which must be in the source.</summary>
    public const int HashReadSize = 8;

    /// <summary>libzstd's <c>kSearchStrength</c>: how soon an unfruitful search speeds up.</summary>
    public const int SearchStrength = 8;

    /// <summary>libzstd's <c>REPCODE1_TO_OFFBASE</c>.</summary>
    public const uint RepeatCode1 = 1;

    /// <summary>
    /// libzstd's <c>ZSTD_count</c> for <paramref name="ip"/> 16 bytes or more before
    /// <paramref name="end"/>: the first 16 bytes compared without a branch, two words whose first
    /// difference each gives a length, the second's added when the first is whole; then
    /// <see cref="Count"/> past them. A search measures several candidates whose lengths vary, and
    /// the loop's exit, mispredicted, cost more than the words.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nuint MatchLength(byte* ip, byte* match, byte* end)
    {
        AssertMatch(ip, match, 16);
        nuint first = (nuint)BitOperations.TrailingZeroCount(Read64(ip) ^ Read64(match)) >> 3;
        nuint second = (nuint)BitOperations.TrailingZeroCount(Read64(ip + 8) ^ Read64(match + 8)) >> 3;
        nuint length = first + (second & (0 - (first >> 3)));
        if (length == 16)
        {
            length += Count(ip + 16, match + 16, end);
        }

        return length;
    }

    /// <summary>libzstd's <c>ZSTD_REP_NUM</c>: offset codes up to it are repeat codes.</summary>
    public const uint RepeatCodeCount = 3;

    /// <summary>libzstd's <c>OFFSET_TO_OFFBASE</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint OffsetToOffBase(uint offset) => offset + 3;

    /// <summary>
    /// An index, raised to <paramref name="low"/> when below it: where a candidate outside the window
    /// can be read harmlessly. By the sign of their 64-bit difference, without a branch: the JIT does
    /// not turn a select into <c>csel</c> inside a loop, and whether a table entry is in the window is
    /// unpredictable while those of earlier frames remain.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nuint ClampToWindow(uint index, uint low)
    {
        long below = (long)index - low;
        return (nuint)(index - (below & (below >> 63)));
    }

    /// <summary>
    /// <see cref="ClampToWindow(uint, uint)"/> on indices read from their table into native integers:
    /// the load widens them, where a 32-bit index cost a zero extension at each use.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nuint ClampToWindow(nuint index, nuint low)
    {
        nint below = (nint)(index - low);
        return index - (nuint)(below & (below >> 63));
    }

    /// <summary>
    /// x64's form of <see cref="ClampToWindow(nuint, nuint)"/>: a candidate's address from the
    /// window's start and its signed distance past it, the start when the distance is negative. A
    /// shift and a bit clear (andn), where the clamp takes eight instructions on x64, which has no
    /// operand shifted in passing as Arm64's and; the distance's sign is then the window test.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte* InWindow(byte* windowStart, nint distance) => windowStart + (distance & ~(distance >> 63));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Read32(byte* p) => Unsafe.ReadUnaligned<uint>(p);

    /// <summary>
    /// The address of <paramref name="index"/> in a window of two segments, without a branch: in the
    /// extDict below <paramref name="prefixStart"/> (<paramref name="dictionaryDelta"/> is its base less
    /// the prefix's), in the prefix from there. The select it replaces, which the JIT turns into a branch
    /// inside a loop, goes either way at random when both segments hold candidates: as a streamed
    /// frame's blocks see it, the window wrapped in the encoder's buffer.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte* InSegment(byte* @base, nint dictionaryDelta, uint index, uint prefixStart) =>
        @base + index + ((nint)(((long)index - prefixStart) >> 63) & dictionaryDelta);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Read64(byte* p) => Unsafe.ReadUnaligned<ulong>(p);

    /// <summary>
    /// libzstd's <c>ZSTD_count_2segments</c>: a match in a segment of its own (an extDict, a
    /// dictionary), which may run past <paramref name="matchEnd"/> into the prefix, from
    /// <paramref name="prefixStart"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nuint Count2Segments(byte* input, byte* match, byte* inputEnd, byte* matchEnd, byte* prefixStart)
    {
        byte* virtualEnd = input + (matchEnd - match);
        if (virtualEnd > inputEnd)
        {
            virtualEnd = inputEnd;
        }

        nuint length = Count(input, match, virtualEnd);
        return match + length != matchEnd ? length : length + Count(input + length, prefixStart, inputEnd);
    }

    /// <summary>
    /// libzstd's <c>ZSTD_index_overlap_check</c>: a repeat offset's index, but for the three just below
    /// the prefix, whose four bytes would straddle the segments.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IndexOverlapCheck(uint prefixLowestIndex, uint repIndex) => (prefixLowestIndex - 1) - repIndex >= 3;

    /// <summary>libzstd's <c>ZSTD_SHORT_CACHE_TAG_BITS</c>: the tag a prepared dictionary's fast tables keep beside each index.</summary>
    public const int TagBits = CompressionParameters.DictionaryTagBits;

    /// <summary>The tag's mask.</summary>
    public const uint TagMask = (1u << TagBits) - 1;

    /// <summary>libzstd's <c>ZSTD_writeTaggedIndex</c>: an index and its hash's low 8 bits, at the hash's other bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteTaggedIndex(uint* table, nuint hashAndTag, uint index) =>
        table[hashAndTag >> TagBits] = (index << TagBits) | ((uint)hashAndTag & TagMask);

    /// <summary>
    /// The window of the block being searched, which the assertions of <see cref="Count"/>,
    /// <see cref="Count2Segments"/> and <see cref="MatchLength"/> check a match against, as those reads,
    /// shared by every match finder, cannot know it. Set and read in Debug only, by thread: a block is
    /// searched on one thread, and the parallel frames search theirs side by side.
    /// </summary>
    [ThreadStatic]
    private static Window t_window;

    /// <summary>The regions a match may lie in: the prefix, before the position; the segment below it (extDict); an attached dictionary's content.</summary>
    private struct Window
    {
        public bool Active;
        public byte* PrefixStart;
        public byte* SegmentStart;
        public byte* SegmentEnd;
        public byte* DictionaryStart;
        public byte* DictionaryEnd;
    }

    /// <summary>Declares the window of the block <paramref name="state"/> is about to search, for the Debug assertions of the reads of its matches.</summary>
    [Conditional("DEBUG")]
    public static void EnterWindow(in MatchState state)
    {
        t_window = new Window
        {
            Active = true,
            PrefixStart = state.Base + state.DictLimit,
            SegmentStart = state.DictionaryBase + state.LowLimit,
            SegmentEnd = state.LowLimit < state.DictLimit ? state.DictionaryBase + state.DictLimit : state.DictionaryBase + state.LowLimit,
            DictionaryStart = state.Dictionary == null ? null : state.Dictionary->Base + state.Dictionary->LowLimit,
            DictionaryEnd = state.Dictionary == null ? null : state.Dictionary->Base + state.Dictionary->End,
        };
    }

    /// <summary>Ends the window <see cref="EnterWindow"/> declared.</summary>
    [Conditional("DEBUG")]
    public static void LeaveWindow() => t_window = default;

    /// <summary>
    /// Asserts that a match read <paramref name="size"/> bytes on from <paramref name="match"/>, for the
    /// position <paramref name="input"/>, lies in the window: in the prefix, before the position (its
    /// reads, which go no further than the input's, then stay in the block); or whole in the segment
    /// below the prefix, or in an attached dictionary's content.
    /// </summary>
    [Conditional("DEBUG")]
    private static void AssertMatch(byte* input, byte* match, nint size)
    {
        Window window = t_window;
        if (!window.Active)
        {
            return;
        }

        bool inPrefix = match >= window.PrefixStart && match < input;
        bool inSegment = match >= window.SegmentStart && match + size <= window.SegmentEnd;
        bool inDictionary = window.DictionaryStart != null && match >= window.DictionaryStart && match + size <= window.DictionaryEnd;
        Debug.Assert(size >= 0 && (inPrefix || inSegment || inDictionary), "a match within the window");
    }

    /// <summary>
    /// libzstd's <c>ZSTD_count</c>: how many bytes from <paramref name="input"/> equal those from
    /// <paramref name="match"/>, up to <paramref name="inputLimit"/>, which no read passes.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nuint Count(byte* input, byte* match, byte* inputLimit)
    {
        AssertMatch(input, match, (nint)(inputLimit - input));
        byte* start = input;
        byte* loopLimit = inputLimit - (sizeof(ulong) - 1);
        if (input < loopLimit)
        {
            ulong diff = Read64(match) ^ Read64(input);
            if (diff != 0)
            {
                return (nuint)(BitOperations.TrailingZeroCount(diff) >> 3);
            }

            input += sizeof(ulong);
            match += sizeof(ulong);
            while (input < loopLimit)
            {
                diff = Read64(match) ^ Read64(input);
                if (diff == 0)
                {
                    input += sizeof(ulong);
                    match += sizeof(ulong);
                    continue;
                }

                input += BitOperations.TrailingZeroCount(diff) >> 3;
                return (nuint)(input - start);
            }
        }

        if (input < inputLimit - 3 && Read32(match) == Read32(input))
        {
            input += 4;
            match += 4;
        }

        if (input < inputLimit - 1 && Unsafe.ReadUnaligned<ushort>(match) == Unsafe.ReadUnaligned<ushort>(input))
        {
            input += 2;
            match += 2;
        }

        if (input < inputLimit && *match == *input)
        {
            input++;
        }

        return (nuint)(input - start);
    }
}

/// <summary>
/// Whether a match finder keeps every match it verifies, as libzstd does (<see cref="NoMatchFilter"/>), or
/// only those that cost fewer bits than the literals they replace (<see cref="EntropyMatchFilter"/>, the
/// experimental <see cref="ZstdExperimentalOptions.EntropyAwareMatches"/>): a type argument, so that the
/// filter costs nothing where it is off.
/// </summary>
internal interface IMatchFilter
{
    static abstract bool Enabled { get; }
}

internal readonly struct NoMatchFilter : IMatchFilter
{
    public static bool Enabled => false;
}

internal readonly unsafe struct EntropyMatchFilter : IMatchFilter
{
    public static bool Enabled => true;

    /// <summary>
    /// What a sequence costs besides its offset's extra bits: the three codes through their tables and
    /// the extra bits of short lengths, some eight bits on the blocks of the fast levels.
    /// </summary>
    public const int OverheadBits = 8;

    /// <summary>The literal cost of a block not estimated yet: <see cref="Pays"/> estimates it at its first match.</summary>
    public const uint Unknown = 0;

    /// <summary>
    /// Whether a match of <paramref name="length"/> bytes at <paramref name="offset"/> costs no more than
    /// the literals it replaces, each of <paramref name="literalCost16"/> sixteenths of a bit: its offset
    /// takes about its logarithm in extra bits, and the sequence <see cref="OverheadBits"/> more.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Pays(nuint length, uint offset, uint literalCost16) =>
        (ulong)length * literalCost16 >= (ulong)(BitOperations.Log2(offset) + OverheadBits) << 4;

    /// <summary>
    /// The block's literal cost, estimated at its first match (<see cref="Unknown"/> until then): a
    /// block in which nothing matches, such as random data, does not pay for the estimate.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static uint Estimate(ref MatchState state, byte* source, nuint size) =>
        state.LiteralCost16 = size < MinFilteredBlock ? 8 << 4 : Math.Max(1, LiteralCost16(source, size));

    /// <summary>
    /// The smallest block the filter weighs: in a smaller one, matches by chance are rare, and the
    /// estimate would cost more than the search; its literals count as bytes, which every match pays.
    /// </summary>
    public const int MinFilteredBlock = 4096;

    /// <summary>
    /// The entropy of a block's bytes, in sixteenths of a bit a byte: Shannon's, from their histogram,
    /// which a Huffman code of the block's literals approaches (when matches leave them alike). Every
    /// fourth byte of a block of 4 KiB or more, two counters a byte so that a run does not chain the
    /// increments: a quarter of the cost, an estimate within a few hundredths of a bit.
    /// </summary>
    public static uint LiteralCost16(byte* source, nuint size)
    {
        if (size == 0)
        {
            return 8 << 4;
        }

        uint* count = stackalloc uint[512];
        new Span<uint>(count, 512).Clear();
        nuint stride = size >= 4096 ? 4u : 1u;
        byte* end = source + size;
        uint samples = 0;
        byte* p = source;
        for (; p + stride < end; p += 2 * stride)
        {
            count[p[0]]++;
            count[256 + p[stride]]++;
            samples += 2;
        }

        for (; p < end; p += stride)
        {
            count[*p]++;
            samples++;
        }

        double total = samples;
        double bits = 0;
        for (int s = 0; s < 256; s++)
        {
            uint c = count[s] + count[256 + s];
            if (c != 0)
            {
                double probability = c / total;
                bits -= probability * Math.Log2(probability);
            }
        }

        return (uint)Math.Round(bits * 16);
    }
}
