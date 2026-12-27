using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace ManagedCompressions.Brotli.Internal;

/// <summary>brotli's <c>BackwardMatch</c>: a distance, and a length with the dictionary word's length code.</summary>
internal struct BackwardMatch
{
    public uint Distance;
    public uint LengthAndCode;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public BackwardMatch(nuint dist, nuint len)
    {
        Distance = (uint)dist;
        LengthAndCode = (uint)(len << 5);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public BackwardMatch(nuint dist, nuint len, nuint lenCode)
    {
        Distance = (uint)dist;
        LengthAndCode = (uint)((len << 5) | (len == lenCode ? 0 : lenCode));
    }

    public readonly nuint Length => LengthAndCode >> 5;

    public readonly nuint LengthCode
    {
        get
        {
            nuint code = LengthAndCode & 31;
            return code != 0 ? code : Length;
        }
    }
}

/// <summary>
/// brotli's <c>HashToBinaryTree</c>, H10 (<c>c/enc/hash_to_binary_tree_inc.h</c>): for each 4-byte hash,
/// a binary tree of the positions sorted by their next 128 bytes, a max-heap by position, which yields
/// every match longer than the last, for qualities 10 and 11.
/// </summary>
internal unsafe partial struct HashToBinaryTree
{
    private const int BucketBits = 17;

    /// <summary>
    /// How many positions ahead a bucket is prefetched, then, once it is there to be read, the node and
    /// the bytes its root points to.
    /// </summary>
    private const int PrefetchBucketAhead = 6;

    private const int PrefetchRootAhead = 2;

    private const int BucketSize = 1 << BucketBits;
    private const int MaxTreeSearchDepth = 64;

    /// <summary>brotli's <c>MAX_TREE_COMP_LENGTH</c>.</summary>
    public const int MaxTreeCompLength = 128;

    /// <summary>brotli's <c>MAX_NUM_MATCHES_H10</c>.</summary>
    public const int MaxNumMatches = 128;

    public const int HashTypeLength = 4;

    public const int StoreLookahead = MaxTreeCompLength;

    private nuint _windowMask;
    private uint* _buckets;
    private uint _invalidPos;
    private uint* _forest;

    private AheadBuffers* _ahead;

    /// <summary>The next position the parser takes of those searched ahead, and the end of them.</summary>
    private int _aheadNext;
    private int _aheadEnd;

    /// <summary>The walks of the batch, those undone since included: they are not in the positions' order.</summary>
    private int _aheadBegun;

    /// <summary>The positions the next batch tries.</summary>
    private int _aheadSize;

    /// <summary>brotli's <c>Initialize</c>, with the forest of <c>HashMemAllocInBytes</c>.</summary>
    public void Initialize(HasherMemory memory, int lgwin, bool oneShot, nuint inputSize)
    {
        nuint numNodes = (nuint)1 << lgwin;
        if (oneShot && inputSize < numNodes)
        {
            numNodes = inputSize;
        }

        _buckets = (uint*)memory.Get(0, sizeof(uint) * BucketSize);
        _forest = (uint*)memory.Get(1, Math.Max(2 * sizeof(uint) * numNodes, 8));
        _windowMask = ((nuint)1 << lgwin) - 1;
        _invalidPos = (uint)(0 - _windowMask);
        InitializeAhead(memory);
    }

    public void Prepare() => new Span<uint>(_buckets, BucketSize).Fill(_invalidPos);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint HashBytes(byte* data) => (Unsafe.ReadUnaligned<uint>(data) * HasherCommon.HashMul32) >> (32 - BucketBits);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly nuint LeftChildIndex(nuint pos) => 2 * (pos & _windowMask);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly nuint RightChildIndex(nuint pos) => (2 * (pos & _windowMask)) + 1;

    /// <summary>
    /// Brings on their way a position's node and its bytes, before the walk that may go through it. The
    /// buckets and the forest are larger than the L1 cache for any input, and past a few hundred KiB than
    /// the L2 one. Any position will do: a prefetch reads nothing and never faults.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly void PrefetchNode(byte* data, uint* forest, nuint ringBufferMask, nuint pos)
    {
        Sse.Prefetch0(forest + LeftChildIndex(pos));
        Sse.Prefetch0(data + (pos & ringBufferMask));
    }

    /// <summary>
    /// brotli's <c>StoreAndFindMatches</c>: the position into its bucket's tree, which is re-rooted there,
    /// and the matches found on the way, each longer than the last; with fewer than 128 bytes left, the
    /// tree is searched and kept as it is.
    /// </summary>
    private BackwardMatch* StoreAndFindMatches(byte* data, nuint curIx, nuint ringBufferMask, nuint maxLength, nuint maxBackward, nuint* bestLen, BackwardMatch* matches)
    {
        nuint curIxMasked = curIx & ringBufferMask;
        nuint maxCompLen = Math.Min(maxLength, MaxTreeCompLength);
        bool shouldRerootTree = maxLength >= MaxTreeCompLength;
        uint key = HashBytes(data + curIxMasked);
        uint* buckets = _buckets;
        uint* forest = _forest;
        nuint prevIx = buckets[key];
        nuint nodeLeft = LeftChildIndex(curIx);
        nuint nodeRight = RightChildIndex(curIx);
        nuint bestLenLeft = 0;
        nuint bestLenRight = 0;
        if (shouldRerootTree)
        {
            buckets[key] = (uint)curIx;
            if (Sse.IsSupported)
            {
                // SAFETY: the tree is only re-rooted 128 bytes before the end of the data at least.
                Sse.Prefetch0(buckets + HashBytes(data + curIxMasked + PrefetchBucketAhead));
                PrefetchNode(data, forest, ringBufferMask, buckets[HashBytes(data + curIxMasked + PrefetchRootAhead)]);
            }
        }

        for (nuint depthRemaining = MaxTreeSearchDepth; ; --depthRemaining)
        {
            nuint backward = curIx - prevIx;
            nuint prevIxMasked = prevIx & ringBufferMask;
            if (backward == 0 || backward > maxBackward || depthRemaining == 0)
            {
                if (shouldRerootTree)
                {
                    forest[nodeLeft] = _invalidPos;
                    forest[nodeRight] = _invalidPos;
                }

                break;
            }

            if (Sse.IsSupported)
            {
                // Both children: which one the walk takes, the bytes compared below tell.
                PrefetchNode(data, forest, ringBufferMask, forest[LeftChildIndex(prevIx)]);
                PrefetchNode(data, forest, ringBufferMask, forest[RightChildIndex(prevIx)]);
            }

            nuint curLen = Math.Min(bestLenLeft, bestLenRight);
            nuint len = curLen + FindMatchLength.WithLimit(data + curIxMasked + curLen, data + prevIxMasked + curLen, maxLength - curLen);
            if (matches != null && len > *bestLen)
            {
                *bestLen = len;
                *matches++ = new BackwardMatch(backward, len);
            }

            if (len >= maxCompLen)
            {
                if (shouldRerootTree)
                {
                    forest[nodeLeft] = forest[LeftChildIndex(prevIx)];
                    forest[nodeRight] = forest[RightChildIndex(prevIx)];
                }

                break;
            }

            if (data[curIxMasked + len] > data[prevIxMasked + len])
            {
                bestLenLeft = len;
                if (shouldRerootTree)
                {
                    forest[nodeLeft] = (uint)prevIx;
                }

                nodeLeft = RightChildIndex(prevIx);
                prevIx = forest[nodeLeft];
            }
            else
            {
                bestLenRight = len;
                if (shouldRerootTree)
                {
                    forest[nodeRight] = (uint)prevIx;
                }

                nodeRight = LeftChildIndex(prevIx);
                prevIx = forest[nodeRight];
            }
        }

        return matches;
    }

    /// <summary>
    /// The nearest of the last positions, less than <paramref name="reach"/> back, with two bytes in common,
    /// and the nearest with more when that is all it has. The bytes of all of them are compared at once.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static BackwardMatch* FindShortMatches(byte* data, nuint ringBufferMask, nuint curIx, nuint maxLength, nuint maxBackward, nuint reach, ref nuint bestLen, BackwardMatch* matches)
    {
        nuint curIxMasked = curIx & ringBufferMask;
        if (!Vector128.IsHardwareAccelerated || curIxMasked < reach || maxBackward < reach)
        {
            return FindShortMatchesOneByOne(data, ringBufferMask, curIx, maxLength, maxBackward, reach, ref bestLen, matches);
        }

        // A bit for each position, the nearest the highest: those with two bytes in common, then with three.
        // SAFETY: the positions are in the ring buffer from its start on, and end before the current one's
        // bytes do, four at least.
        byte* cur = data + curIxMasked;
        ulong two, three;
        if (reach == 16)
        {
            Vector128<byte> same = Vector128.Equals(Vector128.Load(cur - 16), Vector128.Create(cur[0])) & Vector128.Equals(Vector128.Load(cur - 15), Vector128.Create(cur[1]));
            two = (ulong)same.ExtractMostSignificantBits() << 48;
            three = (ulong)(same & Vector128.Equals(Vector128.Load(cur - 14), Vector128.Create(cur[2]))).ExtractMostSignificantBits() << 48;
            two &= ~(1UL << 48);
        }
        else
        {
            Vector256<byte> byte0 = Vector256.Create(cur[0]), byte1 = Vector256.Create(cur[1]), byte2 = Vector256.Create(cur[2]);
            Vector256<byte> far = Vector256.Equals(Vector256.Load(cur - 64), byte0) & Vector256.Equals(Vector256.Load(cur - 63), byte1);
            Vector256<byte> near = Vector256.Equals(Vector256.Load(cur - 32), byte0) & Vector256.Equals(Vector256.Load(cur - 31), byte1);
            two = (far.ExtractMostSignificantBits() | ((ulong)near.ExtractMostSignificantBits() << 32)) & ~1UL;
            far &= Vector256.Equals(Vector256.Load(cur - 62), byte2);
            near &= Vector256.Equals(Vector256.Load(cur - 30), byte2);
            three = far.ExtractMostSignificantBits() | ((ulong)near.ExtractMostSignificantBits() << 32);
        }

        three &= two;
        if (two != 0)
        {
            nuint backward = (nuint)BitOperations.LeadingZeroCount(two) + 1;
            bestLen = FindMatchLength.WithLimit(cur - backward, cur, maxLength);
            *matches++ = new BackwardMatch(backward, bestLen);
            if (bestLen == 2 && three != 0)
            {
                backward = (nuint)BitOperations.LeadingZeroCount(three) + 1;
                bestLen = FindMatchLength.WithLimit(cur - backward, cur, maxLength);
                *matches++ = new BackwardMatch(backward, bestLen);
            }
        }

        return matches;
    }

    /// <summary><see cref="FindShortMatches"/> near the start of the ring buffer or of the data.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static BackwardMatch* FindShortMatchesOneByOne(byte* data, nuint ringBufferMask, nuint curIx, nuint maxLength, nuint maxBackward, nuint reach, ref nuint bestLen, BackwardMatch* matches)
    {
        byte* cur = data + (curIx & ringBufferMask);
        nuint end = Math.Min(Math.Min(reach, curIx), maxBackward + 1);
        for (nuint backward = 1; backward < end && bestLen <= 2; ++backward)
        {
            byte* prev = data + ((curIx - backward) & ringBufferMask);
            if (cur[0] == prev[0] && cur[1] == prev[1])
            {
                nuint len = FindMatchLength.WithLimit(prev, cur, maxLength);
                if (len > bestLen)
                {
                    bestLen = len;
                    *matches++ = new BackwardMatch(backward, len);
                }
            }
        }

        return matches;
    }

    /// <summary>
    /// brotli's <c>FindAllMatches</c>: the matches of increasing lengths at <paramref name="curIx"/>, the
    /// short ones among the last 16 or 64 positions, the tree's, and the static dictionary's.
    /// </summary>
    public nuint FindAllMatches(byte* data, nuint ringBufferMask, nuint curIx, nuint maxLength, nuint maxBackward, nuint dictionaryDistance, int quality, nuint maxDistance, BackwardMatch* matches)
    {
        BackwardMatch* origMatches = matches;
        nuint curIxMasked = curIx & ringBufferMask;
        nuint bestLen = 1;
        nuint reach = quality != 11 ? 16u : 64u;
        if (_aheadNext < _aheadEnd || LookAhead(data, curIx, ringBufferMask, maxLength, reach, Zopfli.MaxZopfliLen(quality)))
        {
            matches = TakeAhead(curIx, ref bestLen, matches);
        }
        else
        {
            matches = FindShortMatches(data, ringBufferMask, curIx, maxLength, maxBackward, reach, ref bestLen, matches);
            if (bestLen < maxLength)
            {
                nuint treeLen = bestLen;
                matches = StoreAndFindMatches(data, curIx, ringBufferMask, maxLength, maxBackward, &treeLen, matches);
                bestLen = treeLen;
            }
        }

        nuint minLen = Math.Max(4, bestLen + 1);
        nuint maxLen = Math.Min(StaticDictionaryLut.MaxStaticDictionaryMatchLen, maxLength);
        if (minLen <= maxLen)
        {
            uint* dictMatches = stackalloc uint[StaticDictionaryLut.MaxStaticDictionaryMatchLen + 1];
            new Span<uint>(dictMatches, StaticDictionaryLut.MaxStaticDictionaryMatchLen + 1).Fill(StaticDictionaryLut.InvalidMatch);
            if (StaticDictionaryLut.FindAllStaticDictionaryMatches(data + curIxMasked, minLen, maxLength, dictMatches))
            {
                for (nuint l = minLen; l <= maxLen; ++l)
                {
                    uint dictId = dictMatches[l];
                    if (dictId < StaticDictionaryLut.InvalidMatch)
                    {
                        nuint distance = dictionaryDistance + (dictId >> 5) + 1;
                        if (distance <= maxDistance)
                        {
                            *matches++ = new BackwardMatch(distance, l, dictId & 31);
                        }
                    }
                }
            }
        }

        return (nuint)(matches - origMatches);
    }

    /// <summary>brotli's <c>Store</c>: the position into the tree; it needs 128 bytes after it.</summary>
    public void Store(byte* data, nuint mask, nuint ix)
    {
        nuint maxBackward = _windowMask - Prefix.WindowGap + 1;
        StoreAndFindMatches(data, ix, mask, MaxTreeCompLength, maxBackward, null, null);
    }

    /// <summary>brotli's <c>StoreRange</c>: every 8th position of a long range, then its last 63.</summary>
    public void StoreRange(byte* data, nuint mask, nuint ixStart, nuint ixEnd)
    {
        if (_aheadNext < _aheadEnd)
        {
            ForgetAhead(_aheadNext);
        }

        nuint i = ixStart;
        nuint j = ixStart;
        if (ixStart + 63 <= ixEnd)
        {
            i = ixEnd - 63;
        }

        if (ixStart + 512 <= i)
        {
            for (; j < i; j += 8)
            {
                Store(data, mask, j);
            }
        }

        for (; i < ixEnd; ++i)
        {
            Store(data, mask, i);
        }
    }

    /// <summary>brotli's <c>StitchToPreviousBlock</c>: the previous block's last 127 positions, which needed this block's bytes.</summary>
    public void StitchToPreviousBlock(nuint numBytes, nuint position, byte* ringBuffer, nuint ringBufferMask)
    {
        if (numBytes >= HashTypeLength - 1 && position >= MaxTreeCompLength)
        {
            nuint iStart = position - MaxTreeCompLength + 1;
            nuint iEnd = Math.Min(position, iStart + numBytes);
            for (nuint i = iStart; i < iEnd; ++i)
            {
                nuint maxBackward = _windowMask - Math.Max(Prefix.WindowGap - 1, position - i);
                StoreAndFindMatches(ringBuffer, i, ringBufferMask, MaxTreeCompLength, maxBackward, null, null);
            }
        }
    }
}
