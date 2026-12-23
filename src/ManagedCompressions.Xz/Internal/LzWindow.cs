using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Xz.Internal;

/// <summary>A match: its length, and its distance less one.</summary>
internal struct LzmaMatch
{
    public uint Len;
    public uint Dist;
}

/// <summary>
/// liblzma 5.8.5's LZ encoder window and match finders (<c>lz_encoder.c</c>, <c>lz_encoder_mf.c</c>):
/// the buffer the input fills, the positions read and read ahead, and hash chains or binary trees over
/// the last dictionary's worth of them. The matches it finds are liblzma's, as are the positions where
/// it finds none, whatever the input's pieces.
/// </summary>
internal sealed unsafe partial class LzWindow
{
    /// <summary>What the actions of <c>lzma_code</c> mean to the window: <c>LZMA_RUN</c>, <c>LZMA_SYNC_FLUSH</c>, <c>LZMA_FULL_FLUSH</c>, <c>LZMA_FINISH</c>.</summary>
    public const int ActionRun = 0;
    public const int ActionSyncFlush = 1;
    public const int ActionFullFlush = 2;
    public const int ActionFinish = 3;

    private const uint Hash2Size = 1 << 10;
    private const uint Hash3Size = 1 << 16;
    private const uint Hash2Mask = Hash2Size - 1;
    private const uint Hash3Mask = Hash3Size - 1;
    private const uint Fix3HashSize = Hash2Size;
    private const uint Fix4HashSize = Hash2Size + Hash3Size;

    /// <summary>The bytes past the window's end that comparisons may read: liblzma's <c>LZMA_MEMCMPLEN_EXTRA</c>.</summary>
    private const int CompareExtra = 8;

    /// <summary>The CRC-32 table, liblzma's hash table.</summary>
    private static readonly uint[] HashTable = BuildHashTable();

    private byte[] _buffer = [];
    private uint[] _hash = [];
    private uint[] _son = [];

    public uint Size;
    public uint KeepSizeBefore;
    public uint KeepSizeAfter;
    public uint Offset;
    public uint ReadPos;
    public uint ReadAhead;
    public uint ReadLimit;
    public uint WritePos;
    public uint Pending;
    public uint CyclicPos;
    public uint CyclicSize;
    public uint HashMask;
    public uint Depth;
    public uint NiceLen;
    public uint MatchLenMax;
    public int Action;
    public uint HashCount;
    public uint SonsCount;
    private LzmaMatchFinder _kind;

    /// <summary>The window: the input, from <see cref="Offset"/> back.</summary>
    public byte[] Buffer => _buffer;

    /// <summary>The bytes from the read position to the end of the input in the window: <c>mf_avail</c>.</summary>
    public uint Avail => WritePos - ReadPos;

    /// <summary>The bytes not encoded yet: <c>mf_unencoded</c>.</summary>
    public uint Unencoded => WritePos - ReadPos + ReadAhead;

    /// <summary>
    /// Sets the window and the match finder up for <paramref name="dictSize"/>, as
    /// <c>lz_encoder_prepare</c> does: the window's sizes, the hash's size and mask, the depth.
    /// False when the options are invalid.
    /// </summary>
    public bool Prepare(uint beforeSize, uint dictSize, uint afterSize, uint matchLenMax, uint niceLen, LzmaMatchFinder kind, uint depth)
    {
        if (dictSize < 4096 || dictSize > LzmaOptions.MaxDictionarySize || niceLen > matchLenMax
            || (((uint)kind & 0x10) != 0 && dictSize > LzmaOptions.MaxBinaryTreeDictionarySize))
        {
            return false;
        }

        KeepSizeBefore = beforeSize + dictSize;
        KeepSizeAfter = afterSize + matchLenMax;
        uint reserve = dictSize / 2;
        if (reserve > (1u << 30))
        {
            reserve /= 2;
        }

        reserve += ((beforeSize + matchLenMax + afterSize) / 2) + (1u << 19);
        Size = KeepSizeBefore + reserve + KeepSizeAfter;
        MatchLenMax = matchLenMax;
        NiceLen = niceLen;
        CyclicSize = dictSize + 1;
        _kind = kind;

        uint hashBytes = (uint)kind & 0x0F;
        bool isBt = ((uint)kind & 0x10) != 0;
        uint hs;
        if (hashBytes == 2)
        {
            hs = 0xFFFF;
        }
        else
        {
            hs = dictSize - 1;
            hs |= hs >> 1;
            hs |= hs >> 2;
            hs |= hs >> 4;
            hs |= hs >> 8;
            hs >>= 1;
            hs |= 0xFFFF;
            if (hs > (1u << 24))
            {
                hs = hashBytes == 3 ? (1u << 24) - 1 : hs >> 1;
            }
        }

        HashMask = hs;
        ++hs;
        if (hashBytes > 2)
        {
            hs += Hash2Size;
        }

        if (hashBytes > 3)
        {
            hs += Hash3Size;
        }

        HashCount = hs;
        SonsCount = isBt ? CyclicSize * 2 : CyclicSize;
        Depth = depth != 0 ? depth : isBt ? 16 + (NiceLen / 2) : 4 + (NiceLen / 4);
        return true;
    }

    /// <summary>
    /// Starts a stream: an empty window, empty hashes, as <c>lz_encoder_init</c> does. The hash tables
    /// are allocated the first time, then kept; the window and the trees grow with the input
    /// (<see cref="Fill"/>), and are kept too. <paramref name="windowSize"/> may hold the window to less
    /// than <see cref="Size"/> when the input is known to be smaller.
    /// </summary>
    public void Init(uint windowSize)
    {
        // Held to the input, the window keeps the room after it that liblzma's keeps, so that it never moves.
        uint size = (uint)Math.Min(Size, (long)windowSize + KeepSizeAfter);

        // So is the cyclic size: no match lies farther back than the input is long. The positions, which
        // start past the last stream's by that much, then take little of their range for a small input, and
        // the tables are cleared after as many bytes of content rather than every few dozen streams.
        CyclicSize = (uint)Math.Min(CyclicSize, (long)windowSize + 1);

        // The hash tables keep the last stream's positions. Rather than clear them, the positions start
        // past them by the cyclic size: every old one is then as far as an empty one, a zero, is from
        // the first position, the cyclic size, and is passed over as it is. Normalizing (MovePos) only
        // ever zeroes positions that far. The tables are cleared once the positions near half their range.
        long next = (long)ReadPos + Offset + CyclicSize;
        if (_hash.Length < HashCount)
        {
            _hash = GC.AllocateArray<uint>((int)HashCount, pinned: true);
            _heads.AsSpan().Clear();
            next = CyclicSize;
        }
        else if (next > uint.MaxValue / 2)
        {
            _hash.AsSpan(0, (int)HashCount).Clear();
            _heads.AsSpan().Clear();
            next = CyclicSize;
        }

        Size = size;
        Offset = (uint)next;
        ReadPos = 0;
        ReadAhead = 0;
        ReadLimit = 0;
        WritePos = 0;
        Pending = 0;
        _filled = 0;
        _fourLanes = false;
        CyclicPos = 0;
        Action = ActionRun;
    }

    /// <summary>The memory the buffers hold.</summary>
    public long RetainedBytes => _buffer.Length + (4L * _hash.Length) + (4L * _son.Length) + (4L * _heads.Length);

    /// <summary>
    /// Between streams, lets go of the window and the trees when they hold more than
    /// <paramref name="limit"/>, and of the four lanes' heads likewise: the next input that needs them has them
    /// again. The hash tables, whose size the options fix and which a new encoder would clear, are kept.
    /// </summary>
    public void Trim(long limit)
    {
        if (_buffer.Length + (4L * _son.Length) > limit)
        {
            _buffer = [];
            _son = [];
        }

        if (4L * _heads.Length > limit)
        {
            _heads = [];
        }
    }

    /// <summary>The input taken since the stream started: no more positions than that are hashed.</summary>
    private ulong _filled;

    /// <summary>The least the window or the trees grow to from empty, in bytes.</summary>
    private const int GrowthMin = 1 << 16;

    /// <summary>
    /// Grows the window to hold <paramref name="count"/> more bytes and the trees to hold their
    /// positions: liblzma allocates both whole, a dictionary's worth (at preset 6, 12 MiB of window and
    /// 64 MiB of trees, for an input of any size). A position's entry in the trees is its number since
    /// the stream started, modulo the cyclic size: an input of n bytes uses the first n + 1 of them.
    /// Both grow by doubling, up to their whole size, the entries in use copied.
    /// </summary>
    private void Grow(uint count)
    {
        long needed = (long)WritePos + count + CompareExtra;
        if (_buffer.Length < needed)
        {
            long length = Math.Min((long)Size + CompareExtra, Math.Max(needed, Math.Max(2L * _buffer.Length, GrowthMin)));
            byte[] buffer = GC.AllocateUninitializedArray<byte>((int)length, pinned: true);
            _buffer.AsSpan(0, (int)WritePos).CopyTo(buffer);
            _buffer = buffer;
        }

        // A binary tree's node has two links, a chain's one.
        uint perPosition = ((uint)_kind & 0x10) != 0 ? 2u : 1u;
        long positions = (long)Math.Min(_filled + count + 1, CyclicSize);
        long entries = positions * perPosition;
        if (_son.Length < entries)
        {
            long length = Math.Min(SonsCount, Math.Max(entries, Math.Max(2L * _son.Length, GrowthMin / sizeof(uint))));
            uint[] son = GC.AllocateUninitializedArray<uint>((int)length, pinned: true);

            // The entries of the positions so far: the first ones, or all of them once they wrapped around.
            long used = (long)Math.Min(_filled + 1, CyclicSize) * perPosition;
            _son.AsSpan(0, (int)Math.Min(used, _son.Length)).CopyTo(son);
            _son = son;
        }

        _filled += count;
    }

    /// <summary>
    /// Copies input into the window, as <c>fill_window</c> does for the first filter: moves the
    /// window first when the read position nears its end, then sets how far the encoder may read.
    /// <paramref name="action"/> other than <see cref="ActionRun"/> with all the input taken ends it.
    /// </summary>
    public void Fill(ReadOnlySpan<byte> input, ref int inPos, int action)
    {
        if (ReadPos >= Size - KeepSizeAfter)
        {
            MoveWindow();
        }

        int copy = (int)Math.Min((uint)(input.Length - inPos), Size - WritePos);
        if (!_fourLanes && _kind == LzmaMatchFinder.Hc4 && HashMask < FourLanesHashes && _filled + (uint)copy >= FourLanesFrom && Pending == 0)
        {
            TakeFourLanes();
        }

        Grow((uint)copy);
        input.Slice(inPos, copy).CopyTo(_buffer.AsSpan((int)WritePos));
        inPos += copy;
        WritePos += (uint)copy;
        _buffer.AsSpan((int)WritePos, CompareExtra).Clear();
        if (action != ActionRun && inPos == input.Length)
        {
            Action = action;
            ReadLimit = WritePos;
        }
        else if (WritePos > KeepSizeAfter)
        {
            ReadLimit = WritePos - KeepSizeAfter;
        }

        if (Pending > 0 && ReadPos < ReadLimit)
        {
            uint pending = Pending;
            Pending = 0;
            ReadPos -= pending;
            Skip(pending);
        }
    }

    private void MoveWindow()
    {
        uint moveOffset = (ReadPos - KeepSizeBefore) & ~15u;
        uint moveSize = WritePos - moveOffset;
        System.Buffer.BlockCopy(_buffer, (int)moveOffset, _buffer, 0, (int)moveSize);
        Offset += moveOffset;
        ReadPos -= moveOffset;
        ReadLimit -= moveOffset;
        WritePos -= moveOffset;
    }

    /// <summary>
    /// The matches at the read position, longest last, and the longest's length, extended past the
    /// nice length up to the maximum: <c>lzma_mf_find</c>. Reads a byte ahead.
    /// </summary>
    public uint Find(Span<LzmaMatch> matches, out uint count)
    {
        count = _kind switch
        {
            LzmaMatchFinder.Hc3 => Hc3Find(matches),
            LzmaMatchFinder.Hc4 => _fourLanes ? Hc4Find<FourLanes>(matches) : Hc4Find<OneLane>(matches),
            LzmaMatchFinder.Bt2 => Bt2Find(matches),
            LzmaMatchFinder.Bt3 => Bt3Find(matches),
            _ => Bt4Find(matches),
        };
        uint lenBest = 0;
        if (count > 0)
        {
            lenBest = matches[(int)count - 1].Len;
            if (lenBest == NiceLen)
            {
                uint limit = Math.Min(Avail + 1, MatchLenMax);
                fixed (byte* buffer = _buffer)
                {
                    byte* p1 = buffer + ReadPos - 1;
                    lenBest = CompareLength(p1, p1 - matches[(int)count - 1].Dist - 1, lenBest, limit);
                }
            }
        }

        ReadAhead++;
        return lenBest;
    }

    /// <summary>Skips <paramref name="amount"/> positions, updating the match finder: <c>mf_skip</c>.</summary>
    public void SkipAhead(uint amount)
    {
        if (amount != 0)
        {
            Skip(amount);
            ReadAhead += amount;
        }
    }

    private void Skip(uint amount)
    {
        switch (_kind)
        {
            case LzmaMatchFinder.Hc3:
                Hc3Skip(amount);
                break;
            case LzmaMatchFinder.Hc4:
                if (_fourLanes)
                {
                    Hc4Skip<FourLanes>(amount);
                }
                else
                {
                    Hc4Skip<OneLane>(amount);
                }

                break;
            case LzmaMatchFinder.Bt2:
                BtSkip(amount, 2);
                break;
            case LzmaMatchFinder.Bt3:
                BtSkip(amount, 3);
                break;
            default:
                BtSkip(amount, 4);
                break;
        }
    }

    /// <summary>
    /// The bytes <paramref name="a"/> and <paramref name="b"/> have in common from <paramref name="len"/>,
    /// up to <paramref name="limit"/>: <c>lzma_memcmplen</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint CompareLength(byte* a, byte* b, uint len, uint limit)
    {
        // SAFETY: both runs lie in the window below its end, and the window keeps CompareExtra zeros
        // after the input: the last 8-byte read may cross the limit, never the buffer.
        while (len < limit)
        {
            ulong x = Unsafe.ReadUnaligned<ulong>(a + len) ^ Unsafe.ReadUnaligned<ulong>(b + len);
            if (x != 0)
            {
                len += (uint)BitOperations.TrailingZeroCount(x) >> 3;
                return Math.Min(len, limit);
            }

            len += 8;
        }

        return limit;
    }

    private void Normalize()
    {
        uint subvalue = uint.MaxValue - CyclicSize;
        for (int i = 0; i < HashCount; i++)
        {
            _hash[i] = _hash[i] <= subvalue ? 0 : _hash[i] - subvalue;
        }

        // The trees as far as they have grown: the entries past them are a former stream's, never read.
        for (int i = 0; i < Math.Min(SonsCount, _son.Length); i++)
        {
            _son[i] = _son[i] <= subvalue ? 0 : _son[i] - subvalue;
        }

        foreach (ref uint head in _heads.AsSpan())
        {
            head = head <= subvalue ? 0 : head - subvalue;
        }

        Offset -= subvalue;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void MovePos()
    {
        if (++CyclicPos == CyclicSize)
        {
            CyclicPos = 0;
        }

        ++ReadPos;
        if (ReadPos + Offset == uint.MaxValue)
        {
            Normalize();
        }
    }

    private void MovePending()
    {
        ++ReadPos;
        ++Pending;
    }

    /// <summary>
    /// The header of a find or a skip: the length limit, or false when the window has too little left,
    /// once it has moved past the position as pending.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Header(bool isBt, uint lenMin, out uint lenLimit)
    {
        lenLimit = Avail;
        if (NiceLen <= lenLimit)
        {
            lenLimit = NiceLen;
        }
        else if (lenLimit < lenMin || (isBt && Action == ActionSyncFlush))
        {
            MovePending();
            return false;
        }

        return true;
    }

    private uint Hc3Find(Span<LzmaMatch> matches)
    {
        if (!Header(false, 3, out uint lenLimit))
        {
            return 0;
        }

        fixed (byte* buffer = _buffer)
        fixed (uint* hash = _hash)
        fixed (uint* son = _son)
        fixed (LzmaMatch* m = matches)
        {
            byte* cur = buffer + ReadPos;
            uint pos = ReadPos + Offset;
            uint temp = HashTable[cur[0]] ^ cur[1];
            uint hash2 = temp & Hash2Mask;
            uint hashValue = (temp ^ ((uint)cur[2] << 8)) & HashMask;
            HashedAt(hash2, Fix3HashSize + hashValue);
            uint delta2 = pos - hash[hash2];
            uint curMatch = hash[Fix3HashSize + hashValue];
            hash[hash2] = pos;
            hash[Fix3HashSize + hashValue] = pos;
            Bounds.Index((nint)CyclicPos, _son.Length);
            son[CyclicPos] = curMatch;
            uint lenBest = 2;
            uint count = 0;
            if (delta2 < CyclicSize && *(cur - delta2) == *cur)
            {
                lenBest = CompareLength(cur - delta2, cur, lenBest, lenLimit);
                m[0].Len = lenBest;
                m[0].Dist = delta2 - 1;
                count = 1;
                if (lenBest == lenLimit)
                {
                    MovePos();
                    return 1;
                }
            }

            count = (uint)(HcFind(lenLimit, pos, cur, curMatch, son, m + count, lenBest) - m);
            MovePos();
            return count;
        }
    }

    private void Hc3Skip(uint amount)
    {
        fixed (byte* buffer = _buffer)
        fixed (uint* hash = _hash)
        fixed (uint* son = _son)
        {
            do
            {
                if (Avail < 3)
                {
                    MovePending();
                    continue;
                }

                byte* cur = buffer + ReadPos;
                uint pos = ReadPos + Offset;
                uint temp = HashTable[cur[0]] ^ cur[1];
                uint hash2 = temp & Hash2Mask;
                uint hashValue = (temp ^ ((uint)cur[2] << 8)) & HashMask;
                HashedAt(hash2, Fix3HashSize + hashValue);
                uint curMatch = hash[Fix3HashSize + hashValue];
                hash[hash2] = pos;
                hash[Fix3HashSize + hashValue] = pos;
                Bounds.Index((nint)CyclicPos, _son.Length);
                son[CyclicPos] = curMatch;
                MovePos();
            }
            while (--amount != 0);
        }
    }

    private uint Hc4Find<TLanes>(Span<LzmaMatch> matches)
        where TLanes : struct, IChainLanes
    {
        if (!Header(false, 4, out uint lenLimit))
        {
            return 0;
        }

        fixed (byte* buffer = _buffer)
        fixed (uint* hash = _hash)
        fixed (uint* heads = _heads)
        fixed (uint* son = _son)
        fixed (LzmaMatch* m = matches)
        {
            byte* cur = buffer + ReadPos;
            uint pos = ReadPos + Offset;
            Hash4(cur, out uint hash2, out uint hash3, out uint hashValue);
            HashedAt(hash2, Fix3HashSize + hash3);
            uint delta2 = pos - hash[hash2];
            uint delta3 = pos - hash[Fix3HashSize + hash3];
            hash[hash2] = pos;
            hash[Fix3HashSize + hash3] = pos;
            Vector128<uint> last = Chain<TLanes>(hashValue, pos, hash, heads, son);
            PrefetchChains<TLanes>(cur, pos, hash, heads, son, searched: true);
            uint lenBest = 1;
            uint count = 0;
            if (delta2 < CyclicSize && *(cur - delta2) == *cur)
            {
                lenBest = 2;
                m[0].Len = 2;
                m[0].Dist = delta2 - 1;
                count = 1;
            }

            if (delta2 != delta3 && delta3 < CyclicSize && *(cur - delta3) == *cur)
            {
                lenBest = 3;
                m[count++].Dist = delta3 - 1;
                delta2 = delta3;
            }

            if (count != 0)
            {
                lenBest = CompareLength(cur - delta2, cur, lenBest, lenLimit);
                m[count - 1].Len = lenBest;
                if (lenBest == lenLimit)
                {
                    MovePos();
                    return count;
                }
            }

            if (lenBest < 3)
            {
                lenBest = 3;
            }

            count = (uint)(Hc4Find<TLanes>(lenLimit, pos, cur, last, son, m + count, lenBest) - m);
            MovePos();
            return count;
        }
    }

    private void Hc4Skip<TLanes>(uint amount)
        where TLanes : struct, IChainLanes
    {
        fixed (byte* buffer = _buffer)
        fixed (uint* hash = _hash)
        fixed (uint* heads = _heads)
        fixed (uint* son = _son)
        {
            do
            {
                if (Avail < 4)
                {
                    MovePending();
                    continue;
                }

                byte* cur = buffer + ReadPos;
                uint pos = ReadPos + Offset;
                Hash4(cur, out uint hash2, out uint hash3, out uint hashValue);
                HashedAt(hash2, Fix3HashSize + hash3);
                hash[hash2] = pos;
                hash[Fix3HashSize + hash3] = pos;
                Chain<TLanes>(hashValue, pos, hash, heads, son);
                PrefetchChains<TLanes>(cur, pos, hash, heads, son, searched: amount == 1);
                MovePos();
            }
            while (--amount != 0);
        }
    }

    /// <summary>Asserts that the hash table's entries at <paramref name="indices"/> are in it: the hashes are masked into it.</summary>
    [System.Diagnostics.Conditional("DEBUG")]
    private void HashedAt(params ReadOnlySpan<uint> indices)
    {
        foreach (uint index in indices)
        {
            Bounds.Index((nint)index, _hash.Length);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Hash4(byte* cur, out uint hash2, out uint hash3, out uint hashValue)
    {
        uint temp = HashTable[cur[0]] ^ cur[1];
        hash2 = temp & Hash2Mask;
        uint t3 = temp ^ ((uint)cur[2] << 8);
        hash3 = t3 & Hash3Mask;
        hashValue = (t3 ^ (HashTable[cur[3]] << 5)) & HashMask;
    }

    /// <summary>
    /// Prefetches what the next positions read first, the tables being larger than the caches from
    /// preset 1 (bt4 at preset 6: 16 MiB of hashes, 64 MiB of trees): the head of the hash chain of the
    /// position after next; for the next position, whose head was prefetched a step earlier and is read
    /// now, its first candidate's link or tree node, and its bytes. Nothing on Arm64, where .NET has no
    /// prefetch. Nothing it reads or prefetches changes a match.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PrefetchNext(byte* cur, uint pos, uint* hash, uint* son, bool tree)
    {
        if (!Sse.IsSupported)
        {
            return;
        }

        // SAFETY: a position with four bytes to hash is followed by CompareExtra bytes in the buffer,
        // which cur[4] and cur[5] may read; the hashes are masked into the table.
        uint far = (HashTable[cur[2]] ^ cur[3] ^ ((uint)cur[4] << 8) ^ (HashTable[cur[5]] << 5)) & HashMask;
        Sse.Prefetch0(hash + Fix4HashSize + far);
        uint near = (HashTable[cur[1]] ^ cur[2] ^ ((uint)cur[3] << 8) ^ (HashTable[cur[4]] << 5)) & HashMask;
        Bounds.Index((nint)(Fix4HashSize + near), _hash.Length);
        uint delta = pos + 1 - hash[Fix4HashSize + near];
        if (delta < CyclicSize)
        {
            uint cyclicPos = CyclicPos + 1;
            uint link = cyclicPos - delta + (delta > cyclicPos ? CyclicSize : 0);
            Sse.Prefetch0(son + (tree ? link << 1 : link));
            Sse.Prefetch0(cur + 1 - delta);
        }
    }

    /// <summary>The hash chain's matches: <c>hc_find_func</c>, the position linked already.</summary>
    private LzmaMatch* HcFind(uint lenLimit, uint pos, byte* cur, uint curMatch, uint* son, LzmaMatch* matches, uint lenBest)
    {
        uint depth = Depth;
        uint cyclicPos = CyclicPos;
        uint cyclicSize = CyclicSize;
        while (true)
        {
            uint delta = pos - curMatch;
            if (depth-- == 0 || delta >= cyclicSize)
            {
                return matches;
            }

            byte* pb = cur - delta;
            uint link = cyclicPos - delta + (delta > cyclicPos ? cyclicSize : 0);

            // SAFETY: a candidate less than the cycle back is a position the window filled, whose link the
            // table has, grown with the positions (Grow).
            Bounds.Index((nint)link, _son.Length);
            curMatch = son[link];
            if (pb[lenBest] == cur[lenBest] && pb[0] == cur[0])
            {
                uint len = CompareLength(pb, cur, 1, lenLimit);
                if (lenBest < len)
                {
                    lenBest = len;
                    matches->Len = len;
                    matches->Dist = delta - 1;
                    ++matches;
                    if (len == lenLimit)
                    {
                        return matches;
                    }
                }
            }
        }
    }

    private uint Bt2Find(Span<LzmaMatch> matches)
    {
        if (!Header(true, 2, out uint lenLimit))
        {
            return 0;
        }

        fixed (byte* buffer = _buffer)
        fixed (uint* hash = _hash)
        fixed (uint* son = _son)
        fixed (LzmaMatch* m = matches)
        {
            byte* cur = buffer + ReadPos;
            uint pos = ReadPos + Offset;
            uint hashValue = (uint)(cur[0] | (cur[1] << 8));
            HashedAt(hashValue);
            uint curMatch = hash[hashValue];
            hash[hashValue] = pos;
            uint count = (uint)(BtFind(lenLimit, pos, cur, curMatch, son, m, 1) - m);
            MovePos();
            return count;
        }
    }

    private uint Bt3Find(Span<LzmaMatch> matches)
    {
        if (!Header(true, 3, out uint lenLimit))
        {
            return 0;
        }

        fixed (byte* buffer = _buffer)
        fixed (uint* hash = _hash)
        fixed (uint* son = _son)
        fixed (LzmaMatch* m = matches)
        {
            byte* cur = buffer + ReadPos;
            uint pos = ReadPos + Offset;
            uint temp = HashTable[cur[0]] ^ cur[1];
            uint hash2 = temp & Hash2Mask;
            uint hashValue = (temp ^ ((uint)cur[2] << 8)) & HashMask;
            HashedAt(hash2, Fix3HashSize + hashValue);
            uint delta2 = pos - hash[hash2];
            uint curMatch = hash[Fix3HashSize + hashValue];
            hash[hash2] = pos;
            hash[Fix3HashSize + hashValue] = pos;
            uint lenBest = 2;
            uint count = 0;
            if (delta2 < CyclicSize && *(cur - delta2) == *cur)
            {
                lenBest = CompareLength(cur, cur - delta2, lenBest, lenLimit);
                m[0].Len = lenBest;
                m[0].Dist = delta2 - 1;
                count = 1;
                if (lenBest == lenLimit)
                {
                    BtSkipFunc(lenLimit, pos, cur, curMatch, son);
                    MovePos();
                    return 1;
                }
            }

            count = (uint)(BtFind(lenLimit, pos, cur, curMatch, son, m + count, lenBest) - m);
            MovePos();
            return count;
        }
    }

    private uint Bt4Find(Span<LzmaMatch> matches)
    {
        if (!Header(true, 4, out uint lenLimit))
        {
            return 0;
        }

        fixed (byte* buffer = _buffer)
        fixed (uint* hash = _hash)
        fixed (uint* son = _son)
        fixed (LzmaMatch* m = matches)
        {
            byte* cur = buffer + ReadPos;
            uint pos = ReadPos + Offset;
            Hash4(cur, out uint hash2, out uint hash3, out uint hashValue);
            HashedAt(hash2, Fix3HashSize + hash3, Fix4HashSize + hashValue);
            uint delta2 = pos - hash[hash2];
            uint delta3 = pos - hash[Fix3HashSize + hash3];
            uint curMatch = hash[Fix4HashSize + hashValue];
            hash[hash2] = pos;
            hash[Fix3HashSize + hash3] = pos;
            hash[Fix4HashSize + hashValue] = pos;
            PrefetchNext(cur, pos, hash, son, tree: true);
            uint lenBest = 1;
            uint count = 0;
            if (delta2 < CyclicSize && *(cur - delta2) == *cur)
            {
                lenBest = 2;
                m[0].Len = 2;
                m[0].Dist = delta2 - 1;
                count = 1;
            }

            if (delta2 != delta3 && delta3 < CyclicSize && *(cur - delta3) == *cur)
            {
                lenBest = 3;
                m[count++].Dist = delta3 - 1;
                delta2 = delta3;
            }

            if (count != 0)
            {
                lenBest = CompareLength(cur, cur - delta2, lenBest, lenLimit);
                m[count - 1].Len = lenBest;
                if (lenBest == lenLimit)
                {
                    BtSkipFunc(lenLimit, pos, cur, curMatch, son);
                    MovePos();
                    return count;
                }
            }

            if (lenBest < 3)
            {
                lenBest = 3;
            }

            count = (uint)(BtFind(lenLimit, pos, cur, curMatch, son, m + count, lenBest) - m);
            MovePos();
            return count;
        }
    }

    private void BtSkip(uint amount, uint hashBytes)
    {
        fixed (byte* buffer = _buffer)
        fixed (uint* hash = _hash)
        fixed (uint* son = _son)
        {
            do
            {
                if (!Header(true, hashBytes, out uint lenLimit))
                {
                    continue;
                }

                byte* cur = buffer + ReadPos;
                uint pos = ReadPos + Offset;
                uint curMatch;
                if (hashBytes == 2)
                {
                    uint hashValue = (uint)(cur[0] | (cur[1] << 8));
                    HashedAt(hashValue);
                    curMatch = hash[hashValue];
                    hash[hashValue] = pos;
                }
                else if (hashBytes == 3)
                {
                    uint temp = HashTable[cur[0]] ^ cur[1];
                    uint hash2 = temp & Hash2Mask;
                    uint hashValue = (temp ^ ((uint)cur[2] << 8)) & HashMask;
                    HashedAt(hash2, Fix3HashSize + hashValue);
                    curMatch = hash[Fix3HashSize + hashValue];
                    hash[hash2] = pos;
                    hash[Fix3HashSize + hashValue] = pos;
                }
                else
                {
                    Hash4(cur, out uint hash2, out uint hash3, out uint hashValue);
                    HashedAt(hash2, Fix3HashSize + hash3, Fix4HashSize + hashValue);
                    curMatch = hash[Fix4HashSize + hashValue];
                    hash[hash2] = pos;
                    hash[Fix3HashSize + hash3] = pos;
                    hash[Fix4HashSize + hashValue] = pos;
                    PrefetchNext(cur, pos, hash, son, tree: true);
                }

                BtSkipFunc(lenLimit, pos, cur, curMatch, son);
                MovePos();
            }
            while (--amount != 0);
        }
    }

    /// <summary>
    /// Whether the binary tree has outgrown the caches, as a type argument of its walks: then each node is
    /// prefetched ahead of the walk. In a tree the L2 cache holds, the prefetches would only cost their
    /// instructions.
    /// </summary>
    private interface ITreeReach
    {
        static abstract bool Prefetch { get; }
    }

    private readonly struct CachedTree : ITreeReach
    {
        public static bool Prefetch => false;
    }

    private readonly struct FarTree : ITreeReach
    {
        public static bool Prefetch => true;
    }

    /// <summary>The positions from which a tree is a <see cref="FarTree"/>: 4 MiB of tree, at eight bytes each.</summary>
    private const uint FarTreePositions = 1 << 19;

    /// <summary>Whether the tree has as many positions; never on Arm64, where .NET has no prefetch.</summary>
    private bool IsFarTree => Sse.IsSupported && Math.Min(_filled, CyclicSize) >= FarTreePositions;

    /// <summary>
    /// Brings on its way the node of the position <paramref name="delta"/> back. Any distance will do, one
    /// past the window's too: a prefetch reads nothing and never faults. Not the position's bytes too:
    /// the walk reads those of one child in two, and the other's lines cost what the first's save.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PrefetchNode(uint* son, uint delta, uint cyclicPos, uint cyclicSize)
    {
        if (Sse.IsSupported)
        {
            uint link = cyclicPos - delta + (delta > cyclicPos ? cyclicSize : 0);
            Sse.Prefetch0(son + (link << 1));
        }
    }

    /// <summary>The binary tree's matches, the tree rebuilt around the position: <c>bt_find_func</c>.</summary>
    private LzmaMatch* BtFind(uint lenLimit, uint pos, byte* cur, uint curMatch, uint* son, LzmaMatch* matches, uint lenBest) => IsFarTree
        ? BtFind<FarTree>(lenLimit, pos, cur, curMatch, son, matches, lenBest)
        : BtFind<CachedTree>(lenLimit, pos, cur, curMatch, son, matches, lenBest);

    private LzmaMatch* BtFind<TReach>(uint lenLimit, uint pos, byte* cur, uint curMatch, uint* son, LzmaMatch* matches, uint lenBest)
        where TReach : ITreeReach
    {
        uint depth = Depth;
        uint cyclicPos = CyclicPos;
        uint cyclicSize = CyclicSize;
        Bounds.Range((nint)(cyclicPos << 1), 2, _son.Length);
        uint* ptr0 = son + (cyclicPos << 1) + 1;
        uint* ptr1 = son + (cyclicPos << 1);
        uint len0 = 0;
        uint len1 = 0;
        while (true)
        {
            uint delta = pos - curMatch;
            if (depth-- == 0 || delta >= cyclicSize)
            {
                *ptr0 = 0;
                *ptr1 = 0;
                return matches;
            }

            uint link = cyclicPos - delta + (delta > cyclicPos ? cyclicSize : 0);

            // SAFETY: a candidate less than the cycle back is a position the window filled, whose pair
            // the table has, grown with the positions (Grow); ptr0 and ptr1 point into such pairs.
            Bounds.Range((nint)(link << 1), 2, _son.Length);
            uint* pair = son + (link << 1);
            if (TReach.Prefetch)
            {
                // Both children: which one the walk takes, the bytes compared below tell.
                PrefetchNode(son, pos - pair[0], cyclicPos, cyclicSize);
                PrefetchNode(son, pos - pair[1], cyclicPos, cyclicSize);
            }

            byte* pb = cur - delta;
            uint len = Math.Min(len0, len1);
            if (pb[len] == cur[len])
            {
                len = CompareLength(pb, cur, len + 1, lenLimit);
                if (lenBest < len)
                {
                    lenBest = len;
                    matches->Len = len;
                    matches->Dist = delta - 1;
                    ++matches;
                    if (len == lenLimit)
                    {
                        *ptr1 = pair[0];
                        *ptr0 = pair[1];
                        return matches;
                    }
                }
            }

            if (pb[len] < cur[len])
            {
                *ptr1 = curMatch;
                ptr1 = pair + 1;
                curMatch = *ptr1;
                len1 = len;
            }
            else
            {
                *ptr0 = curMatch;
                ptr0 = pair;
                curMatch = *ptr0;
                len0 = len;
            }
        }
    }

    /// <summary>The binary tree rebuilt around the position, no match kept: <c>bt_skip_func</c>.</summary>
    private void BtSkipFunc(uint lenLimit, uint pos, byte* cur, uint curMatch, uint* son)
    {
        if (IsFarTree)
        {
            BtSkipFunc<FarTree>(lenLimit, pos, cur, curMatch, son);
        }
        else
        {
            BtSkipFunc<CachedTree>(lenLimit, pos, cur, curMatch, son);
        }
    }

    private void BtSkipFunc<TReach>(uint lenLimit, uint pos, byte* cur, uint curMatch, uint* son)
        where TReach : ITreeReach
    {
        uint depth = Depth;
        uint cyclicPos = CyclicPos;
        uint cyclicSize = CyclicSize;
        Bounds.Range((nint)(cyclicPos << 1), 2, _son.Length);
        uint* ptr0 = son + (cyclicPos << 1) + 1;
        uint* ptr1 = son + (cyclicPos << 1);
        uint len0 = 0;
        uint len1 = 0;
        while (true)
        {
            uint delta = pos - curMatch;
            if (depth-- == 0 || delta >= cyclicSize)
            {
                *ptr0 = 0;
                *ptr1 = 0;
                return;
            }

            uint link = cyclicPos - delta + (delta > cyclicPos ? cyclicSize : 0);

            // SAFETY: a candidate less than the cycle back is a position the window filled, whose pair
            // the table has, grown with the positions (Grow); ptr0 and ptr1 point into such pairs.
            Bounds.Range((nint)(link << 1), 2, _son.Length);
            uint* pair = son + (link << 1);
            if (TReach.Prefetch)
            {
                // Both children: which one the walk takes, the bytes compared below tell.
                PrefetchNode(son, pos - pair[0], cyclicPos, cyclicSize);
                PrefetchNode(son, pos - pair[1], cyclicPos, cyclicSize);
            }

            byte* pb = cur - delta;
            uint len = Math.Min(len0, len1);
            if (pb[len] == cur[len])
            {
                len = CompareLength(pb, cur, len + 1, lenLimit);
                if (len == lenLimit)
                {
                    *ptr1 = pair[0];
                    *ptr0 = pair[1];
                    return;
                }
            }

            if (pb[len] < cur[len])
            {
                *ptr1 = curMatch;
                ptr1 = pair + 1;
                curMatch = *ptr1;
                len1 = len;
            }
            else
            {
                *ptr0 = curMatch;
                ptr0 = pair;
                curMatch = *ptr0;
                len0 = len;
            }
        }
    }

    private static uint[] BuildHashTable()
    {
        uint[] table = new uint[256];
        for (uint b = 0; b < 256; b++)
        {
            uint c = b;
            for (int bit = 0; bit < 8; bit++)
            {
                c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320 : c >> 1;
            }

            table[b] = c;
        }

        return table;
    }
}
