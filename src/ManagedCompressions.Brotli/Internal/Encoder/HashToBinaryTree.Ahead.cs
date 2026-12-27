using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace ManagedCompressions.Brotli.Internal;

/// <content>
/// The trees searched ahead of the parser, for many positions at a time. In a tree larger than the caches, a
/// walk waits for each node before it knows the next one: more than half of the time of quality 10. What a
/// search finds does not depend on what the parser makes of the matches before it, but for the copies long
/// enough to be taken without a look at the positions they cover. So the next positions are searched
/// together, their walks a node each in turn: while the others take their steps, the node and the bytes a walk
/// needs next are on their way. No step branches on which way its walk goes, which nothing foretells.
/// </content>
/// <remarks>
/// <para>
/// The walks do not meet: a hash's tree holds the positions of that hash only, and a batch ends before the
/// second position of a hash, whose walk starts from the first one's node.
/// </para>
/// <para>
/// A position's node takes the place of that of the position a window before it, which the walks of the batch's
/// earlier positions may still visit, and rewrite: the nodes are made aside, and put in place as the parser
/// takes the positions.
/// </para>
/// <para>
/// The positions a long copy covers are not searched, and few of them stored: the walks of those searched ahead
/// are undone. A walk writes one link of each node it goes through, over that to the next one: its steps, kept,
/// tell what was there.
/// </para>
/// </remarks>
internal unsafe partial struct HashToBinaryTree
{
    /// <summary>The positions, in the window and before the one at hand, from which the trees are searched ahead: 1 MiB of nodes.</summary>
    public const int AheadFrom = 1 << 17;

    /// <summary>The most positions searched at a time.</summary>
    private const int AheadMax = 128;

    /// <summary>The fewest a batch tries, once repeated content has cut the ones before it short.</summary>
    private const int AheadMin = 8;

    /// <summary>The walks under way together: two lines of cache each to wait for, as many as a core asks for at a time.</summary>
    private const int AheadWalks = 24;

    /// <summary>The matches a position may have but for the dictionary's: one a step, and the two among the last positions.</summary>
    private const int AheadStride = MaxTreeSearchDepth + 3;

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

        /// <summary>The next node: its position, and the bytes it is known to have in common.</summary>
        public uint Candidate;
        public uint Len;

        public uint Pos;
        public uint LenBest;
        public uint MaxBackward;
        public uint MaxLength;

        /// <summary>The tree's root before the walk, and its bucket.</summary>
        public uint Root;
        public uint Key;

        public int Index;
        public int Steps;

        /// <summary>Where the next match goes.</summary>
        public BackwardMatch* Matches;
    }

    /// <summary>What a batch needs, in the hasher's memory.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct AheadBuffers
    {
        public fixed uint Hashes[AheadMax];
        public fixed ulong Nodes[AheadMax];
        public fixed int Counts[AheadMax];
        public fixed uint BestLens[AheadMax];

        /// <summary>The links each walk rewrote, but for the last two: twice the node, and its side.</summary>
        public fixed uint Links[AheadMax * MaxTreeSearchDepth];
        public fixed ulong Matches[AheadMax * AheadStride];
        public fixed ulong Walks[AheadMax * 9];
    }

    private readonly TreeWalk* Walks => (TreeWalk*)_ahead->Walks;

    private readonly BackwardMatch* AheadMatches(int index) => (BackwardMatch*)_ahead->Matches + (index * AheadStride);

    private void InitializeAhead(HasherMemory memory)
    {
        _ahead = (AheadBuffers*)memory.Get(2, (nuint)sizeof(AheadBuffers));
        _aheadNext = 0;
        _aheadEnd = 0;
        _aheadBegun = 0;
        _aheadSize = AheadMax;
    }

    /// <summary>The matches of the position at hand, searched ahead; its node goes in place.</summary>
    private BackwardMatch* TakeAhead(nuint curIx, ref nuint bestLen, BackwardMatch* matches)
    {
        int i = _aheadNext++;
        int count = _ahead->Counts[i];
        new ReadOnlySpan<BackwardMatch>(AheadMatches(i), count).CopyTo(new Span<BackwardMatch>(matches, count));
        bestLen = _ahead->BestLens[i];
        Unsafe.WriteUnaligned(_forest + LeftChildIndex(curIx), _ahead->Nodes[i]);
        return matches + count;
    }

    /// <summary>
    /// Searches the next positions: up to the second of a hash, or to a copy longer than
    /// <paramref name="longCopy"/>, which covers those after it. False, nothing changed, when there is none.
    /// </summary>
    private bool LookAhead(byte* data, nuint curIx, nuint ringBufferMask, nuint maxLength, nuint reach, nuint longCopy)
    {
        if (maxLength < longCopy + AheadMin || Math.Min(curIx, _windowMask) < AheadFrom)
        {
            return false;
        }

        nuint tried = Math.Min(maxLength - longCopy, (nuint)_aheadSize);
        int count = BeginWalks(data, curIx, ringBufferMask, maxLength, reach, longCopy, tried);
        if (count == 0)
        {
            return false;
        }

        WalkTrees(data, ringBufferMask, (nuint)count);
        int end = count;
        for (TreeWalk* walk = Walks, last = walk + count; walk < last; walk++)
        {
            int index = walk->Index;
            _ahead->Counts[index] = (int)(walk->Matches - AheadMatches(index));
            _ahead->BestLens[index] = walk->LenBest;
            if (walk->LenBest > longCopy)
            {
                end = Math.Min(end, index + 1);
            }
        }

        _aheadNext = 0;
        _aheadEnd = count;
        _aheadBegun = count;
        if (end < count)
        {
            ForgetAhead(end);
        }

        _aheadSize = Math.Clamp(2 * (count == (int)tried ? _aheadSize : count), AheadMin, AheadMax);
        return true;
    }

    /// <summary>Hashes the positions in, up to the second of a hash, and begins their walks. Returns how many.</summary>
    private int BeginWalks(byte* data, nuint start, nuint ringBufferMask, nuint maxLength, nuint reach, nuint longCopy, nuint tried)
    {
        uint* buckets = _buckets;
        uint* forest = _forest;
        uint* hashes = _ahead->Hashes;
        for (nuint i = 0; i < tried; i++)
        {
            uint key = HashBytes(data + ((start + i) & ringBufferMask));
            hashes[i] = key;
            Prefetch(buckets + key);
        }

        nuint maxBackwardLimit = _windowMask - Prefix.WindowGap + 1;
        uint* nodes = (uint*)_ahead->Nodes;
        TreeWalk* walk = Walks;
        nuint count = 0;
        while (count < tried)
        {
            nuint pos = start + count;
            uint key = hashes[count];
            uint candidate = buckets[key];
            if (candidate - (uint)start < (uint)count)
            {
                break;
            }

            nuint maxBackward = Math.Min(pos, maxBackwardLimit);
            BackwardMatch* first = AheadMatches((int)count);
            nuint bestLen = 1;
            BackwardMatch* next = FindShortMatches(data, ringBufferMask, pos, maxLength - count, maxBackward, reach, ref bestLen, first);
            if (bestLen == maxLength - count)
            {
                // A copy to the end of the block: its position is not stored.
                break;
            }

            buckets[key] = (uint)pos;
            Prefetch(forest + LeftChildIndex(candidate));
            Prefetch(data + (candidate & ringBufferMask));
            walk->After = nodes + 1;
            walk->Before = nodes;
            walk->AfterLen = 0;
            walk->BeforeLen = 0;
            walk->Candidate = candidate;
            walk->Len = 0;
            walk->Pos = (uint)pos;
            walk->LenBest = (uint)bestLen;
            walk->MaxBackward = (uint)maxBackward;
            walk->MaxLength = (uint)(maxLength - count);
            walk->Root = candidate;
            walk->Key = key;
            walk->Index = (int)count;
            walk->Steps = 0;
            walk->Matches = next;
            walk++;
            nodes += 2;
            count++;
            if (bestLen > longCopy)
            {
                break;
            }
        }

        return (int)count;
    }

    /// <summary>Takes the walks to their ends, <see cref="AheadWalks"/> at a time, a step of each in turn: <see cref="StoreAndFindMatches"/>'s.</summary>
    private readonly void WalkTrees(byte* data, nuint ringBufferMask, nuint count)
    {
        uint* forest = _forest;
        nuint windowMask = _windowMask;
        uint* allLinks = _ahead->Links;
        TreeWalk* walks = Walks;
        nuint first = 0;
        while (first < count)
        {
            // The walks done, those under way, those to begin.
            nuint last = Math.Min(first + AheadWalks, count);
            for (nuint i = first; i < last; i++)
            {
                TreeWalk* walk = walks + i;
                uint candidate = walk->Candidate;
                uint delta = walk->Pos - candidate;
                // A distance of none ends a walk too, as brotli's: less one, it is past any window.
                if (delta - 1 >= walk->MaxBackward || walk->Steps == MaxTreeSearchDepth)
                {
                    *walk->After = _invalidPos;
                    *walk->Before = _invalidPos;
                }
                else
                {
                    // SAFETY: a position no further back than the window has its node in the forest and its
                    // bytes in the ring buffer. The compared bytes end before the position's data does: eight
                    // past the 128 a step may start from, where the batch's positions have more left.
                    nuint slot = 2 * (candidate & windowMask);
                    byte* pb = data + (candidate & ringBufferMask);
                    byte* cur = data + (walk->Pos & ringBufferMask);
                    nuint len = walk->Len;
                    ulong differ = Unsafe.ReadUnaligned<ulong>(pb + len) ^ Unsafe.ReadUnaligned<ulong>(cur + len);
                    len = differ != 0
                        ? len + ((nuint)BitOperations.TrailingZeroCount(differ) >> 3)
                        : len + FindMatchLength.WithLimit(pb + len, cur + len, walk->MaxLength - len);
                    if (len > walk->LenBest)
                    {
                        walk->LenBest = (uint)len;
                        *walk->Matches++ = new BackwardMatch(delta, len);
                    }

                    if (len < MaxTreeCompLength)
                    {
                        // The side of the position the node is on, 1 if before it: an index rather than a branch.
                        nuint side = (uint)(pb[len] - cur[len]) >> 31;
                        uint** links = &walk->After;
                        uint* lens = &walk->AfterLen;
                        *links[side] = candidate;
                        links[side] = forest + slot + side;
                        lens[side] = (uint)len;
                        candidate = forest[slot + side];
                        allLinks[(walk->Index * MaxTreeSearchDepth) + walk->Steps++] = (uint)(slot + side);
                        uint known = Least(lens[0], lens[1]);
                        walk->Candidate = candidate;
                        walk->Len = known;
                        Prefetch(forest + (2 * (candidate & windowMask)));
                        Prefetch(data + (candidate & ringBufferMask) + known);
                        continue;
                    }

                    *walk->Before = forest[slot];
                    *walk->After = forest[slot + 1];
                }

                // Done: the first walk under way, a step ahead of those from here on, takes its place.
                (*walk, walks[first]) = (walks[first], *walk);
                first++;
            }
        }
    }

    /// <summary>Undoes the walks of the positions searched ahead from <paramref name="from"/> on: a long copy covers them.</summary>
    /// <remarks>
    /// <see cref="WalkTrees"/> leaves the walks in the order they ended: all of the batch are looked through,
    /// but for those a first call undid. One left in place would keep in its tree a position whose node is
    /// never written, and holds whatever the memory did.
    /// </remarks>
    private void ForgetAhead(int from)
    {
        for (TreeWalk* walk = Walks, last = walk + _aheadBegun; walk < last; walk++)
        {
            if (walk->Index < from || walk->Index >= _aheadEnd)
            {
                continue;
            }

            // Each link went to the next node of the walk, the last one to where it ended.
            uint* links = _ahead->Links + (walk->Index * MaxTreeSearchDepth);
            uint next = walk->Candidate;
            for (int i = walk->Steps - 1; i >= 0; i--)
            {
                _forest[links[i]] = next;
                next = walk->Pos - ((walk->Pos - (links[i] >> 1)) & (uint)_windowMask);
            }

            _buckets[walk->Key] = walk->Root;
        }

        _aheadEnd = from;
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
