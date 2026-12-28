using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Xz.Internal;

/// <content>
/// bt4's trees, searched ahead of the encoder, for many positions at a time. In a tree larger than the
/// caches, a walk waits for each node before it knows the next one, some fifteen times a position: half of the
/// time of presets 4 to 9. The encoder looks every position up, or passes over it, which changes the trees
/// alike: what a search finds never depends on what the encoder makes of the matches before it. So the next
/// positions are searched together, their walks a node each in turn: while the others take their steps, the
/// node and the bytes a walk needs next are on their way. No step branches on which way its walk goes, which
/// nothing foretells.
/// </content>
/// <remarks>
/// <para>
/// The walks do not meet: a hash's tree holds the positions of that hash only, and a batch ends before the
/// second position of a hash (<see cref="LookAhead"/>), whose walk starts from the first one's node. What the
/// hashes of two and three bytes find is read before the walks begin, in the order of the positions.
/// </para>
/// <para>
/// A position's node takes the place of that of the position a cycle before it, which the walks of the batch's
/// earlier positions may still visit, and rewrite: the nodes of the batch are made aside, and put in place
/// after its last walk.
/// </para>
/// </remarks>
internal sealed unsafe partial class LzWindow
{
    /// <summary>The positions, in the window and in the cycle, from which the trees are searched ahead: 1 MiB of nodes.</summary>
    private const uint AheadFrom = 1 << 17;

    /// <summary>The most positions searched at a time.</summary>
    private const int AheadMax = 96;

    /// <summary>The fewest a batch tries, once repeated content has cut the ones before it short.</summary>
    private const int AheadMin = 8;

    /// <summary>The steps down the trees a position must take, on average, for a batch to be worth what it costs.</summary>
    private const uint AheadSteps = 3;

    /// <summary>
    /// The positions searched one at a time after a batch not worth it, twice as many after each one more in a
    /// row, up to the most.
    /// </summary>
    private const int AheadRestMin = 64;
    private const int AheadRestMax = 1024;

    /// <summary>The walks under way together: two lines of cache each to wait for, as many as a core asks for at a time.</summary>
    private const int AheadWalks = 24;

    /// <summary>The matches of the positions searched ahead, <see cref="_aheadStride"/> to each.</summary>
    private LzmaMatch[] _aheadMatches = [];
    private int _aheadStride;

    /// <summary>How many matches each position has.</summary>
    private readonly int[] _aheadCounts = new int[AheadMax];

    private readonly uint[] _aheadHashes = GC.AllocateArray<uint>(AheadMax * 3, pinned: true);
    private readonly ulong[] _aheadNodes = GC.AllocateArray<ulong>(AheadMax, pinned: true);
    private readonly TreeWalk[] _treeWalks = GC.AllocateArray<TreeWalk>(AheadMax, pinned: true);

    /// <summary>The next position the encoder takes of those searched ahead, and the end of them.</summary>
    private int _aheadNext;
    private int _aheadEnd;

    /// <summary>The positions the next batch tries.</summary>
    private int _aheadSize;

    /// <summary>The positions left to search one at a time before it, and how many there were after the last batch.</summary>
    private int _aheadRest;
    private int _aheadRested;

    /// <summary>A walk down a tree, between two of its steps.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct TreeWalk
    {
        /// <summary>The link that takes the next node that sorts after the position, then the one for those before it.</summary>
        public uint* After;
        public uint* Before;

        /// <summary>The bytes the position has in common with the last node on either side, in the same order.</summary>
        public uint AfterLen;
        public uint BeforeLen;

        /// <summary>The next node: its position, its links, and the bytes it is known to have in common.</summary>
        public uint* Node;
        public uint Candidate;
        public uint Len;

        public uint Pos;
        public uint Depth;
        public uint LenBest;
        public int Index;

        /// <summary>Where the next match goes.</summary>
        public LzmaMatch* Matches;
    }

    /// <summary>
    /// Whether there are positions searched ahead to take from, once more of them are searched if there are
    /// none. Never during a rest, of which each call counts a position.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsAhead() => _aheadNext < _aheadEnd || (Math.Min(_filled, CyclicSize) >= AheadFrom && (_aheadRest == 0 ? LookAhead() : --_aheadRest < 0));

    /// <summary>The matches of the position at hand, searched ahead: <see cref="Bt4Find"/>'s.</summary>
    private uint TakeAhead(Span<LzmaMatch> matches)
    {
        int i = _aheadNext++;
        int count = _aheadCounts[i];
        _aheadMatches.AsSpan(i * _aheadStride, count).CopyTo(matches);
        MovePos();
        return (uint)count;
    }

    /// <summary>Passes over up to <paramref name="amount"/> of the positions searched ahead; returns how many.</summary>
    private uint SkipAheadOf(uint amount)
    {
        uint count = Math.Min(amount, (uint)(_aheadEnd - _aheadNext));
        _aheadNext += (int)count;
        for (uint i = 0; i < count; i++)
        {
            MovePos();
        }

        return count;
    }

    /// <summary>
    /// Searches the next positions: those the window holds a nice length of bytes from, whose searches more
    /// input would not change, up to the second of a hash. False, nothing changed, when there is none.
    /// </summary>
    private bool LookAhead()
    {
        // Positions the next call of MovePos to normalize them would count from are left to it.
        uint start = ReadPos + Offset;
        long limit = Math.Min((long)Avail - NiceLen, uint.MaxValue - 1 - (long)start);
        if (limit <= 0)
        {
            return false;
        }

        // Each match is longer than the one before it, and beyond the hashes' two a node gives one at most.
        uint tried = (uint)Math.Min(limit, _aheadSize);
        int stride = (int)Math.Min(Depth, MatchLenMax) + 2;
        if (_aheadMatches.Length < AheadMax * stride)
        {
            _aheadMatches = GC.AllocateUninitializedArray<LzmaMatch>(AheadMax * stride, pinned: true);
        }

        _aheadStride = stride;
        uint count, steps;
        fixed (byte* buffer = _buffer)
        fixed (uint* hash = _hash)
        fixed (uint* son = _son)
        fixed (LzmaMatch* matches = _aheadMatches)
        fixed (uint* hashes = _aheadHashes)
        fixed (ulong* nodes = _aheadNodes)
        fixed (TreeWalk* walks = _treeWalks)
        {
            // Where position 0 would be. Not buffer - Offset: past 4 GiB of input the positions have been
            // brought back (Normalize), and Offset with them, below zero: it wraps around in its 32 bits.
            byte* window = buffer + ReadPos - start;
            HashAhead(window + start, tried, hash, hashes);
            count = BeginWalks(window, start, tried, hash, hashes, son, matches, nodes, walks);
            steps = WalkTrees(window, start - CyclicPos, count, son, walks);
            for (uint i = 0; i < count; i++)
            {
                uint slot = CyclicPos + i;
                slot -= slot >= CyclicSize ? CyclicSize : 0;
                Bounds.Range((nint)(slot << 1), 2, _son.Length);
                Unsafe.WriteUnaligned(son + (slot << 1), nodes[i]);
                int index = walks[i].Index;
                _aheadCounts[index] = (int)(walks[i].Matches - (matches + (index * stride)));
            }
        }

        _aheadNext = 0;
        _aheadEnd = (int)count;

        // Repeated content: a batch a hash cut short, or walks that end at their first nodes, on a match of the
        // nice length. There is nothing to wait for then, and a batch costs more than its searches.
        if (steps < AheadSteps * count || count < Math.Min(tried, AheadMin))
        {
            _aheadSize = AheadMin;
            _aheadRested = Math.Clamp(2 * _aheadRested, AheadRestMin, AheadRestMax);
            _aheadRest = _aheadRested;
        }
        else
        {
            _aheadSize = Math.Clamp(2 * (count == tried ? _aheadSize : (int)count), AheadMin, AheadMax);
            _aheadRested = 0;
        }

        return true;
    }

    /// <summary>The entries of the hash table each position has, the last of the three, in a table larger than the caches, prefetched.</summary>
    private void HashAhead(byte* cur, uint count, uint* hash, uint* hashes)
    {
        for (byte* end = cur + count; cur < end; cur++, hashes += 3)
        {
            Hash4(cur, out uint hash2, out uint hash3, out uint hashValue);
            hashes[0] = hash2;
            hashes[1] = Fix3HashSize + hash3;
            hashes[2] = Fix4HashSize + hashValue;
            Prefetch(hash + Fix4HashSize + hashValue);
        }
    }

    /// <summary>
    /// Hashes the positions in, up to the second of a hash, and begins their walks, with the matches the hashes
    /// of two and three bytes give: the start of <see cref="Bt4Find"/>. Returns how many.
    /// </summary>
    private uint BeginWalks(byte* window, uint start, uint tried, uint* hash, uint* hashes, uint* son, LzmaMatch* matches, ulong* nodes, TreeWalk* walk)
    {
        uint origin = start - CyclicPos;
        uint cyclicSize = CyclicSize;
        uint depth = Depth;
        uint lenLimit = NiceLen;
        int stride = _aheadStride;
        uint pos = start;
        for (uint end = start + tried; pos < end; pos++)
        {
            uint hash2 = hashes[0], hash3 = hashes[1], hash4 = hashes[2];
            HashedAt(hash2, hash3, hash4);
            uint candidate = hash[hash4];
            if (candidate >= start)
            {
                break;
            }

            uint delta2 = pos - hash[hash2];
            uint delta3 = pos - hash[hash3];
            InWindow(pos, delta2);
            InWindow(pos, delta3);
            hash[hash2] = pos;
            hash[hash3] = pos;
            hash[hash4] = pos;
            uint* node = NodeOf(son, candidate, origin, cyclicSize);
            Prefetch(node);
            Prefetch(window + candidate);

            byte* cur = window + pos;
            LzmaMatch* next = matches;
            uint lenBest = 3;
            if (delta2 < cyclicSize && *(cur - delta2) == *cur)
            {
                next->Dist = delta2 - 1;
                next->Len = 2;
                next++;
            }

            if (delta2 != delta3 && delta3 < cyclicSize && *(cur - delta3) == *cur)
            {
                next->Dist = delta3 - 1;
                next++;
                delta2 = delta3;
            }

            if (next != matches)
            {
                // A last match of the nice length leaves the walk none to find: it ends as bt_skip_func does.
                uint len = CompareLength(cur, cur - delta2, 2, lenLimit);
                next[-1].Len = len;
                lenBest = Math.Max(len, lenBest);
            }

            walk->After = (uint*)nodes + 1;
            walk->Before = (uint*)nodes;
            walk->AfterLen = 0;
            walk->BeforeLen = 0;
            walk->Node = node;
            walk->Candidate = candidate;
            walk->Len = 0;
            walk->Pos = pos;
            walk->Depth = depth;
            walk->LenBest = lenBest;
            walk->Index = (int)(pos - start);
            walk->Matches = next;
            walk++;
            nodes++;
            hashes += 3;
            matches += stride;
        }

        return pos - start;
    }

    /// <summary>Takes the walks to their ends, <see cref="AheadWalks"/> at a time, a step of each in turn: <c>bt_find_func</c>'s. Returns their steps.</summary>
    private uint WalkTrees(byte* window, uint origin, uint count, uint* son, TreeWalk* walks)
    {
        uint cyclicSize = CyclicSize;
        uint lenLimit = NiceLen;
        nuint first = 0;
        nuint steps = 0;
        while (first < count)
        {
            // The walks done, those under way, those to begin.
            nuint last = Math.Min(first + AheadWalks, count);
            steps += last - first;
            for (nuint i = first; i < last; i++)
            {
                TreeWalk* walk = walks + i;
                uint candidate = walk->Candidate;
                uint* node = walk->Node;
                uint delta = walk->Pos - candidate;
                if (walk->Depth-- == 0 || delta >= cyclicSize)
                {
                    *walk->After = 0;
                    *walk->Before = 0;
                }
                else
                {
                    // SAFETY: a candidate less than the cycle back is a position the window filled, whose node
                    // the table has, grown with the positions (Grow); its bytes and the position's lie in the
                    // window, which keeps CompareExtra bytes after the input: a read of eight that starts
                    // below the nice length ends within them.
                    Bounds.Range((nint)(node - son), 2, _son.Length);
                    InWindow(walk->Pos, delta);
                    byte* pb = window + candidate;
                    byte* cur = window + walk->Pos;
                    uint len = walk->Len;
                    ulong differ = Unsafe.ReadUnaligned<ulong>(pb + len) ^ Unsafe.ReadUnaligned<ulong>(cur + len);
                    len = differ != 0
                        ? len + ((uint)BitOperations.TrailingZeroCount(differ) >> 3)
                        : CompareLength(pb, cur, len + sizeof(ulong), lenLimit);
                    if (len > walk->LenBest)
                    {
                        len = Math.Min(len, lenLimit);
                        if (len > walk->LenBest)
                        {
                            walk->LenBest = len;
                            walk->Matches->Len = len;
                            walk->Matches->Dist = delta - 1;
                            walk->Matches++;
                        }
                    }

                    if (len < lenLimit)
                    {
                        // The side of the position the node is on, 1 if before it: an index rather than a branch.
                        nuint side = (uint)(pb[len] - cur[len]) >> 31;
                        uint** links = &walk->After;
                        uint* lens = &walk->AfterLen;
                        *links[side] = candidate;
                        links[side] = node + side;
                        lens[side] = len;
                        candidate = node[side];
                        node = NodeOf(son, candidate, origin, cyclicSize);
                        len = Least(lens[0], lens[1]);
                        walk->Candidate = candidate;
                        walk->Node = node;
                        walk->Len = len;
                        Prefetch(node);
                        Prefetch(window + candidate + len);
                        continue;
                    }

                    *walk->Before = node[0];
                    *walk->After = node[1];
                }

                // Done: the first walk under way, a step ahead of those from here on, takes its place.
                (*walk, walks[first]) = (walks[first], *walk);
                first++;
            }
        }

        return (uint)steps;
    }

    /// <summary>
    /// The links of <paramref name="candidate"/>, the cycle at zero at <paramref name="origin"/> or a cycle
    /// before it. For one out of the window, an address only good to prefetch from.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint* NodeOf(uint* son, uint candidate, uint origin, uint cyclicSize)
    {
        uint slot = candidate - origin;
        slot += (uint)((int)slot >> 31) & cyclicSize;
        return son + ((nuint)slot << 1);
    }

    /// <summary>The lesser of two lengths, without a branch: the compiler makes one of <see cref="Math.Min(uint, uint)"/> in a loop.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Least(uint a, uint b) => b + ((a - b) & (uint)((int)(a - b) >> 31));

    /// <summary>Brings a line of cache on its way. Any address will do: a prefetch never faults. Nothing on Arm64, where .NET has none.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Prefetch(void* address)
    {
        if (Sse.IsSupported)
        {
            Sse.Prefetch0(address);
        }
    }
}
