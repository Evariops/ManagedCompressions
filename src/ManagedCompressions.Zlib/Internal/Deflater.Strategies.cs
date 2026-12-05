using System;
using System.Runtime.CompilerServices;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// zlib-ng 2.2.5's strategies: <c>deflate_stored</c> (level 0), <c>deflate_quick</c> (1),
/// <c>deflate_fast</c> (2), <c>deflate_medium</c> (3 to 6), <c>deflate_slow</c> (7 to 9),
/// <c>deflate_rle</c> and <c>deflate_huff</c>.
/// </summary>
internal sealed unsafe partial class Deflater
{
    /// <summary>zlib-ng's <c>FLUSH_BLOCK_ONLY</c>.</summary>
    private void FlushBlockOnly(int last)
    {
        TrFlushBlock(_blockStart >= 0 ? _window + (uint)_blockStart : null, (uint)((int)_strstart - _blockStart), last);
        _blockStart = (int)_strstart;
        FlushPending();
    }

    /// <summary>
    /// zlib-ng's <c>deflate_stored</c>: stored blocks, copied straight to the output when it has room for
    /// a worthy one, through the window and the pending buffer otherwise.
    /// </summary>
    private BlockState DeflateStored(int flush)
    {
        uint minBlock = Math.Min(_pendingBufSize - 5, _wSize);
        uint len, left, have;
        uint last = 0;
        uint used = AvailIn;
        do
        {
            len = MaxStored;
            have = (uint)(_biValid + 42) >> 3;
            if (AvailOut < have)
            {
                break;
            }

            have = AvailOut - have;
            left = (uint)((int)_strstart - _blockStart);
            if (len > (ulong)left + AvailIn)
            {
                len = left + AvailIn;
            }

            len = Math.Min(len, have);
            if (len < minBlock && ((len == 0 && flush != Finish) || flush == NoFlush || len != left + AvailIn))
            {
                break;
            }

            last = flush == Finish && len == left + AvailIn ? 1u : 0u;
            TrStoredBlock(null, 0, (int)last);

            // The lengths of the empty block become those of this one.
            _pending -= 4;
            PutShort((ushort)len);
            PutShort((ushort)~len);
            FlushPending();

            if (left != 0)
            {
                left = Math.Min(left, len);
                Buffer.MemoryCopy(_window + _blockStart, NextOut, left, left);
                NextOut += left;
                AvailOut -= left;
                TotalOut += left;
                _blockStart += (int)left;
                len -= left;
            }

            if (len != 0)
            {
                ReadBuf(NextOut, len);
                NextOut += len;
                AvailOut -= len;
                TotalOut += len;
            }
        }
        while (last == 0);

        used -= AvailIn;
        if (used != 0)
        {
            if (used >= _wSize)
            {
                _matches = 2;
                Buffer.MemoryCopy(NextIn - _wSize, _window, _wSize, _wSize);
                _strstart = _wSize;
                _insert = _strstart;
            }
            else
            {
                if (_windowSize - _strstart <= used)
                {
                    _strstart -= _wSize;
                    Buffer.MemoryCopy(_window + _wSize, _window, _strstart, _strstart);
                    if (_matches < 2)
                    {
                        _matches++;
                    }

                    _insert = Math.Min(_insert, _strstart);
                }

                Buffer.MemoryCopy(NextIn - used, _window + _strstart, used, used);
                _strstart += used;
                _insert += Math.Min(used, _wSize - _insert);
            }

            _blockStart = (int)_strstart;
        }

        _highWater = Math.Max(_highWater, _strstart);

        if (last != 0)
        {
            return BlockState.FinishDone;
        }

        if (flush != NoFlush && flush != Finish && AvailIn == 0 && (int)_strstart == _blockStart)
        {
            return BlockState.BlockDone;
        }

        have = _windowSize - _strstart;
        if (AvailIn > have && _blockStart >= (int)_wSize)
        {
            _blockStart -= (int)_wSize;
            _strstart -= _wSize;
            Buffer.MemoryCopy(_window + _wSize, _window, _strstart, _strstart);
            if (_matches < 2)
            {
                _matches++;
            }

            have += _wSize;
            _insert = Math.Min(_insert, _strstart);
        }

        have = Math.Min(have, AvailIn);
        if (have != 0)
        {
            ReadBuf(_window + _strstart, have);
            _strstart += have;
            _insert += Math.Min(have, _wSize - _insert);
        }

        _highWater = Math.Max(_highWater, _strstart);

        have = (uint)(_biValid + 42) >> 3;
        have = Math.Min(_pendingBufSize - have, MaxStored);
        minBlock = Math.Min(have, _wSize);
        left = (uint)((int)_strstart - _blockStart);
        if (left >= minBlock || ((left != 0 || flush == Finish) && flush != NoFlush && AvailIn == 0 && left <= have))
        {
            len = Math.Min(left, have);
            last = flush == Finish && AvailIn == 0 && len == left ? 1u : 0u;
            TrStoredBlock(_window + _blockStart, len, (int)last);
            _blockStart += (int)len;
            FlushPending();
        }

        return last != 0 ? BlockState.FinishStarted : BlockState.NeedMore;
    }

    /// <summary>zlib-ng's <c>QUICK_START_BLOCK</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void QuickStartBlock(int last)
    {
        TrEmitTree(1, last);
        _blockOpen = 1 + last;
        _blockStart = (int)_strstart;
    }

    /// <summary>
    /// zlib-ng's <c>deflate_quick</c>: static blocks, the first match of the hash chain taken when it is
    /// four bytes or more, emitted at once.
    /// </summary>
    private BlockState DeflateQuick(int flush)
    {
        int last = flush == Finish ? 1 : 0;
        if (last != 0 && _blockOpen != 2)
        {
            // QUICK_END_BLOCK(s, 0)
            if (_blockOpen != 0)
            {
                TrEmitEndBlock(DeflateTables.StaticLTree, 0);
                _blockOpen = 0;
                _blockStart = (int)_strstart;
                FlushPending();
                if (AvailOut == 0)
                {
                    return BlockState.NeedMore;
                }
            }

            QuickStartBlock(last);
        }
        else if (_blockOpen == 0 && _lookahead > 0)
        {
            QuickStartBlock(last);
        }

        CtData* ltree = DeflateTables.StaticLTree;
        CtData* dtree = DeflateTables.StaticDTree;
        for (;;)
        {
            if (_pending + ((BitBufSize + 7) >> 3) >= _pendingBufSize)
            {
                FlushPending();
                if (AvailOut == 0)
                {
                    return last != 0 && AvailIn == 0 && _biValid == 0 && _blockOpen == 0 ? BlockState.FinishStarted : BlockState.NeedMore;
                }
            }

            if (_lookahead < MinLookahead)
            {
                FillWindow();
                if (_lookahead < MinLookahead && flush == NoFlush)
                {
                    return BlockState.NeedMore;
                }

                if (_lookahead == 0)
                {
                    break;
                }

                if (_blockOpen == 0)
                {
                    QuickStartBlock(last);
                }
            }

            if (_lookahead >= WantMinMatch)
            {
                uint hashHead = QuickInsertStringMul(_strstart);
                long dist = (long)_strstart - hashHead;
                if (dist <= MaxDist && dist > 0)
                {
                    byte* strStart = _window + _strstart;
                    byte* matchStart = _window + hashHead;
                    if (Unsafe.ReadUnaligned<ushort>(strStart) == Unsafe.ReadUnaligned<ushort>(matchStart))
                    {
                        uint matchLen = Compare256(strStart + 2, matchStart + 2) + 2;
                        if (matchLen >= WantMinMatch)
                        {
                            if (matchLen > _lookahead)
                            {
                                matchLen = _lookahead;
                            }

                            if (matchLen > StdMaxMatch)
                            {
                                matchLen = StdMaxMatch;
                            }

                            EmitDist(ltree, dtree, matchLen - StdMinMatch, (uint)dist);
                            _lookahead -= matchLen;
                            _strstart += matchLen;
                            continue;
                        }
                    }
                }
            }

            EmitLit(ltree, _window[_strstart]);
            _strstart++;
            _lookahead--;
        }

        _insert = _strstart < StdMinMatch - 1 ? _strstart : StdMinMatch - 1;
        if (last != 0)
        {
            if (_blockOpen != 0)
            {
                TrEmitEndBlock(DeflateTables.StaticLTree, 1);
                _blockOpen = 0;
                _blockStart = (int)_strstart;
                FlushPending();
                if (AvailOut == 0)
                {
                    return BlockState.FinishStarted;
                }
            }

            return BlockState.FinishDone;
        }

        if (_blockOpen != 0)
        {
            TrEmitEndBlock(DeflateTables.StaticLTree, 0);
            _blockOpen = 0;
            _blockStart = (int)_strstart;
            FlushPending();
            if (AvailOut == 0)
            {
                return BlockState.NeedMore;
            }
        }

        return BlockState.BlockDone;
    }

    /// <summary>
    /// zlib-ng's <c>deflate_fast</c>: no lazy evaluation; the strings of a match are inserted only when it
    /// is short.
    /// </summary>
    private BlockState DeflateFast(int flush)
    {
        uint matchLen = 0;
        for (;;)
        {
            if (_lookahead < MinLookahead)
            {
                FillWindow();
                if (_lookahead < MinLookahead && flush == NoFlush)
                {
                    return BlockState.NeedMore;
                }

                if (_lookahead == 0)
                {
                    break;
                }
            }

            if (_lookahead >= WantMinMatch)
            {
                uint hashHead = QuickInsertStringMul(_strstart);
                long dist = (long)_strstart - hashHead;
                if (dist <= MaxDist && dist > 0 && hashHead != 0)
                {
                    matchLen = LongestMatch(hashHead);
                }
            }

            bool bflush;
            if (matchLen >= WantMinMatch)
            {
                bflush = TallyDist(_strstart - _matchStart, matchLen - StdMinMatch);
                _lookahead -= matchLen;
                if (matchLen <= _maxLazyMatch && _lookahead >= WantMinMatch)
                {
                    matchLen--;
                    _strstart++;
                    InsertStringMul(_strstart, matchLen);
                    _strstart += matchLen;
                }
                else
                {
                    _strstart += matchLen;
                    QuickInsertStringMul(_strstart + 2 - StdMinMatch);
                }

                matchLen = 0;
            }
            else
            {
                bflush = TallyLit(_window[_strstart]);
                _lookahead--;
                _strstart++;
            }

            if (bflush)
            {
                FlushBlockOnly(0);
                if (AvailOut == 0)
                {
                    return BlockState.NeedMore;
                }
            }
        }

        _insert = _strstart < StdMinMatch - 1 ? _strstart : StdMinMatch - 1;
        return FinishBlocks(flush);
    }

    /// <summary>The end every strategy but stored and quick shares: the last block, or the block so far.</summary>
    private BlockState FinishBlocks(int flush)
    {
        if (flush == Finish)
        {
            FlushBlockOnly(1);
            return AvailOut == 0 ? BlockState.FinishStarted : BlockState.FinishDone;
        }

        if (_symNext != 0)
        {
            FlushBlockOnly(0);
            if (AvailOut == 0)
            {
                return BlockState.NeedMore;
            }
        }

        return BlockState.BlockDone;
    }

    /// <summary>zlib-ng's <c>struct match</c> of deflate_medium.c: four 16-bit fields.</summary>
    private struct MediumMatch
    {
        public ushort MatchStart;
        public ushort MatchLength;
        public ushort StrStart;
        public ushort OrgStart;
    }

    private bool EmitMatch(MediumMatch match)
    {
        bool bflush = false;
        if (match.MatchLength < WantMinMatch)
        {
            while (match.MatchLength != 0)
            {
                bflush |= TallyLit(_window[match.StrStart]);
                _lookahead--;
                match.StrStart++;
                match.MatchLength--;
            }

            return bflush;
        }

        bflush |= TallyDist((uint)(match.StrStart - match.MatchStart), (uint)(match.MatchLength - StdMinMatch));
        _lookahead -= match.MatchLength;
        return bflush;
    }

    private void InsertMatch(MediumMatch match)
    {
        if (_lookahead <= (uint)(match.MatchLength + WantMinMatch))
        {
            return;
        }

        if (match.MatchLength < WantMinMatch)
        {
            match.StrStart++;
            match.MatchLength--;
            if (match.MatchLength > 0)
            {
                if (match.StrStart >= match.OrgStart)
                {
                    if (match.StrStart + match.MatchLength - 1 >= match.OrgStart)
                    {
                        InsertStringMul(match.StrStart, match.MatchLength);
                    }
                    else
                    {
                        InsertStringMul(match.StrStart, (uint)(match.OrgStart - match.StrStart + 1));
                    }
                }
            }

            return;
        }

        if (match.MatchLength <= 16 * _maxLazyMatch && _lookahead >= WantMinMatch)
        {
            match.MatchLength--;
            match.StrStart++;
            if (match.StrStart >= match.OrgStart)
            {
                if (match.StrStart + match.MatchLength - 1 >= match.OrgStart)
                {
                    InsertStringMul(match.StrStart, match.MatchLength);
                }
                else
                {
                    InsertStringMul(match.StrStart, (uint)(match.OrgStart - match.StrStart + 1));
                }
            }
            else if (match.OrgStart < match.StrStart + match.MatchLength)
            {
                InsertStringMul(match.OrgStart, (uint)(match.StrStart + match.MatchLength - match.OrgStart));
            }
        }
        else
        {
            match.StrStart += match.MatchLength;
            if (match.StrStart >= StdMinMatch - 2)
            {
                QuickInsertStringMul((uint)(match.StrStart + 2 - StdMinMatch));
            }
        }
    }

    private void FizzleMatches(ref MediumMatch current, ref MediumMatch next)
    {
        if (current.MatchLength <= 1)
        {
            return;
        }

        if (current.MatchLength > 1 + next.MatchStart)
        {
            return;
        }

        if (current.MatchLength > 1 + next.StrStart)
        {
            return;
        }

        byte* match = _window - current.MatchLength + 1 + next.MatchStart;
        byte* orig = _window - current.MatchLength + 1 + next.StrStart;
        if (*match != *orig)
        {
            return;
        }

        MediumMatch c = current;
        MediumMatch n = next;
        ushort limit = next.StrStart > MaxDist ? (ushort)(next.StrStart - (ushort)MaxDist) : (ushort)0;
        match = _window + n.MatchStart - 1;
        orig = _window + n.StrStart - 1;
        int changed = 0;
        while (*match == *orig)
        {
            if (c.MatchLength < 1)
            {
                break;
            }

            if (n.StrStart <= limit)
            {
                break;
            }

            if (n.MatchLength >= 256)
            {
                break;
            }

            if (n.MatchStart <= 1)
            {
                break;
            }

            n.StrStart--;
            n.MatchStart--;
            n.MatchLength++;
            c.MatchLength--;
            match--;
            orig--;
            changed++;
        }

        if (changed == 0)
        {
            return;
        }

        if (c.MatchLength <= 1 && n.MatchLength != 2)
        {
            n.OrgStart++;
            current = c;
            next = n;
        }
    }

    /// <summary>
    /// zlib-ng's <c>deflate_medium</c>: the match at the current position, then (from level 5) the one
    /// right after it, moved left when the two meet.
    /// </summary>
    private BlockState DeflateMedium(int flush)
    {
        MediumMatch currentMatch = default;
        MediumMatch nextMatch = default;
        bool earlyExit = _level < 5;
        for (;;)
        {
            uint hashHead;
            long dist;
            if (_lookahead < MinLookahead)
            {
                FillWindow();
                if (_lookahead < MinLookahead && flush == NoFlush)
                {
                    return BlockState.NeedMore;
                }

                if (_lookahead == 0)
                {
                    break;
                }

                nextMatch.MatchLength = 0;
            }

            if (!earlyExit && nextMatch.MatchLength > 0)
            {
                currentMatch = nextMatch;
                nextMatch.MatchLength = 0;
            }
            else
            {
                hashHead = 0;
                if (_lookahead >= WantMinMatch)
                {
                    hashHead = QuickInsertStringMul(_strstart);
                }

                currentMatch.StrStart = (ushort)_strstart;
                currentMatch.OrgStart = currentMatch.StrStart;
                dist = (long)_strstart - hashHead;
                if (dist <= MaxDist && dist > 0 && hashHead != 0)
                {
                    currentMatch.MatchLength = (ushort)LongestMatch(hashHead);
                    currentMatch.MatchStart = (ushort)_matchStart;
                    if (currentMatch.MatchLength < WantMinMatch)
                    {
                        currentMatch.MatchLength = 1;
                    }

                    if (currentMatch.MatchStart >= currentMatch.StrStart)
                    {
                        currentMatch.MatchLength = 1;
                    }
                }
                else
                {
                    currentMatch.MatchStart = 0;
                    currentMatch.MatchLength = 1;
                }
            }

            InsertMatch(currentMatch);

            if (!earlyExit && _lookahead > MinLookahead && (uint)(currentMatch.StrStart + currentMatch.MatchLength) < _windowSize - MinLookahead)
            {
                _strstart = (uint)(currentMatch.StrStart + currentMatch.MatchLength);
                hashHead = QuickInsertStringMul(_strstart);
                nextMatch.StrStart = (ushort)_strstart;
                nextMatch.OrgStart = nextMatch.StrStart;
                dist = (long)_strstart - hashHead;
                if (dist <= MaxDist && dist > 0 && hashHead != 0)
                {
                    nextMatch.MatchLength = (ushort)LongestMatch(hashHead);
                    nextMatch.MatchStart = (ushort)_matchStart;
                    if (nextMatch.MatchStart >= nextMatch.StrStart)
                    {
                        nextMatch.MatchLength = 1;
                    }

                    if (nextMatch.MatchLength < WantMinMatch)
                    {
                        nextMatch.MatchLength = 1;
                    }
                    else
                    {
                        FizzleMatches(ref currentMatch, ref nextMatch);
                    }
                }
                else
                {
                    nextMatch.MatchStart = 0;
                    nextMatch.MatchLength = 1;
                }

                _strstart = currentMatch.StrStart;
            }
            else
            {
                nextMatch.MatchLength = 0;
            }

            bool bflush = EmitMatch(currentMatch);
            _strstart += currentMatch.MatchLength;
            if (bflush)
            {
                FlushBlockOnly(0);
                if (AvailOut == 0)
                {
                    return BlockState.NeedMore;
                }
            }
        }

        _insert = _strstart < StdMinMatch - 1 ? _strstart : StdMinMatch - 1;
        return FinishBlocks(flush);
    }

    /// <summary>
    /// zlib-ng's <c>deflate_slow</c>: lazy evaluation, a match kept only when the next position has no
    /// longer one; level 9 searches with <c>longest_match_slow</c>.
    /// </summary>
    private BlockState DeflateSlow(int flush)
    {
        bool slowMatch = _maxChainLength > 1024;
        for (;;)
        {
            if (_lookahead < MinLookahead)
            {
                FillWindow();
                if (_lookahead < MinLookahead && flush == NoFlush)
                {
                    return BlockState.NeedMore;
                }

                if (_lookahead == 0)
                {
                    break;
                }
            }

            uint hashHead = 0;
            if (_lookahead >= WantMinMatch)
            {
                hashHead = QuickInsertString(_strstart);
            }

            _prevMatch = (ushort)_matchStart;
            uint matchLen = StdMinMatch - 1;
            long dist = (long)_strstart - hashHead;
            if (dist <= MaxDist && dist > 0 && _prevLength < _maxLazyMatch && hashHead != 0)
            {
                matchLen = slowMatch ? LongestMatchSlow(hashHead) : LongestMatch(hashHead);
                if (matchLen <= 5 && _strategy == Filtered)
                {
                    matchLen = StdMinMatch - 1;
                }
            }

            if (_prevLength >= StdMinMatch && matchLen <= _prevLength)
            {
                uint maxInsert = _strstart + _lookahead - StdMinMatch;
                bool bflush = TallyDist(_strstart - 1 - _prevMatch, _prevLength - StdMinMatch);
                _prevLength -= 1;
                _lookahead -= _prevLength;
                uint movFwd = _prevLength - 1;
                if (maxInsert > _strstart)
                {
                    uint insertCount = movFwd;
                    if (insertCount > maxInsert - _strstart)
                    {
                        insertCount = maxInsert - _strstart;
                    }

                    InsertString(_strstart + 1, insertCount);
                }

                _prevLength = 0;
                _matchAvailable = 0;
                _strstart += movFwd + 1;
                if (bflush)
                {
                    FlushBlockOnly(0);
                    if (AvailOut == 0)
                    {
                        return BlockState.NeedMore;
                    }
                }
            }
            else if (_matchAvailable != 0)
            {
                bool bflush = TallyLit(_window[_strstart - 1]);
                if (bflush)
                {
                    FlushBlockOnly(0);
                }

                _prevLength = matchLen;
                _strstart++;
                _lookahead--;
                if (AvailOut == 0)
                {
                    return BlockState.NeedMore;
                }
            }
            else
            {
                _prevLength = matchLen;
                _matchAvailable = 1;
                _strstart++;
                _lookahead--;
            }
        }

        if (_matchAvailable != 0)
        {
            TallyLit(_window[_strstart - 1]);
            _matchAvailable = 0;
        }

        _insert = _strstart < StdMinMatch - 1 ? _strstart : StdMinMatch - 1;
        return FinishBlocks(flush);
    }

    /// <summary>zlib-ng's <c>deflate_rle</c>: runs of the previous byte, at distance one.</summary>
    private BlockState DeflateRle(int flush)
    {
        uint matchLen = 0;
        for (;;)
        {
            if (_lookahead <= StdMaxMatch)
            {
                FillWindow();
                if (_lookahead <= StdMaxMatch && flush == NoFlush)
                {
                    return BlockState.NeedMore;
                }

                if (_lookahead == 0)
                {
                    break;
                }
            }

            if (_lookahead >= StdMinMatch && _strstart > 0)
            {
                byte* scan = _window + _strstart - 1;
                if (scan[0] == scan[1] && scan[1] == scan[2])
                {
                    matchLen = CompareRun(scan, scan + 3) + 2;
                    matchLen = Math.Min(matchLen, _lookahead);
                    matchLen = Math.Min(matchLen, (uint)StdMaxMatch);
                }
            }

            bool bflush;
            if (matchLen >= StdMinMatch)
            {
                bflush = TallyDist(1, matchLen - StdMinMatch);
                _lookahead -= matchLen;
                _strstart += matchLen;
                matchLen = 0;
            }
            else
            {
                bflush = TallyLit(_window[_strstart]);
                _lookahead--;
                _strstart++;
            }

            if (bflush)
            {
                FlushBlockOnly(0);
                if (AvailOut == 0)
                {
                    return BlockState.NeedMore;
                }
            }
        }

        _insert = 0;
        return FinishBlocks(flush);
    }

    /// <summary>zlib-ng's <c>deflate_huff</c>: literals only.</summary>
    private BlockState DeflateHuff(int flush)
    {
        for (;;)
        {
            if (_lookahead == 0)
            {
                FillWindow();
                if (_lookahead == 0)
                {
                    if (flush == NoFlush)
                    {
                        return BlockState.NeedMore;
                    }

                    break;
                }
            }

            bool bflush = TallyLit(_window[_strstart]);
            _lookahead--;
            _strstart++;
            if (bflush)
            {
                FlushBlockOnly(0);
                if (AvailOut == 0)
                {
                    return BlockState.NeedMore;
                }
            }
        }

        _insert = 0;
        return FinishBlocks(flush);
    }
}
