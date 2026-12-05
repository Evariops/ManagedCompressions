using System;
using System.Runtime.CompilerServices;
using static ManagedCompressions.Zlib.Internal.DeflateTables;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// zlib-ng 2.2.5's trees.c and trees_emit.h: the symbol buffers, the Huffman trees built from their
/// frequencies, the choice between stored, fixed and dynamic blocks, and the 64-bit bit buffer.
/// </summary>
internal sealed unsafe partial class Deflater
{
    private const int StoredBlock = 0;
    private const int StaticTrees = 1;
    private const int DynTrees = 2;

    /// <summary>zlib-ng's <c>zng_tr_init</c>.</summary>
    private void TrInit()
    {
        _biBuf = 0;
        _biValid = 0;
        InitBlock();
    }

    /// <summary>zlib-ng's <c>init_block</c>: no symbols, every frequency 0 but the end of block's.</summary>
    private void InitBlock()
    {
        for (int n = 0; n < LCodes; n++)
        {
            _dynLTree[n].FreqCode = 0;
        }

        for (int n = 0; n < DCodes; n++)
        {
            _dynDTree[n].FreqCode = 0;
        }

        for (int n = 0; n < BlCodes; n++)
        {
            _blTree[n].FreqCode = 0;
        }

        _dynLTree[EndBlock].FreqCode = 1;
        _optLen = 0;
        _staticLen = 0;
        _symNext = 0;
        _matches = 0;
    }

    /// <summary>zlib-ng's <c>zng_tr_tally_lit</c>: true when the symbol buffer is full.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TallyLit(byte c)
    {
        _dBuf[_symNext] = 0;
        _lBuf[_symNext++] = c;
        _dynLTree[c].FreqCode++;
        return _symNext == _symEnd;
    }

    /// <summary>zlib-ng's <c>zng_tr_tally_dist</c>: <paramref name="len"/> is the length less 3.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TallyDist(uint dist, uint len)
    {
        _dBuf[_symNext] = (ushort)dist;
        _lBuf[_symNext++] = (byte)len;
        _matches++;
        dist--;
        _dynLTree[LengthCode[len] + Literals + 1].FreqCode++;
        _dynDTree[DCode(dist)].FreqCode++;
        return _symNext == _symEnd;
    }

    /// <summary>zlib-ng's <c>send_bits</c>, on the bit buffer held in locals.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SendBits(ulong val, uint len, ref ulong biBuf, ref uint biValid)
    {
        uint totalBits = biValid + len;
        if (totalBits < BitBufSize && biValid < BitBufSize)
        {
            biBuf |= val << (int)biValid;
            biValid = totalBits;
        }
        else if (biValid >= BitBufSize)
        {
            PutUInt64(biBuf);
            biBuf = val;
            biValid = len;
        }
        else
        {
            biBuf |= val << (int)biValid;
            PutUInt64(biBuf);
            biBuf = val >> (int)(BitBufSize - biValid);
            biValid = totalBits - BitBufSize;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SendCode(int c, CtData* tree, ref ulong biBuf, ref uint biValid) =>
        SendBits(tree[c].FreqCode, tree[c].DadLen, ref biBuf, ref biValid);

    /// <summary>zlib-ng's <c>zng_emit_lit</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EmitLit(CtData* ltree, uint c)
    {
        ulong biBuf = _biBuf;
        uint biValid = (uint)_biValid;
        SendCode((int)c, ltree, ref biBuf, ref biValid);
        _biValid = (int)biValid;
        _biBuf = biBuf;
    }

    /// <summary>zlib-ng's <c>zng_emit_dist</c>: the length code and the distance code in one write.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EmitDist(CtData* ltree, CtData* dtree, uint lc, uint dist)
    {
        ulong biBuf = _biBuf;
        uint biValid = (uint)_biValid;
        uint code = LengthCode[lc];
        uint c = code + Literals + 1;
        ulong matchBits = ltree[c].FreqCode;
        uint matchBitsLen = ltree[c].DadLen;
        uint extra = (uint)ExtraLBitsInt[code];
        if (extra != 0)
        {
            lc -= (uint)BaseLength[code];
            matchBits |= (ulong)lc << (int)matchBitsLen;
            matchBitsLen += extra;
        }

        dist--;
        code = DCode(dist);
        matchBits |= (ulong)dtree[code].FreqCode << (int)matchBitsLen;
        matchBitsLen += dtree[code].DadLen;
        extra = (uint)ExtraDBitsInt[code];
        if (extra != 0)
        {
            dist -= (uint)BaseDist[code];
            matchBits |= (ulong)dist << (int)matchBitsLen;
            matchBitsLen += extra;
        }

        SendBits(matchBits, matchBitsLen, ref biBuf, ref biValid);
        _biValid = (int)biValid;
        _biBuf = biBuf;
    }

    /// <summary>zlib-ng's <c>zng_emit_end_block</c>.</summary>
    private void EmitEndBlock(CtData* ltree)
    {
        ulong biBuf = _biBuf;
        uint biValid = (uint)_biValid;
        SendCode(EndBlock, ltree, ref biBuf, ref biValid);
        _biValid = (int)biValid;
        _biBuf = biBuf;
    }

    /// <summary>zlib-ng's <c>zng_tr_emit_tree</c>: the three bits of a block header.</summary>
    private void TrEmitTree(int type, int last)
    {
        ulong biBuf = _biBuf;
        uint biValid = (uint)_biValid;
        SendBits((ulong)((type << 1) + last), 3, ref biBuf, ref biValid);
        _biValid = (int)biValid;
        _biBuf = biBuf;
    }

    /// <summary>zlib-ng's <c>zng_tr_emit_end_block</c>.</summary>
    private void TrEmitEndBlock(CtData* ltree, int last)
    {
        EmitEndBlock(ltree);
        if (last != 0)
        {
            BiWindup();
        }
    }

    /// <summary>zlib-ng's <c>bi_windup</c>: the bit buffer flushed to a byte boundary.</summary>
    private void BiWindup()
    {
        if (_biValid > 56)
        {
            PutUInt64(_biBuf);
        }
        else
        {
            if (_biValid > 24)
            {
                PutUInt32((uint)_biBuf);
                _biBuf >>= 32;
                _biValid -= 32;
            }

            if (_biValid > 8)
            {
                PutShort((ushort)_biBuf);
                _biBuf >>= 16;
                _biValid -= 16;
            }

            if (_biValid > 0)
            {
                PutByte((byte)_biBuf);
            }
        }

        _biBuf = 0;
        _biValid = 0;
    }

    /// <summary>zlib-ng's <c>zng_tr_flush_bits</c>: the whole bytes of the bit buffer, at most 7 bits left.</summary>
    private void TrFlushBits()
    {
        if (_biValid >= 48)
        {
            PutUInt32((uint)_biBuf);
            PutShort((ushort)(_biBuf >> 32));
            _biBuf >>= 48;
            _biValid -= 48;
        }
        else if (_biValid >= 32)
        {
            PutUInt32((uint)_biBuf);
            _biBuf >>= 32;
            _biValid -= 32;
        }

        if (_biValid >= 16)
        {
            PutShort((ushort)_biBuf);
            _biBuf >>= 16;
            _biValid -= 16;
        }

        if (_biValid >= 8)
        {
            PutByte((byte)_biBuf);
            _biBuf >>= 8;
            _biValid -= 8;
        }
    }

    /// <summary>zlib-ng's <c>zng_tr_stored_block</c>: a stored block, its bytes copied to the pending buffer.</summary>
    private void TrStoredBlock(byte* buf, uint storedLen, int last)
    {
        TrEmitTree(StoredBlock, last);
        BiWindup();
        PutShort((ushort)storedLen);
        PutShort((ushort)~storedLen);
        if (storedLen != 0)
        {
            ManagedCompressions.Internal.Bounds.Range((nint)_pending, (nint)storedLen, (nint)(_litBufsize * 5));
            Buffer.MemoryCopy(buf, _pendingBuf + _pending, storedLen, storedLen);
            _pending += storedLen;
        }
    }

    /// <summary>zlib-ng's <c>zng_tr_align</c>: an empty fixed block, for <c>Z_PARTIAL_FLUSH</c>.</summary>
    private void TrAlign()
    {
        TrEmitTree(StaticTrees, 0);
        TrEmitEndBlock(StaticLTree, 0);
        TrFlushBits();
    }

    /// <summary>
    /// zlib-ng's <c>zng_tr_flush_block</c>: the block of the symbols so far, stored, fixed or dynamic,
    /// whichever is smallest.
    /// </summary>
    private void TrFlushBlock(byte* buf, uint storedLen, int last)
    {
        ulong optLenb;
        ulong staticLenb;
        int maxBlindex = 0;
        if (_symNext == 0)
        {
            optLenb = staticLenb = 0;
            _staticLen = 7;
        }
        else if (_level > 0)
        {
            _lMaxCode = BuildTree(_dynLTree, StaticLTree, ExtraLBitsInt, Literals + 1, LCodes, MaxBits);
            _dMaxCode = BuildTree(_dynDTree, StaticDTree, ExtraDBitsInt, 0, DCodes, MaxBits);
            maxBlindex = BuildBlTree();
            optLenb = (_optLen + 3 + 7) >> 3;
            staticLenb = (_staticLen + 3 + 7) >> 3;
            if (staticLenb <= optLenb || _strategy == Fixed)
            {
                optLenb = staticLenb;
            }
        }
        else
        {
            optLenb = staticLenb = (ulong)storedLen + 5;
        }

        if ((ulong)storedLen + 4 <= optLenb && buf != null)
        {
            TrStoredBlock(buf, storedLen, last);
        }
        else if (staticLenb == optLenb)
        {
            TrEmitTree(StaticTrees, last);
            CompressBlock(StaticLTree, StaticDTree);
        }
        else
        {
            TrEmitTree(DynTrees, last);
            SendAllTrees(_lMaxCode + 1, _dMaxCode + 1, maxBlindex + 1);
            CompressBlock(_dynLTree, _dynDTree);
        }

        InitBlock();
        if (last != 0)
        {
            BiWindup();
        }
    }

    /// <summary>zlib-ng's <c>compress_block</c>: the symbols, then the end of block.</summary>
    private void CompressBlock(CtData* ltree, CtData* dtree)
    {
        uint sx = 0;
        if (_symNext != 0)
        {
            do
            {
                uint dist = _dBuf[sx];
                uint lc = _lBuf[sx++];
                if (dist == 0)
                {
                    EmitLit(ltree, lc);
                }
                else
                {
                    EmitDist(ltree, dtree, lc, dist);
                }
            }
            while (sx < _symNext);
        }

        EmitEndBlock(ltree);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Smaller(CtData* tree, int n, int m) =>
        tree[n].FreqCode < tree[m].FreqCode || (tree[n].FreqCode == tree[m].FreqCode && _depth[n] <= _depth[m]);

    /// <summary>zlib-ng's <c>pqdownheap</c>.</summary>
    private void PqDownHeap(CtData* tree, int k)
    {
        int v = _heap[k];
        int j = k << 1;
        while (j <= _heapLen)
        {
            if (j < _heapLen && Smaller(tree, _heap[j + 1], _heap[j]))
            {
                j++;
            }

            if (Smaller(tree, v, _heap[j]))
            {
                break;
            }

            _heap[k] = _heap[j];
            k = j;
            j <<= 1;
        }

        _heap[k] = v;
    }

    /// <summary>zlib-ng's <c>gen_bitlen</c>: the code lengths, limited to <paramref name="maxLength"/>.</summary>
    private void GenBitlen(CtData* tree, int maxCode, CtData* stree, int* extra, int extraBase, uint maxLength)
    {
        for (int b = 0; b <= MaxBits; b++)
        {
            _blCount[b] = 0;
        }

        tree[_heap[_heapMax]].DadLen = 0;
        int overflow = 0;
        int h;
        for (h = _heapMax + 1; h < HeapSize; h++)
        {
            int n = _heap[h];
            uint bits = tree[tree[n].DadLen].DadLen + 1u;
            if (bits > maxLength)
            {
                bits = maxLength;
                overflow++;
            }

            tree[n].DadLen = (ushort)bits;
            if (n > maxCode)
            {
                continue;
            }

            _blCount[bits]++;
            int xbits = 0;
            if (n >= extraBase)
            {
                xbits = extra[n - extraBase];
            }

            ushort f = tree[n].FreqCode;
            _optLen += (ulong)f * (uint)(bits + xbits);
            if (stree != null)
            {
                _staticLen += (ulong)f * (uint)(stree[n].DadLen + xbits);
            }
        }

        if (overflow == 0)
        {
            return;
        }

        do
        {
            uint bits = maxLength - 1;
            while (_blCount[bits] == 0)
            {
                bits--;
            }

            _blCount[bits]--;
            _blCount[bits + 1] += 2;
            _blCount[maxLength]--;
            overflow -= 2;
        }
        while (overflow > 0);

        for (uint bits = maxLength; bits != 0; bits--)
        {
            int n = _blCount[bits];
            while (n != 0)
            {
                int m = _heap[--h];
                if (m > maxCode)
                {
                    continue;
                }

                if (tree[m].DadLen != bits)
                {
                    _optLen += (ulong)(bits * tree[m].FreqCode);
                    _optLen -= (ulong)(tree[m].DadLen * tree[m].FreqCode);
                    tree[m].DadLen = (ushort)bits;
                }

                n--;
            }
        }
    }

    /// <summary>zlib-ng's <c>build_tree</c>: the Huffman tree of the frequencies; returns its largest code.</summary>
    private int BuildTree(CtData* tree, CtData* stree, int* extra, int extraBase, int elems, uint maxLength)
    {
        int n;
        int m;
        int maxCode = -1;
        int node;
        _heapLen = 0;
        _heapMax = HeapSize;
        for (n = 0; n < elems; n++)
        {
            if (tree[n].FreqCode != 0)
            {
                _heap[++_heapLen] = maxCode = n;
                _depth[n] = 0;
            }
            else
            {
                tree[n].DadLen = 0;
            }
        }

        while (_heapLen < 2)
        {
            node = _heap[++_heapLen] = maxCode < 2 ? ++maxCode : 0;
            tree[node].FreqCode = 1;
            _depth[node] = 0;
            _optLen--;
            if (stree != null)
            {
                _staticLen -= stree[node].DadLen;
            }
        }

        for (n = _heapLen / 2; n >= 1; n--)
        {
            PqDownHeap(tree, n);
        }

        node = elems;
        do
        {
            n = _heap[1];
            _heap[1] = _heap[_heapLen--];
            PqDownHeap(tree, 1);
            m = _heap[1];
            _heap[--_heapMax] = n;
            _heap[--_heapMax] = m;
            tree[node].FreqCode = (ushort)(tree[n].FreqCode + tree[m].FreqCode);
            _depth[node] = (byte)((_depth[n] >= _depth[m] ? _depth[n] : _depth[m]) + 1);
            tree[n].DadLen = tree[m].DadLen = (ushort)node;
            _heap[1] = node++;
            PqDownHeap(tree, 1);
        }
        while (_heapLen >= 2);

        _heap[--_heapMax] = _heap[1];
        GenBitlen(tree, maxCode, stree, extra, extraBase, maxLength);
        GenCodes(tree, maxCode, _blCount);
        return maxCode;
    }

    /// <summary>zlib-ng's <c>scan_tree</c>: the frequencies of the code-length code for a tree.</summary>
    private void ScanTree(CtData* tree, int maxCode)
    {
        int prevlen = -1;
        int nextlen = tree[0].DadLen;
        ushort count = 0;
        ushort maxCount = 7;
        ushort minCount = 4;
        if (nextlen == 0)
        {
            maxCount = 138;
            minCount = 3;
        }

        tree[maxCode + 1].DadLen = 0xFFFF;
        for (int n = 0; n <= maxCode; n++)
        {
            int curlen = nextlen;
            nextlen = tree[n + 1].DadLen;
            if (++count < maxCount && curlen == nextlen)
            {
                continue;
            }
            else if (count < minCount)
            {
                _blTree[curlen].FreqCode += count;
            }
            else if (curlen != 0)
            {
                if (curlen != prevlen)
                {
                    _blTree[curlen].FreqCode++;
                }

                _blTree[Rep3To6].FreqCode++;
            }
            else if (count <= 10)
            {
                _blTree[RepZ3To10].FreqCode++;
            }
            else
            {
                _blTree[RepZ11To138].FreqCode++;
            }

            count = 0;
            prevlen = curlen;
            if (nextlen == 0)
            {
                maxCount = 138;
                minCount = 3;
            }
            else if (curlen == nextlen)
            {
                maxCount = 6;
                minCount = 3;
            }
            else
            {
                maxCount = 7;
                minCount = 4;
            }
        }
    }

    /// <summary>zlib-ng's <c>send_tree</c>: a tree's code lengths, in the code-length code.</summary>
    private void SendTree(CtData* tree, int maxCode)
    {
        int prevlen = -1;
        int nextlen = tree[0].DadLen;
        int count = 0;
        int maxCount = 7;
        int minCount = 4;
        if (nextlen == 0)
        {
            maxCount = 138;
            minCount = 3;
        }

        ulong biBuf = _biBuf;
        uint biValid = (uint)_biValid;
        for (int n = 0; n <= maxCode; n++)
        {
            int curlen = nextlen;
            nextlen = tree[n + 1].DadLen;
            if (++count < maxCount && curlen == nextlen)
            {
                continue;
            }
            else if (count < minCount)
            {
                do
                {
                    SendCode(curlen, _blTree, ref biBuf, ref biValid);
                }
                while (--count != 0);
            }
            else if (curlen != 0)
            {
                if (curlen != prevlen)
                {
                    SendCode(curlen, _blTree, ref biBuf, ref biValid);
                    count--;
                }

                SendCode(Rep3To6, _blTree, ref biBuf, ref biValid);
                SendBits((ulong)(count - 3), 2, ref biBuf, ref biValid);
            }
            else if (count <= 10)
            {
                SendCode(RepZ3To10, _blTree, ref biBuf, ref biValid);
                SendBits((ulong)(count - 3), 3, ref biBuf, ref biValid);
            }
            else
            {
                SendCode(RepZ11To138, _blTree, ref biBuf, ref biValid);
                SendBits((ulong)(count - 11), 7, ref biBuf, ref biValid);
            }

            count = 0;
            prevlen = curlen;
            if (nextlen == 0)
            {
                maxCount = 138;
                minCount = 3;
            }
            else if (curlen == nextlen)
            {
                maxCount = 6;
                minCount = 3;
            }
            else
            {
                maxCount = 7;
                minCount = 4;
            }
        }

        _biBuf = biBuf;
        _biValid = (int)biValid;
    }

    /// <summary>zlib-ng's <c>build_bl_tree</c>: returns the index in <c>bl_order</c> of the last code length sent.</summary>
    private int BuildBlTree()
    {
        ScanTree(_dynLTree, _lMaxCode);
        ScanTree(_dynDTree, _dMaxCode);
        _blMaxCode = BuildTree(_blTree, null, ExtraBlBitsInt, 0, BlCodes, MaxBlBits);
        int maxBlindex;
        for (maxBlindex = BlCodes - 1; maxBlindex >= 3; maxBlindex--)
        {
            if (_blTree[BlOrder[maxBlindex]].DadLen != 0)
            {
                break;
            }
        }

        _optLen += (3 * ((ulong)maxBlindex + 1)) + 5 + 5 + 4;
        return maxBlindex;
    }

    /// <summary>zlib-ng's <c>send_all_trees</c>: the header of a dynamic block.</summary>
    private void SendAllTrees(int lcodes, int dcodes, int blcodes)
    {
        ulong biBuf = _biBuf;
        uint biValid = (uint)_biValid;
        SendBits((ulong)(lcodes - 257), 5, ref biBuf, ref biValid);
        SendBits((ulong)(dcodes - 1), 5, ref biBuf, ref biValid);
        SendBits((ulong)(blcodes - 4), 4, ref biBuf, ref biValid);
        for (int rank = 0; rank < blcodes; rank++)
        {
            SendBits(_blTree[BlOrder[rank]].DadLen, 3, ref biBuf, ref biValid);
        }

        _biBuf = biBuf;
        _biValid = (int)biValid;
        SendTree(_dynLTree, lcodes - 1);
        SendTree(_dynDTree, dcodes - 1);
    }
}
