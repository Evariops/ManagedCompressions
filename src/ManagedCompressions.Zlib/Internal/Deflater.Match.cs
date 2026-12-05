using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// zlib-ng 2.2.5's match finder: <c>longest_match</c> and <c>longest_match_slow</c> (match_tpl.h), and
/// the byte comparisons they and the strategies use.
/// </summary>
internal sealed unsafe partial class Deflater
{
    /// <summary>zlib-ng's <c>EARLY_EXIT_TRIGGER_LEVEL</c>: below it, the first match that is not longer ends the search.</summary>
    private const int EarlyExitTriggerLevel = 5;

    /// <summary>How many of the 256 bytes after <paramref name="src0"/> and <paramref name="src1"/> are equal, from the start.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Compare256(byte* src0, byte* src1)
    {
        if (Vector256.IsHardwareAccelerated)
        {
            for (uint len = 0; len < 256; len += 32)
            {
                uint equal = Vector256.Equals(Vector256.Load(src0 + len), Vector256.Load(src1 + len)).ExtractMostSignificantBits();
                if (equal != uint.MaxValue)
                {
                    return len + (uint)BitOperations.TrailingZeroCount(~equal);
                }
            }

            return 256;
        }

        for (uint len = 0; len < 256; len += 8)
        {
            ulong diff = Unsafe.ReadUnaligned<ulong>(src0 + len) ^ Unsafe.ReadUnaligned<ulong>(src1 + len);
            if (diff != 0)
            {
                return len + ((uint)BitOperations.TrailingZeroCount(diff) >> 3);
            }
        }

        return 256;
    }

    /// <summary>zlib-ng's <c>compare256_rle</c>: how many of the 256 bytes from <paramref name="src1"/> repeat the byte at <paramref name="src0"/>.</summary>
    private static uint CompareRun(byte* src0, byte* src1)
    {
        ulong sv = 0x0101010101010101UL * *src0;
        for (uint len = 0; len < 256; len += 8)
        {
            ulong diff = sv ^ Unsafe.ReadUnaligned<ulong>(src1 + len);
            if (diff != 0)
            {
                return len + ((uint)BitOperations.TrailingZeroCount(diff) >> 3);
            }
        }

        return 256;
    }

    /// <summary>
    /// zlib-ng's <c>longest_match</c>: walks the hash chain from <paramref name="curMatch"/> for a match
    /// longer than <c>prev_length</c>; sets <c>match_start</c> and returns its length, at most the lookahead.
    /// </summary>
    private uint LongestMatch(uint curMatch)
    {
        uint strstart = _strstart;
        uint wmask = _wMask;
        byte* window = _window;
        byte* scan = window + strstart;
        byte* mbaseStart = window;
        ushort* prev = _prev;
        uint lookahead = _lookahead;

        uint bestLen = _prevLength != 0 ? _prevLength : StdMinMatch - 1;
        uint offset = bestLen - 1;
        if (bestLen >= sizeof(uint))
        {
            offset -= 2;
            if (bestLen >= sizeof(ulong))
            {
                offset -= 4;
            }
        }

        ulong scanStart = Unsafe.ReadUnaligned<ulong>(scan);
        ulong scanEnd = Unsafe.ReadUnaligned<ulong>(scan + offset);
        byte* mbaseEnd = mbaseStart + offset;

        uint chainLength = _maxChainLength;
        if (bestLen >= _goodMatch)
        {
            chainLength >>= 2;
        }

        uint niceMatch = (uint)_niceMatch;
        uint limit = strstart > MaxDist ? (ushort)(strstart - MaxDist) : 0u;
        bool earlyExit = _level < EarlyExitTriggerLevel;

        for (;;)
        {
            if (curMatch >= strstart)
            {
                break;
            }

            if (bestLen < sizeof(uint))
            {
                for (;;)
                {
                    if (Unsafe.ReadUnaligned<ushort>(mbaseEnd + curMatch) == (ushort)scanEnd
                        && Unsafe.ReadUnaligned<ushort>(mbaseStart + curMatch) == (ushort)scanStart)
                    {
                        break;
                    }

                    if (--chainLength != 0 && (curMatch = prev[curMatch & wmask]) > limit)
                    {
                        continue;
                    }

                    return bestLen;
                }
            }
            else if (bestLen >= sizeof(ulong))
            {
                for (;;)
                {
                    if (Unsafe.ReadUnaligned<ulong>(mbaseEnd + curMatch) == scanEnd
                        && Unsafe.ReadUnaligned<ulong>(mbaseStart + curMatch) == scanStart)
                    {
                        break;
                    }

                    if (--chainLength != 0 && (curMatch = prev[curMatch & wmask]) > limit)
                    {
                        continue;
                    }

                    return bestLen;
                }
            }
            else
            {
                for (;;)
                {
                    if (Unsafe.ReadUnaligned<uint>(mbaseEnd + curMatch) == (uint)scanEnd
                        && Unsafe.ReadUnaligned<uint>(mbaseStart + curMatch) == (uint)scanStart)
                    {
                        break;
                    }

                    if (--chainLength != 0 && (curMatch = prev[curMatch & wmask]) > limit)
                    {
                        continue;
                    }

                    return bestLen;
                }
            }

            uint len = Compare256(scan + 2, mbaseStart + curMatch + 2) + 2;
            if (len > bestLen)
            {
                _matchStart = curMatch;
                if (len > lookahead)
                {
                    return lookahead;
                }

                bestLen = len;
                if (bestLen >= niceMatch)
                {
                    return bestLen;
                }

                offset = bestLen - 1;
                if (bestLen >= sizeof(uint))
                {
                    offset -= 2;
                    if (bestLen >= sizeof(ulong))
                    {
                        offset -= 4;
                    }
                }

                scanEnd = Unsafe.ReadUnaligned<ulong>(scan + offset);
                mbaseEnd = mbaseStart + offset;
            }
            else if (earlyExit)
            {
                break;
            }

            if (--chainLength != 0 && (curMatch = prev[curMatch & wmask]) > limit)
            {
                continue;
            }

            return bestLen;
        }

        return bestLen;
    }

    /// <summary>
    /// zlib-ng's <c>longest_match_slow</c> (level 9): <c>longest_match</c>, which follows, for a string
    /// already matched, the chain of whichever of its positions reaches farthest back.
    /// </summary>
    private uint LongestMatchSlow(uint curMatch)
    {
        uint strstart = _strstart;
        uint wmask = _wMask;
        byte* window = _window;
        byte* scan = window + strstart;
        byte* mbaseStart = window;
        ushort* prev = _prev;
        uint lookahead = _lookahead;
        uint matchOffset = 0;

        uint bestLen = _prevLength != 0 ? _prevLength : StdMinMatch - 1;
        uint offset = bestLen - 1;
        if (bestLen >= sizeof(uint))
        {
            offset -= 2;
            if (bestLen >= sizeof(ulong))
            {
                offset -= 4;
            }
        }

        ulong scanStart = Unsafe.ReadUnaligned<ulong>(scan);
        ulong scanEnd = Unsafe.ReadUnaligned<ulong>(scan + offset);
        byte* mbaseEnd = mbaseStart + offset;

        uint chainLength = _maxChainLength;
        if (bestLen >= _goodMatch)
        {
            chainLength >>= 2;
        }

        uint niceMatch = (uint)_niceMatch;
        uint limit = strstart > MaxDist ? (ushort)(strstart - MaxDist) : 0u;
        uint limitBase = limit;
        if (bestLen >= StdMinMatch)
        {
            uint hash = UpdateHash(0, scan[1]);
            hash = UpdateHash(hash, scan[2]);
            for (uint i = 3; i <= bestLen; i++)
            {
                hash = UpdateHash(hash, scan[i]);
                uint pos = _head[hash];
                if (pos < curMatch)
                {
                    matchOffset = (ushort)(i - 2);
                    curMatch = pos;
                }
            }

            limit = (ushort)(limitBase + matchOffset);
            if (curMatch <= limit)
            {
                goto BreakMatching;
            }

            mbaseStart -= matchOffset;
            mbaseEnd -= matchOffset;
        }

        for (;;)
        {
            if (curMatch >= strstart)
            {
                break;
            }

            if (bestLen < sizeof(uint))
            {
                for (;;)
                {
                    if (Unsafe.ReadUnaligned<ushort>(mbaseEnd + curMatch) == (ushort)scanEnd
                        && Unsafe.ReadUnaligned<ushort>(mbaseStart + curMatch) == (ushort)scanStart)
                    {
                        break;
                    }

                    if (--chainLength != 0 && (curMatch = prev[curMatch & wmask]) > limit)
                    {
                        continue;
                    }

                    return bestLen;
                }
            }
            else if (bestLen >= sizeof(ulong))
            {
                for (;;)
                {
                    if (Unsafe.ReadUnaligned<ulong>(mbaseEnd + curMatch) == scanEnd
                        && Unsafe.ReadUnaligned<ulong>(mbaseStart + curMatch) == scanStart)
                    {
                        break;
                    }

                    if (--chainLength != 0 && (curMatch = prev[curMatch & wmask]) > limit)
                    {
                        continue;
                    }

                    return bestLen;
                }
            }
            else
            {
                for (;;)
                {
                    if (Unsafe.ReadUnaligned<uint>(mbaseEnd + curMatch) == (uint)scanEnd
                        && Unsafe.ReadUnaligned<uint>(mbaseStart + curMatch) == (uint)scanStart)
                    {
                        break;
                    }

                    if (--chainLength != 0 && (curMatch = prev[curMatch & wmask]) > limit)
                    {
                        continue;
                    }

                    return bestLen;
                }
            }

            uint len = Compare256(scan + 2, mbaseStart + curMatch + 2) + 2;
            if (len > bestLen)
            {
                uint matchStart = curMatch - matchOffset;
                _matchStart = matchStart;
                if (len > lookahead)
                {
                    return lookahead;
                }

                bestLen = len;
                if (bestLen >= niceMatch)
                {
                    return bestLen;
                }

                offset = bestLen - 1;
                if (bestLen >= sizeof(uint))
                {
                    offset -= 2;
                    if (bestLen >= sizeof(ulong))
                    {
                        offset -= 4;
                    }
                }

                scanEnd = Unsafe.ReadUnaligned<ulong>(scan + offset);

                // Look for a better string offset.
                if (len > StdMinMatch && matchStart + len < strstart)
                {
                    curMatch -= matchOffset;
                    matchOffset = 0;
                    uint nextPos = curMatch;
                    for (uint i = 0; i <= len - StdMinMatch; i++)
                    {
                        uint pos = prev[(curMatch + i) & wmask];
                        if (pos < nextPos)
                        {
                            if (pos <= limitBase + i)
                            {
                                goto BreakMatching;
                            }

                            nextPos = pos;
                            matchOffset = (ushort)i;
                        }
                    }

                    curMatch = nextPos;

                    byte* scanEndStr = scan + len - (StdMinMatch + 1);
                    uint hash = UpdateHash(0, scanEndStr[0]);
                    hash = UpdateHash(hash, scanEndStr[1]);
                    hash = UpdateHash(hash, scanEndStr[2]);
                    uint headPos = _head[hash];
                    if (headPos < curMatch)
                    {
                        matchOffset = (ushort)(len - (StdMinMatch + 1));
                        if (headPos <= limitBase + matchOffset)
                        {
                            goto BreakMatching;
                        }

                        curMatch = headPos;
                    }

                    limit = (ushort)(limitBase + matchOffset);
                    mbaseStart = window - matchOffset;
                    mbaseEnd = mbaseStart + offset;
                    continue;
                }

                mbaseEnd = mbaseStart + offset;
            }

            if (--chainLength != 0 && (curMatch = prev[curMatch & wmask]) > limit)
            {
                continue;
            }

            return bestLen;
        }

        return bestLen;

    BreakMatching:
        return bestLen < _lookahead ? bestLen : _lookahead;
    }
}
