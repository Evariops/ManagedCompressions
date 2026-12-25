using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;

namespace ManagedCompressions.Brotli.Internal;

/// <summary>The hash a position's bucket is found by.</summary>
internal interface IBucketHash
{
    /// <summary>The bytes the hash reads, as brotli counts them: its searches and stores stop that many before the end.</summary>
    static abstract int Length { get; }

    /// <summary>The bucket of the eight bytes at a position, of <c>1 &lt;&lt; (32 - shift)</c> for H5's and of 32768 for H6's.</summary>
    static abstract nuint Bucket(ulong bytes, int shift);
}

/// <summary>H5's, of four bytes.</summary>
internal readonly struct FourByteHash : IBucketHash
{
    public static int Length => 4;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nuint Bucket(ulong bytes, int shift) => ((uint)bytes * HasherCommon.HashMul32) >> shift;
}

/// <summary>H6's, of five bytes read eight at a time.</summary>
internal readonly struct FiveByteHash : IBucketHash
{
    public static int Length => 8;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nuint Bucket(ulong bytes, int shift) => (nuint)((bytes * (HasherCommon.HashMul64 << (64 - (5 * 8)))) >> (64 - 15));
}

/// <summary>
/// brotli's <c>HashLongestMatch</c>, H5 (<c>c/enc/hash_longest_match_inc.h</c>), and
/// <c>HashLongestMatch64</c>, H6 (<c>c/enc/hash_longest_match64_inc.h</c>), for inputs of 1 MiB and more:
/// buckets of the last positions of each hash, in rings of <c>1 &lt;&lt; block_bits</c>, and the distance
/// cache's candidates.
/// </summary>
/// <remarks>
/// <para>
/// brotli reads the bytes of every candidate of the bucket, 16 to 256 of them, each somewhere in the window.
/// Once this is past the caches, most of a search waits for them, though the greater part only shares the
/// bucket, whose hash is of 14 or 15 bits, and most of the others are too short to be better than the best
/// match. A content that long goes on, from the same buckets, with a tag of the bytes beside each position
/// (<see cref="BucketTags"/>): a bucket's tags are compared all at once, and few candidates are left to read.
/// </para>
/// <para>
/// The matches are brotli's: a tag only refuses a candidate that differs within its first four bytes, or
/// within the bytes a better match needs.
/// </para>
/// </remarks>
internal unsafe struct HashLongestMatch<THash, TTags> : IHasher
    where THash : struct, IBucketHash
    where TTags : struct, IBucketTags
{
    private nuint _bucketSize;
    private nuint _blockSize;
    private int _hashShift;
    private uint _blockMask;
    private int _blockBits;
    private int _numLastDistancesToCheck;
    private ushort* _num;
    private uint* _buckets;
    private ushort* _tags;
    private nuint _dictNumLookups;
    private nuint _dictNumMatches;

    public static int HashTypeLength => THash.Length;

    public static int StoreLookahead => THash.Length;

    public void Initialize(HasherMemory memory, int bucketBits, int blockBits, int numLastDistancesToCheck)
    {
        _hashShift = 32 - bucketBits;
        _bucketSize = (nuint)1 << bucketBits;
        _blockSize = (nuint)1 << blockBits;
        _blockMask = (uint)(_blockSize - 1);
        _blockBits = blockBits;
        _numLastDistancesToCheck = numLastDistancesToCheck;
        _num = (ushort*)memory.Get(0, sizeof(ushort) * _bucketSize);
        _buckets = (uint*)memory.Get(1, sizeof(uint) * _bucketSize * _blockSize);
        _tags = TTags.Enabled ? (ushort*)memory.Get(2, sizeof(ushort) * _bucketSize * _blockSize) : null;
        _dictNumLookups = 0;
        _dictNumMatches = 0;
    }

    /// <summary>
    /// Goes on from <paramref name="untagged"/>, which has the same buckets: its positions, with their tags, and
    /// its counts of the static dictionary's searches.
    /// </summary>
    public void TakeOver(in HashLongestMatch<THash, NoBucketTags> untagged, HasherMemory memory, byte* data, nuint mask)
    {
        Initialize(memory, 32 - untagged._hashShift, untagged._blockBits, untagged._numLastDistancesToCheck);
        _dictNumLookups = untagged._dictNumLookups;
        _dictNumMatches = untagged._dictNumMatches;
        for (nuint key = 0; key < _bucketSize; ++key)
        {
            uint* bucket = _buckets + (key << _blockBits);
            ushort* tags = _tags + (key << _blockBits);
            for (nuint i = Math.Min(_num[key], _blockSize); i > 0;)
            {
                --i;
                tags[i] = EntryTag(data, mask, bucket[i]);
            }
        }
    }

    private static ushort EntryTag(byte* data, nuint mask, nuint ix) => BucketTags.Of(Unsafe.ReadUnaligned<ulong>(data + (ix & mask)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly nuint Bucket(byte* data) => THash.Bucket(Unsafe.ReadUnaligned<ulong>(data), _hashShift);

    public void Prepare(HasherMemory memory, bool oneShot, nuint inputSize, byte* data)
    {
        ushort* num = _num;
        nuint partialPrepareThreshold = _bucketSize >> 6;
        if (oneShot && inputSize <= partialPrepareThreshold)
        {
            for (nuint i = 0; i < inputSize; ++i)
            {
                num[Bucket(data + i)] = 0;
            }
        }
        else
        {
            new Span<ushort>(num, (int)_bucketSize).Clear();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Store(byte* data, nuint mask, nuint ix)
    {
        ushort* num = _num;
        ulong bytes = Unsafe.ReadUnaligned<ulong>(data + (ix & mask));
        nuint key = THash.Bucket(bytes, _hashShift);
        nuint minorIx = num[key] & _blockMask;
        nuint offset = minorIx + (key << _blockBits);
        ++num[key];
        _buckets[offset] = (uint)ix;
        if (TTags.Enabled)
        {
            _tags[offset] = BucketTags.Of(bytes);
        }
    }

    // The two newest lines of the position's bucket, the first ones a search reads: at quality 9 the buckets
    // take 32 MiB, and a search reads them while the cache misses. With tags, these and the newest line.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Prefetch(byte* data, nuint mask, nuint ix)
    {
        if (Sse.IsSupported)
        {
            nuint key = Bucket(data + (ix & mask));
            uint* bucket = _buckets + (key << _blockBits);
            nuint top = (nuint)(_num[key] - 1);
            Sse.Prefetch0(bucket + (top & _blockMask));
            if (TTags.Enabled)
            {
                ushort* tags = _tags + (key << _blockBits);
                for (nuint i = 0; i < _blockSize; i += 32)
                {
                    Sse.Prefetch0(tags + i);
                }

                return;
            }

            Sse.Prefetch0(bucket + ((top - 16) & _blockMask));
            if (_blockBits >= 6)
            {
                Sse.Prefetch0(bucket + ((top - 32) & _blockMask));
                Sse.Prefetch0(bucket + ((top - 48) & _blockMask));
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void StoreRange(byte* data, nuint mask, nuint ixStart, nuint ixEnd)
    {
        for (nuint i = ixStart; i < ixEnd; ++i)
        {
            Store(data, mask, i);
        }
    }

    public void StitchToPreviousBlock(nuint numBytes, nuint position, byte* ringBuffer, nuint ringBufferMask)
    {
        if (TTags.Enabled && THash.Length < sizeof(ulong))
        {
            CompleteTags(position, ringBuffer, ringBufferMask);
        }

        if (numBytes >= (nuint)HashTypeLength - 1 && position >= 3)
        {
            Store(ringBuffer, ringBufferMask, position - 3);
            Store(ringBuffer, ringBufferMask, position - 2);
            Store(ringBuffer, ringBufferMask, position - 1);
        }
    }

    /// <summary>
    /// The tags of the last seven positions of the previous block, where they are stored, from the bytes this
    /// one brings: H5 stores the last four of them with bytes past the end, and any may be stored again.
    /// </summary>
    private void CompleteTags(nuint position, byte* data, nuint mask)
    {
        for (nuint ix = position - Math.Min(position, sizeof(ulong) - 1); ix < position; ++ix)
        {
            ulong bytes = Unsafe.ReadUnaligned<ulong>(data + (ix & mask));
            nuint key = THash.Bucket(bytes, _hashShift);
            nuint count = _num[key];

            // The newer entries are the few positions after it, each stored again by three blocks at most.
            for (nuint i = count; i > count - Math.Min(count, Math.Min(_blockSize, 32));)
            {
                nuint offset = (key << _blockBits) + (--i & _blockMask);
                if (_buckets[offset] == (uint)ix)
                {
                    _tags[offset] = BucketTags.Of(bytes);
                }
            }
        }
    }

    public void PrepareDistanceCache(int* distanceCache) => HasherCommon.PrepareDistanceCache(distanceCache, _numLastDistancesToCheck);

    // The best match is kept in locals and stored in the result once: a store through the result's pointer
    // could alias this hasher's fields and the data, so the JIT would reload them for every candidate.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void FindLongestMatch(byte* data, nuint ringBufferMask, int* distanceCache, nuint curIx, nuint maxLength, nuint maxBackward, nuint dictionaryDistance, nuint maxDistance, ref HasherSearchResult result)
    {
        ushort* num = _num;
        nuint blockMask = _blockMask;
        nuint curIxMasked = curIx & ringBufferMask;
        byte* cur = data + curIxMasked;
        nuint minScore = result.Score;
        nuint bestScore = minScore;
        nuint bestLen = result.Len;
        nuint foundLen = 0;
        nuint foundDistance = result.Distance;
        // The next position is nearly always the next one searched, after a literal or to weigh a lazy match.
        Prefetch(data, ringBufferMask, curIx + 1);

        // The distance cache first.
        nuint numLastDistancesToCheck = (nuint)_numLastDistancesToCheck;
        for (nuint i = 0; i < numLastDistancesToCheck; ++i)
        {
            nuint backward = (nuint)(nint)distanceCache[i];
            nuint prevIx = curIx - backward;
            if (prevIx >= curIx)
            {
                continue;
            }

            if (backward > maxBackward)
            {
                continue;
            }

            prevIx &= ringBufferMask;

            // brotli compares the byte that would make the match longer than the best one; here with the one
            // before, as a match shorter than the best one never scores more.
            nuint last = Math.Max(bestLen, 1) - 1;
            if (Unsafe.ReadUnaligned<ushort>(cur + last) != Unsafe.ReadUnaligned<ushort>(data + prevIx + last) || curIxMasked + bestLen > ringBufferMask || prevIx + bestLen > ringBufferMask)
            {
                continue;
            }

            nuint len = FindMatchLength.WithLimit(data + prevIx, cur, maxLength);
            if (len >= 3 || (len == 2 && i < 2))
            {
                nuint score = HasherCommon.BackwardReferenceScoreUsingLastDistance(len);
                if (bestScore < score)
                {
                    if (i != 0)
                    {
                        score -= HasherCommon.BackwardReferencePenaltyUsingLastDistance(i);
                    }

                    if (bestScore < score)
                    {
                        bestScore = score;
                        bestLen = len;
                        foundLen = len;
                        foundDistance = backward;
                    }
                }
            }
        }

        if (TTags.Enabled)
        {
            ulong bytes = Unsafe.ReadUnaligned<ulong>(cur);
            nuint key = THash.Bucket(bytes, _hashShift);
            uint* bucket = _buckets + (key << _blockBits);
            ushort* tags = _tags + (key << _blockBits);
            nuint count = num[key];
            ushort tag = BucketTags.Of(bytes);

            // The newest position's distance is the least of all, and in the line the search ends by writing to.
            ushort wanted = BucketTags.Mask(bestScore, Math.Max(curIx - bucket[(count - 1) & blockMask], 1));
            nuint top = count;
            nuint left = Math.Min(count, _blockSize);
            while (left != 0)
            {
                nuint taken = left;
                ulong found = BucketTags.Find(tags, blockMask, top, ref taken, tag, wanted);
                while (found != 0)
                {
                    int age = BitOperations.LeadingZeroCount(found);
                    found &= (ulong.MaxValue >> 1) >> age;
                    nuint prevIx = bucket[(top - 1 - (nuint)age) & blockMask];
                    nuint backward = curIx - prevIx;
                    if (backward > maxBackward)
                    {
                        goto Searched;
                    }

                    prevIx &= ringBufferMask;
                    if (curIxMasked + bestLen > ringBufferMask || prevIx + bestLen > ringBufferMask || cur[bestLen] != data[prevIx + bestLen])
                    {
                        continue;
                    }

                    if ((uint)bytes != Unsafe.ReadUnaligned<uint>(data + prevIx))
                    {
                        continue;
                    }

                    nuint len = FindMatchLength.WithLimit(data + prevIx + 4, cur + 4, maxLength - 4) + 4;
                    nuint score = HasherCommon.BackwardReferenceScore(len, backward);
                    if (bestScore < score)
                    {
                        bestScore = score;
                        bestLen = len;
                        foundLen = len;
                        foundDistance = backward;

                        // The next ones are further, and only longer matches better.
                        wanted = BucketTags.Mask(score, backward);
                        nuint again = left;
                        found &= BucketTags.Find(tags, blockMask, top, ref again, tag, wanted);
                    }
                }

                top -= taken;
                left -= taken;
            }

        Searched:
            bucket[count & blockMask] = (uint)curIx;
            tags[count & blockMask] = tag;
            num[key] = (ushort)(count + 1);
        }
        else
        {
            nuint key = Bucket(cur);
            uint* bucket = _buckets + (key << _blockBits);
            nuint count = num[key];
            nuint down = count > _blockSize ? count - _blockSize : 0;

            // brotli compares the byte that would make the match longer than the best one, then the first four;
            // here that byte with the three before, which rule out most candidates at once. A match shorter than
            // the best one never scores more: the candidates come from the nearest on, and past the recent
            // distances, whose scores are higher.
            nuint last = Math.Max(bestLen, 3) - 3;
            uint wanted = Unsafe.ReadUnaligned<uint>(cur + last);
            for (nuint i = count; i > down;)
            {
                nuint prevIx = bucket[--i & blockMask];
                nuint backward = curIx - prevIx;
                if (backward > maxBackward)
                {
                    break;
                }

                prevIx &= ringBufferMask;
                if (Unsafe.ReadUnaligned<uint>(data + prevIx + last) != wanted)
                {
                    continue;
                }

                if (curIxMasked + bestLen > ringBufferMask || prevIx + bestLen > ringBufferMask)
                {
                    continue;
                }

                nuint len = FindMatchLength.WithLimit(data + prevIx, cur, maxLength);
                if (len < 4)
                {
                    continue;
                }

                nuint score = HasherCommon.BackwardReferenceScore(len, backward);
                if (bestScore < score)
                {
                    bestScore = score;
                    bestLen = len;
                    foundLen = len;
                    foundDistance = backward;
                    last = len - 3;
                    wanted = Unsafe.ReadUnaligned<uint>(cur + last);
                }
            }

            bucket[count & blockMask] = (uint)curIx;
            num[key] = (ushort)(count + 1);
        }

        result.Len = foundLen;
        result.LenCodeDelta = 0;
        result.Distance = foundDistance;
        result.Score = bestScore;
        if (minScore == bestScore && _dictNumMatches >= (_dictNumLookups >> 7))
        {
            _dictNumLookups += 2;
            _dictNumMatches += HasherCommon.SearchInStaticDictionaryDeep(cur, maxLength, dictionaryDistance, maxDistance, ref result);
        }
    }
}
