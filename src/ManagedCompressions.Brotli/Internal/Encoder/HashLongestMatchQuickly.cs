using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace ManagedCompressions.Brotli.Internal;

/// <summary>The parameters of a <see cref="HashLongestMatchQuickly{TParams}"/>, brotli's template parameters.</summary>
internal interface IQuicklyParams
{
    static abstract int BucketBits { get; }

    static abstract int BucketSweepBits { get; }

    static abstract int HashLen { get; }

    static abstract bool UseDictionary { get; }

    /// <summary>Whether an input's positions go past the last one's in the table, rather than in a cleared one.</summary>
    static virtual bool Continues => false;

    /// <summary>Whether a slot has, above its position, a tag of the four bytes there.</summary>
    static virtual bool Tagged => false;
}

/// <summary>
/// The parameters of <typeparamref name="TParams"/>, for small inputs that come in one piece: clearing the table
/// takes as long as a third of the compression of a page, telling the inputs' positions apart a few percent.
/// </summary>
internal struct Small<TParams> : IQuicklyParams
    where TParams : struct, IQuicklyParams
{
    /// <summary>The largest of them.</summary>
    public const int MaxInputSize = 1 << 14;

    public static int BucketBits => TParams.BucketBits;

    public static int BucketSweepBits => TParams.BucketSweepBits;

    public static int HashLen => TParams.HashLen;

    public static bool UseDictionary => TParams.UseDictionary;

    public static bool Continues => true;
}

/// <summary>
/// The parameters of <typeparamref name="TParams"/>, whose hashes have several slots, with tags in them: a match
/// takes four bytes at least, so a candidate whose tag is not the position's is passed over without reading the
/// window, where most candidates would be a cache miss for nothing. For contents past the caches: within them,
/// the tags cost more than the reads.
/// </summary>
internal struct Tagged<TParams> : IQuicklyParams
    where TParams : struct, IQuicklyParams
{
    public static int BucketBits => TParams.BucketBits;

    public static int BucketSweepBits => TParams.BucketSweepBits;

    public static int HashLen => TParams.HashLen;

    public static bool UseDictionary => TParams.UseDictionary;

    static bool IQuicklyParams.Tagged => true;
}

/// <summary>Quality 2's hasher.</summary>
internal struct H2 : IQuicklyParams
{
    public static int BucketBits => 16;

    public static int BucketSweepBits => 0;

    public static int HashLen => 5;

    public static bool UseDictionary => true;
}

/// <summary>Quality 3's hasher.</summary>
internal struct H3 : IQuicklyParams
{
    public static int BucketBits => 16;

    public static int BucketSweepBits => 1;

    public static int HashLen => 5;

    public static bool UseDictionary => false;
}

/// <summary>Quality 4's hasher.</summary>
internal struct H4 : IQuicklyParams
{
    public static int BucketBits => 17;

    public static int BucketSweepBits => 2;

    public static int HashLen => 5;

    public static bool UseDictionary => true;
}

/// <summary>Quality 4's hasher for inputs of 1 MiB and more.</summary>
internal struct H54 : IQuicklyParams
{
    public static int BucketBits => 20;

    public static int BucketSweepBits => 2;

    public static int HashLen => 7;

    public static bool UseDictionary => false;
}

/// <summary>
/// brotli's <c>HashLongestMatchQuickly</c> (<c>c/enc/hash_longest_match_quickly_inc.h</c>): a table of
/// the last position of each hash, swept over a few neighbouring buckets.
/// </summary>
internal unsafe struct HashLongestMatchQuickly<TParams> : IHasher
    where TParams : struct, IQuicklyParams
{
    private static int BucketSize => 1 << TParams.BucketBits;

    private static uint BucketMask => (uint)BucketSize - 1;

    private static int BucketSweep => 1 << TParams.BucketSweepBits;

    private static uint BucketSweepMask => ((uint)BucketSweep - 1) << 3;

    private uint* _buckets;
    private nuint _dictNumLookups;
    private nuint _dictNumMatches;

    // What the table adds to this input's positions, with Continues.
    private nuint _origin;

    // With Tagged: the bits of a slot's position, the furthest back a slot is let be, further than any window
    // reaches, and the position at which they were last brought back there. The distance to a slot's position is
    // then known from its low bits: a block is no longer than Far, so it stays below four times Far.
    private const uint PositionMask = (1u << 26) - 1;
    private const uint Far = 1u << 24;
    private nuint _lastSweep;
    private bool _unwritten;

    public static int HashTypeLength => 8;

    public static int StoreLookahead => 8;

    /// <summary>The bytes of the table.</summary>
    public static nuint AllocSize => (nuint)(sizeof(uint) * BucketSize);

    /// <summary>brotli's <c>Initialize</c>, and <c>HasherSetup</c>'s counters.</summary>
    public void Initialize(HasherMemory memory)
    {
        _buckets = (uint*)memory.QuickTable(AllocSize);
        _dictNumLookups = 0;
        _dictNumMatches = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint HashBytes(byte* data) => HashBytes(Unsafe.ReadUnaligned<ulong>(data));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint HashBytes(ulong bytes) =>
        (uint)(((bytes << (64 - (8 * TParams.HashLen))) * HasherCommon.HashMul64) >> (64 - TParams.BucketBits));

    /// <summary>The slot of the position <paramref name="ix"/>, whose first bytes are <paramref name="bytes"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint TaggedSlot(ulong bytes, nuint ix) =>
        (((uint)bytes * HasherCommon.HashMul32) & ~PositionMask) | ((uint)ix & PositionMask);

    private readonly nuint Origin
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => TParams.Continues ? _origin : 0;
    }

    /// <summary>
    /// brotli clears the table for each input, or, for a small one, the slots its positions hash to. With
    /// <see cref="IQuicklyParams.Continues"/>, an input stores its positions past those of the one before, wherever
    /// they are, and <see cref="Position"/> reads any lower one as brotli reads a cleared slot.
    /// </summary>
    public void Prepare(HasherMemory memory, bool oneShot, nuint inputSize, byte* data)
    {
        uint* buckets = _buckets;
        _origin = 0;
        if (TParams.Tagged)
        {
            // Written by StitchToPreviousBlock, which knows the position.
            memory.ForgetQuickTable();
            _unwritten = true;
            return;
        }

        if (!TParams.Continues)
        {
            memory.ForgetQuickTable();
            new Span<uint>(buckets, BucketSize).Clear();
            return;
        }

        if (memory.TryContinueQuickTable(AllocSize, inputSize, out nuint origin))
        {
            _origin = origin;
            return;
        }

        if (inputSize <= (nuint)BucketSize >> 5 && !memory.IsWorthClearing(AllocSize, inputSize))
        {
            for (nuint i = 0; i < inputSize; ++i)
            {
                uint key = HashBytes(data + i);
                if (BucketSweep == 1)
                {
                    buckets[key] = 0;
                }
                else
                {
                    for (uint j = 0; j < BucketSweep; ++j)
                    {
                        buckets[(key + (j << 3)) & BucketMask] = 0;
                    }
                }
            }

            return;
        }

        new Span<uint>(buckets, BucketSize).Clear();
        memory.StartQuickTable(AllocSize, inputSize);
    }

    /// <summary>The position a slot holds: 0, as in a cleared one, when it is another input's.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nuint Position(uint slot, nuint origin)
    {
        if (!TParams.Continues)
        {
            return slot;
        }

        // Without a branch, which other inputs' positions would make a coin toss.
        long position = (long)slot - (long)origin;
        return (nuint)(position & ~(position >> 63));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Store(byte* data, nuint mask, nuint ix)
    {
        ulong bytes = Unsafe.ReadUnaligned<ulong>(data + (ix & mask));
        uint key = HashBytes(bytes);
        uint slot = TParams.Tagged ? TaggedSlot(bytes, ix) : (uint)(ix + Origin);
        if (BucketSweep == 1)
        {
            _buckets[key] = slot;
        }
        else
        {
            uint off = (uint)ix & BucketSweepMask;
            _buckets[(key + off) & BucketMask] = slot;
        }
    }

    // The lines of the position's slots, the first ones a search reads, for the large tables: 512 KiB for H4,
    // which shares the L2 cache with the window and the commands, 4 MiB for H54.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Prefetch(byte* data, nuint mask, nuint ix)
    {
        if (Sse.IsSupported && TParams.BucketBits >= 17)
        {
            uint key = HashBytes(data + (ix & mask));
            Sse.Prefetch0(_buckets + key);
            if (BucketSweep > 1)
            {
                Sse.Prefetch0(_buckets + ((key + ((uint)(BucketSweep - 1) << 3)) & BucketMask));
            }
        }
    }

    public void StoreRange(byte* data, nuint mask, nuint ixStart, nuint ixEnd)
    {
        for (nuint i = ixStart; i < ixEnd; ++i)
        {
            Store(data, mask, i);
        }
    }

    public void StitchToPreviousBlock(nuint numBytes, nuint position, byte* ringBuffer, nuint ringBufferMask)
    {
        if (TParams.Tagged)
        {
            SweepSlots(numBytes, position, ringBuffer);
        }

        if (numBytes >= (nuint)HashTypeLength - 1 && position >= 3)
        {
            Store(ringBuffer, ringBufferMask, position - 3);
            Store(ringBuffer, ringBufferMask, position - 2);
            Store(ringBuffer, ringBufferMask, position - 1);
        }
    }

    /// <summary>
    /// The slots before the block at <paramref name="position"/>: cleared for a new input, which in brotli
    /// makes a slot the input's first position, or, now and then, those too far back brought back to
    /// <see cref="Far"/>, past any window still.
    /// </summary>
    private void SweepSlots(nuint numBytes, nuint position, byte* ringBuffer)
    {
        if (_unwritten)
        {
            // Without the first four bytes, there is no search and nothing to store yet.
            if (position + numBytes >= sizeof(uint))
            {
                uint slot = position < Far ? TaggedSlot(Unsafe.ReadUnaligned<uint>(ringBuffer), 0) : (uint)(position - Far) & PositionMask;
                new Span<uint>(_buckets, BucketSize).Fill(slot);
                _unwritten = false;
                _lastSweep = position;
            }
        }
        else if (position - _lastSweep >= Far)
        {
            Vector256<uint> far = Vector256.Create(Far);
            Vector256<uint> mask = Vector256.Create(PositionMask);
            Vector256<uint> now = Vector256.Create((uint)position);
            for (uint* slots = _buckets; slots < _buckets + BucketSize; slots += Vector256<uint>.Count)
            {
                Vector256<uint> slot = Vector256.Load(slots);
                Vector256<uint> distance = Vector256.Min((now - slot) & mask, far);
                (Vector256.AndNot(slot, mask) | ((now - distance) & mask)).Store(slots);
            }

            _lastSweep = position;
        }
    }

    public void PrepareDistanceCache(int* distanceCache)
    {
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void FindLongestMatch(byte* data, nuint ringBufferMask, int* distanceCache, nuint curIx, nuint maxLength, nuint maxBackward, nuint dictionaryDistance, nuint maxDistance, ref HasherSearchResult result)
    {
        uint* buckets = _buckets;
        nuint origin = Origin;
        nuint bestLenIn = result.Len;
        nuint curIxMasked = curIx & ringBufferMask;
        Prefetch(data, ringBufferMask, curIx + 1);
        int compareChar = data[curIxMasked + bestLenIn];
        ulong curBytes = Unsafe.ReadUnaligned<ulong>(data + curIxMasked);
        nuint key = HashBytes(curBytes);
        uint curSlot = TParams.Tagged ? TaggedSlot(curBytes, curIx) : (uint)(curIx + origin);
        nuint keyOut = 0;
        nuint minScore = result.Score;
        nuint bestScore = result.Score;
        nuint bestLen = bestLenIn;
        nuint cachedBackward = (nuint)(nint)distanceCache[0];
        nuint prevIx = curIx - cachedBackward;
        result.LenCodeDelta = 0;
        if (prevIx < curIx)
        {
            prevIx &= (uint)ringBufferMask;
            if (compareChar == data[prevIx + bestLen])
            {
                nuint len = FindMatchLength.WithLimit(data + prevIx, data + curIxMasked, maxLength);
                if (len >= 4)
                {
                    nuint score = HasherCommon.BackwardReferenceScoreUsingLastDistance(len);
                    if (bestScore < score)
                    {
                        result.Len = len;
                        result.Distance = cachedBackward;
                        result.Score = score;
                        if (BucketSweep == 1)
                        {
                            buckets[key] = curSlot;
                            return;
                        }

                        bestLen = len;
                        bestScore = score;
                        compareChar = data[curIxMasked + len];
                    }
                }
            }
        }

        if (BucketSweep == 1)
        {
            prevIx = Position(buckets[key], origin);
            buckets[key] = curSlot;
            nuint backward = curIx - prevIx;
            prevIx &= (uint)ringBufferMask;
            if (compareChar != data[prevIx + bestLenIn])
            {
                return;
            }

            if (backward == 0 || backward > maxBackward)
            {
                return;
            }

            nuint len = FindMatchLength.WithLimit(data + prevIx, data + curIxMasked, maxLength);
            if (len >= 4)
            {
                nuint score = HasherCommon.BackwardReferenceScore(len, backward);
                if (bestScore < score)
                {
                    result.Len = len;
                    result.Distance = backward;
                    result.Score = score;
                    return;
                }
            }
        }
        else
        {
            keyOut = (key + ((curIx & BucketSweepMask) >> 3 << 3)) & BucketMask;
            for (nuint i = 0; i < (nuint)BucketSweep << 3; i += 8)
            {
                uint slot = buckets[(key + i) & BucketMask];
                if (TParams.Tagged)
                {
                    if ((slot ^ curSlot) > PositionMask)
                    {
                        continue;
                    }

                    prevIx = curIx - ((curSlot - slot) & PositionMask);
                }
                else
                {
                    prevIx = Position(slot, origin);
                }

                if (compareChar != data[(prevIx & ringBufferMask) + bestLen])
                {
                    continue;
                }

                nuint backward = curIx - prevIx;
                prevIx &= ringBufferMask;
                if (backward == 0 || backward > maxBackward)
                {
                    continue;
                }

                nuint len = FindMatchLength.WithLimit(data + prevIx, data + curIxMasked, maxLength);
                if (len >= 4)
                {
                    nuint score = HasherCommon.BackwardReferenceScore(len, backward);
                    if (bestScore < score)
                    {
                        bestLen = len;
                        result.Len = len;
                        compareChar = data[curIxMasked + len];
                        bestScore = score;
                        result.Score = score;
                        result.Distance = backward;
                    }
                }
            }
        }

        if (TParams.UseDictionary && minScore == result.Score)
        {
            HasherCommon.SearchInStaticDictionary(ref _dictNumLookups, ref _dictNumMatches, data + curIxMasked, maxLength, dictionaryDistance, maxDistance, ref result, shallow: true);
        }

        if (BucketSweep != 1)
        {
            buckets[keyOut] = curSlot;
        }
    }
}
