using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Xz.Internal;

/// <summary>
/// liblzma 5.8.5's LZMA encoder as LZMA2 runs it (<c>lzma_encoder.c</c>, <c>range_encoder.h</c>,
/// <c>lzma_encoder_optimum_fast.c</c>, <c>lzma_encoder_optimum_normal.c</c>): the same decisions,
/// symbol for symbol, so the same bytes.
/// </summary>
/// <remarks>
/// The range encoder writes straight into the chunk's buffer, which has room for any chunk: liblzma
/// queues each symbol's bits and writes them out when there is room, which changes nothing of the
/// bytes nor of when a chunk ends.
/// </remarks>
internal sealed unsafe partial class LzmaSymbolEncoder
{
    // liblzma's lzma_common.h and range_common.h, as the decoder has them.
    private const int States = 12;
    private const int LiteralStates = 7;
    private const int PosStatesMax = 16;
    private const uint TopValue = 1u << 24;
    private const int BitModelTotalBits = 11;
    private const uint BitModelTotal = 1u << BitModelTotalBits;
    private const int MoveBits = 5;
    public const uint MatchLenMin = 2;
    public const uint MatchLenMax = 273;
    private const int DistStates = 4;
    private const int DistSlotBits = 6;
    private const int DistModelStart = 4;
    private const int DistModelEnd = 14;
    private const int FullDistances = 128;
    private const int AlignBits = 4;
    private const int AlignSize = 1 << AlignBits;
    private const uint AlignMask = AlignSize - 1;
    private const int Reps = 4;
    private const int LenLowSymbols = 8;
    private const int LenMidSymbols = 8;
    private const int LenSymbols = 8 + 8 + 256;

    /// <summary>The positions the normal parser plans ahead: <c>OPTS</c>.</summary>
    public const int Opts = 1 << 12;

    /// <summary>What an encoding step may read past its start: <c>LOOP_INPUT_MAX</c>.</summary>
    public const int LoopInputMax = Opts + 1;

    /// <summary>LZMA2's largest chunk of compressed data.</summary>
    public const int ChunkMax = 1 << 16;

    // The probabilities, one table, laid out as the decoder's.
    private const int IsMatch = 0;
    private const int IsRep = IsMatch + (States * PosStatesMax);
    private const int IsRep0 = IsRep + States;
    private const int IsRep1 = IsRep0 + States;
    private const int IsRep2 = IsRep1 + States;
    private const int IsRep0Long = IsRep2 + States;
    private const int DistSlot = IsRep0Long + (States * PosStatesMax);
    private const int DistSpecial = DistSlot + (DistStates << DistSlotBits);
    private const int Align = DistSpecial + (FullDistances - DistModelEnd);
    private const int MatchLenCoder = Align + AlignSize;
    private const int RepLenCoder = MatchLenCoder + LenCoderSize;
    private const int Literal = RepLenCoder + LenCoderSize;
    private const int LiteralCoderSize = 0x300;
    private const int ProbabilityCount = Literal + (LiteralCoderSize << 4);
    private const int LenChoice = 0;
    private const int LenChoice2 = 1;
    private const int LenLow = 2;
    private const int LenMid = LenLow + (PosStatesMax << 3);
    private const int LenHigh = LenMid + (PosStatesMax << 3);
    private const int LenCoderSize = LenHigh + 256;

    private readonly ushort[] _probs = GC.AllocateUninitializedArray<ushort>(ProbabilityCount, pinned: true);
    private readonly LzmaMatch[] _matches = GC.AllocateUninitializedArray<LzmaMatch>((int)MatchLenMax + 1, pinned: true);

    // The range encoder: rc_reset's state, and where it writes.
    private ulong _low;
    private ulong _cacheSize;
    private uint _range;
    private byte _cache;
    private byte* _out;
    private int _outPos;

    private uint _state;
    private uint _rep0;
    private uint _rep1;
    private uint _rep2;
    private uint _rep3;
    private uint _matchesCount;
    private uint _longestMatchLength;
    private bool _fastMode;
    private bool _isInitialized;
    private uint _posMask;
    private int _lc;
    private uint _literalMask;

    /// <summary>The content encoded since the stream's start: positions for the contexts.</summary>
    private ulong _uncompSize;

    /// <summary>
    /// Takes the options a new stream starts with, as <c>lzma_lzma_encoder_create</c> does: the mode and
    /// the price tables' sizes, then a reset.
    /// </summary>
    public void Create(in LzmaEncoderOptions options)
    {
        _fastMode = options.Mode == LzmaMode.Fast;
        if (!_fastMode)
        {
            CreateNormal(options);
        }

        _isInitialized = false;
        _uncompSize = 0;
        Reset(options.Lc, options.Lp, options.Pb);
    }

    /// <summary>Resets the state and the probabilities with these properties: <c>lzma_lzma_encoder_reset</c>.</summary>
    public void Reset(int lc, int lp, int pb)
    {
        _posMask = (1u << pb) - 1;
        _lc = lc;
        _literalMask = (0x100u << lp) - (0x100u >> lc);
        ResetRangeEncoder();
        _state = 0;
        _rep0 = _rep1 = _rep2 = _rep3 = 0;
        _probs.AsSpan(0, Literal + (LiteralCoderSize << (lc + lp))).Fill((ushort)(BitModelTotal >> 1));
        if (!_fastMode)
        {
            ResetNormal(1u << pb);
        }
    }

    private void ResetRangeEncoder()
    {
        _low = 0;
        _cacheSize = 1;
        _range = uint.MaxValue;
        _cache = 0;
    }

    /// <summary>The bytes the range encoder still holds: <c>rc_pending</c>.</summary>
    private ulong Pending => _cacheSize + 5 - 1;

    /// <summary>
    /// Encodes symbols from the window into <paramref name="output"/>, as <c>lzma_lzma_encode</c> does
    /// for LZMA2: until the input to encode runs out (false: more input needed), or the chunk is full
    /// or reaches <paramref name="limit"/>, its end then flushed (true).
    /// </summary>
    /// <param name="mf">The window.</param>
    /// <param name="output">The chunk's buffer, from its LZMA data's start.</param>
    /// <param name="outPos">The chunk's compressed bytes so far.</param>
    /// <param name="limit">The window position where the chunk must end, as LZMA2 sets it.</param>
    public bool Encode(LzWindow mf, byte* output, ref int outPos, uint limit)
    {
        _out = output;
        _outPos = outPos;
        try
        {
            if (!_isInitialized && !EncodeInit(mf))
            {
                return false;
            }

            while (true)
            {
                if (mf.ReadPos - mf.ReadAhead >= limit || (ulong)_outPos + Pending >= ChunkMax - LoopInputMax)
                {
                    break;
                }

                if (mf.ReadPos >= mf.ReadLimit)
                {
                    if (mf.Action == LzWindow.ActionRun)
                    {
                        return false;
                    }

                    if (mf.ReadAhead == 0)
                    {
                        break;
                    }
                }

                uint len;
                uint back;
                if (_fastMode)
                {
                    OptimumFast(mf, out back, out len);
                }
                else
                {
                    OptimumNormal(mf, out back, out len, (uint)_uncompSize);
                }

                EncodeSymbol(mf, back, len, (uint)_uncompSize);
                _uncompSize += len;
            }

            Flush();
            return true;
        }
        finally
        {
            outPos = _outPos;
        }
    }

    /// <summary>The most a symbol, the end marker or the range encoder's flush adds to the output, with room to spare.</summary>
    public const int SymbolBytesMax = 64;

    /// <summary>
    /// Encodes symbols from the window into <paramref name="output"/>, as <c>lzma_lzma_encode</c> does
    /// for LZMA1, a stream without chunks: until the input to encode runs out or the output has less
    /// than <see cref="SymbolBytesMax"/> left past what the range encoder holds (false: the caller
    /// brings input or takes the output, then calls again), or, finishing, until the window is encoded:
    /// then the end of payload marker when <paramref name="endMarker"/>, and the range encoder's
    /// last bytes (true).
    /// </summary>
    /// <param name="mf">The window.</param>
    /// <param name="output">Where the bytes go.</param>
    /// <param name="outPos">The bytes in <paramref name="output"/> so far.</param>
    /// <param name="capacity">The size of <paramref name="output"/>, more than <see cref="SymbolBytesMax"/>.</param>
    /// <param name="endMarker">Whether the stream ends with the end of payload marker.</param>
    public bool EncodeStream(LzWindow mf, byte* output, ref int outPos, int capacity, bool endMarker)
    {
        _out = output;
        _outPos = outPos;
        try
        {
            if (!_isInitialized && !EncodeInit(mf))
            {
                return false;
            }

            while (true)
            {
                if ((ulong)_outPos + Pending + SymbolBytesMax > (ulong)capacity)
                {
                    return false;
                }

                if (mf.ReadPos >= mf.ReadLimit)
                {
                    if (mf.Action == LzWindow.ActionRun)
                    {
                        return false;
                    }

                    if (mf.ReadAhead == 0)
                    {
                        break;
                    }
                }

                uint len;
                uint back;
                if (_fastMode)
                {
                    OptimumFast(mf, out back, out len);
                }
                else
                {
                    OptimumNormal(mf, out back, out len, (uint)_uncompSize);
                }

                EncodeSymbol(mf, back, len, (uint)_uncompSize);
                _uncompSize += len;
            }

            if (endMarker)
            {
                // encode_eopm: a match of the shortest length at the distance 2^32 - 1.
                uint posState = (uint)_uncompSize & _posMask;
                fixed (ushort* probs = _probs)
                {
                    Bit(probs + IsMatch + (_state << 4) + posState, 1);
                    Bit(probs + IsRep + _state, 0);
                    EncodeMatch(probs, posState, uint.MaxValue, MatchLenMin);
                }
            }

            Flush();
            return true;
        }
        finally
        {
            outPos = _outPos;
        }
    }

    /// <summary>The stream's first byte, a literal, before the window has more: <c>encode_init</c>.</summary>
    private bool EncodeInit(LzWindow mf)
    {
        if (mf.ReadPos == mf.ReadLimit)
        {
            if (mf.Action == LzWindow.ActionRun)
            {
                return false;
            }
        }
        else
        {
            mf.SkipAhead(1);
            mf.ReadAhead = 0;
            fixed (ushort* probs = _probs)
            {
                Bit(probs + IsMatch, 0);
                BitTree(probs + Literal, 8, mf.Buffer[0]);
            }

            ++_uncompSize;
        }

        _isInitialized = true;
        return true;
    }

    private void EncodeSymbol(LzWindow mf, uint back, uint len, uint position)
    {
        uint posState = position & _posMask;
        fixed (ushort* probs = _probs)
        fixed (byte* buffer = mf.Buffer)
        {
            if (back == uint.MaxValue)
            {
                Bit(probs + IsMatch + (_state << 4) + posState, 0);
                EncodeLiteral(probs, buffer, mf.ReadPos - mf.ReadAhead, position);
            }
            else
            {
                Bit(probs + IsMatch + (_state << 4) + posState, 1);
                if (back < Reps)
                {
                    Bit(probs + IsRep + _state, 1);
                    EncodeRepMatch(probs, posState, back, len);
                }
                else
                {
                    Bit(probs + IsRep + _state, 0);
                    EncodeMatch(probs, posState, back - Reps, len);
                }
            }
        }

        mf.ReadAhead -= len;
    }

    private void EncodeLiteral(ushort* probs, byte* buffer, uint at, uint position)
    {
        uint curByte = buffer[at];
        uint previous = buffer[at - 1];
        ushort* subcoder = probs + Literal + (3 * ((((position << 8) + previous) & _literalMask) << _lc));
        if (_state < LiteralStates)
        {
            _state = _state <= 3 ? 0 : _state - 3;
            BitTree(subcoder, 8, curByte);
        }
        else
        {
            _state = _state <= 9 ? _state - 3 : _state - 6;
            uint matchByte = buffer[at - _rep0 - 1];
            uint offset = 0x100;
            uint symbol = curByte + (1u << 8);
            uint range = _range;
            ulong low = _low;
            do
            {
                matchByte <<= 1;
                uint matchBit = matchByte & offset;
                uint index = offset + matchBit + (symbol >> 8);
                Bit(ref range, ref low, subcoder + index, (symbol >> 7) & 1);
                symbol <<= 1;
                offset &= ~(matchByte ^ symbol);
            }
            while (symbol < (1u << 16));

            _range = range;
            _low = low;
        }
    }

    private void EncodeMatch(ushort* probs, uint posState, uint distance, uint len)
    {
        _state = _state < LiteralStates ? 7u : 10u;
        EncodeLength(probs + MatchLenCoder, posState, len, isRep: false);
        uint distSlot = GetDistSlot(distance);
        uint distState = len < DistStates + MatchLenMin ? len - MatchLenMin : DistStates - 1;
        BitTree(probs + DistSlot + (distState << DistSlotBits), DistSlotBits, distSlot);
        if (distSlot >= DistModelStart)
        {
            int footerBits = (int)(distSlot >> 1) - 1;
            uint baseDist = (2 | (distSlot & 1)) << footerBits;
            uint reduced = distance - baseDist;
            if (distSlot < DistModelEnd)
            {
                ReverseBitTree(probs + DistSpecial + ((nint)baseDist - (nint)distSlot - 1), footerBits, reduced);
            }
            else
            {
                Direct(reduced >> AlignBits, footerBits - AlignBits);
                ReverseBitTree(probs + Align, AlignBits, reduced & AlignMask);
                ++_alignPriceCount;
            }
        }

        _rep3 = _rep2;
        _rep2 = _rep1;
        _rep1 = _rep0;
        _rep0 = distance;
        ++_matchPriceCount;
    }

    private void EncodeRepMatch(ushort* probs, uint posState, uint rep, uint len)
    {
        if (rep == 0)
        {
            Bit(probs + IsRep0 + _state, 0);
            Bit(probs + IsRep0Long + (_state << 4) + posState, len != 1 ? 1u : 0u);
        }
        else
        {
            uint distance = rep switch { 1 => _rep1, 2 => _rep2, _ => _rep3 };
            Bit(probs + IsRep0 + _state, 1);
            if (rep == 1)
            {
                Bit(probs + IsRep1 + _state, 0);
            }
            else
            {
                Bit(probs + IsRep1 + _state, 1);
                Bit(probs + IsRep2 + _state, rep - 2);
                if (rep == 3)
                {
                    _rep3 = _rep2;
                }

                _rep2 = _rep1;
            }

            _rep1 = _rep0;
            _rep0 = distance;
        }

        if (len == 1)
        {
            _state = _state < LiteralStates ? 9u : 11u;
        }
        else
        {
            EncodeLength(probs + RepLenCoder, posState, len, isRep: true);
            _state = _state < LiteralStates ? 8u : 11u;
        }
    }

    private void EncodeLength(ushort* coder, uint posState, uint len, bool isRep)
    {
        // liblzma queues a symbol's bits and applies them to the probabilities after the symbol: the
        // prices it updates as the length is encoded are those of the probabilities before its bits.
        if (!_fastMode)
        {
            LengthPrices prices = isRep ? _repLenPrices : _matchLenPrices;
            if (--prices.Counters[posState] == 0)
            {
                UpdateLengthPrices(coder, prices, posState);
            }
        }

        len -= MatchLenMin;
        if (len < LenLowSymbols)
        {
            Bit(coder + LenChoice, 0);
            BitTree(coder + LenLow + (posState << 3), 3, len);
        }
        else
        {
            Bit(coder + LenChoice, 1);
            len -= LenLowSymbols;
            if (len < LenMidSymbols)
            {
                Bit(coder + LenChoice2, 0);
                BitTree(coder + LenMid + (posState << 3), 3, len);
            }
            else
            {
                Bit(coder + LenChoice2, 1);
                BitTree(coder + LenHigh, 8, len - LenMidSymbols);
            }
        }
    }

    /// <summary>The slot of a distance: its highest bit's position, twice, and the bit below it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint GetDistSlot(uint dist)
    {
        if (dist <= 4)
        {
            return dist;
        }

        uint i = (uint)BitOperations.Log2(dist);
        return i + i + ((dist >> (int)(i - 1)) & 1);
    }

    // ---- The range encoder. A method that encodes several bits holds its range and low in locals,
    // which the steps below take by reference once inlined: in fields, every store of a probability,
    // through a pointer, would have the JIT read them back from memory for the next bit.

    /// <summary><c>rc_shift_low</c> on <paramref name="low"/>: the byte it completes cached, those before it written out; the low after.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ulong ShiftLow(ulong low)
    {
        if ((uint)low < 0xFF000000u || (uint)(low >> 32) != 0)
        {
            byte carry = (byte)(low >> 32);
            Bounds.Index(_outPos + (nint)_cacheSize - 1, ChunkMax + 64);
            do
            {
                _out[_outPos++] = (byte)(_cache + carry);
                _cache = 0xFF;
            }
            while (--_cacheSize != 0);

            _cache = (byte)(low >> 24);
        }

        ++_cacheSize;
        return (low & 0x00FFFFFF) << 8;
    }

    /// <summary>
    /// One bit in its probability, without a branch on its value: the encoder knows the bit, and a branch
    /// on it, mispredicted as often as the bits of a literal go either way, costs more than both sides.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Bit(ref uint range, ref ulong low, ushort* prob, uint bit)
    {
        if (range < TopValue)
        {
            low = ShiftLow(low);
            range <<= 8;
        }

        uint p = *prob;
        uint bound = (range >> BitModelTotalBits) * p;
        uint mask = 0u - bit;
        low += bound & mask;
        range = (bound & ~mask) | ((range - bound) & mask);
        uint p0 = p + ((BitModelTotal - p) >> MoveBits);
        uint p1 = p - (p >> MoveBits);
        *prob = (ushort)((p0 & ~mask) | (p1 & mask));
    }

    /// <summary>One bit, the range and low read from their fields and written back.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Bit(ushort* prob, uint bit)
    {
        uint range = _range;
        ulong low = _low;
        Bit(ref range, ref low, prob, bit);
        _range = range;
        _low = low;
    }

    private void BitTree(ushort* probs, int bitCount, uint symbol)
    {
        uint range = _range;
        ulong low = _low;
        uint index = 1;
        do
        {
            uint bit = (symbol >> --bitCount) & 1;
            Bit(ref range, ref low, probs + index, bit);
            index = (index << 1) + bit;
        }
        while (bitCount != 0);

        _range = range;
        _low = low;
    }

    private void ReverseBitTree(ushort* probs, int bitCount, uint symbol)
    {
        uint range = _range;
        ulong low = _low;
        uint index = 1;
        do
        {
            uint bit = symbol & 1;
            symbol >>= 1;
            Bit(ref range, ref low, probs + index, bit);
            index = (index << 1) + bit;
        }
        while (--bitCount != 0);

        _range = range;
        _low = low;
    }

    private void Direct(uint value, int bitCount)
    {
        uint range = _range;
        ulong low = _low;
        do
        {
            if (range < TopValue)
            {
                low = ShiftLow(low);
                range <<= 8;
            }

            range >>= 1;
            low += range & (0u - ((value >> --bitCount) & 1));
        }
        while (bitCount != 0);

        _range = range;
        _low = low;
    }

    /// <summary>The chunk's last bytes: <c>rc_flush</c>, as <c>rc_encode</c> runs it, then a reset.</summary>
    private void Flush()
    {
        if (_range < TopValue)
        {
            _low = ShiftLow(_low);
            _range <<= 8;
        }

        _range = uint.MaxValue;
        for (int i = 0; i < 5; i++)
        {
            _low = ShiftLow(_low);
        }

        ResetRangeEncoder();
    }

    // ---- The fast mode's parser: lzma_lzma_optimum_fast.

    private static bool ChangePair(uint smallDist, uint bigDist) => (bigDist >> 7) > smallDist;

    private void OptimumFast(LzWindow mf, out uint backRes, out uint lenRes)
    {
        uint niceLen = mf.NiceLen;
        uint lenMain;
        uint matchesCount;
        if (mf.ReadAhead == 0)
        {
            lenMain = mf.Find(_matches, out matchesCount);
        }
        else
        {
            lenMain = _longestMatchLength;
            matchesCount = _matchesCount;
        }

        fixed (byte* buffer = mf.Buffer)
        fixed (LzmaMatch* matches = _matches)
        {
            byte* buf = buffer + mf.ReadPos - 1;
            uint bufAvail = Math.Min(mf.Avail + 1, MatchLenMax);
            if (bufAvail < 2)
            {
                backRes = uint.MaxValue;
                lenRes = 1;
                return;
            }

            uint repLen = 0;
            uint repIndex = 0;
            for (uint i = 0; i < Reps; i++)
            {
                byte* bufBack = buf - Rep(i) - 1;
                if (Unsafe.ReadUnaligned<ushort>(buf) != Unsafe.ReadUnaligned<ushort>(bufBack))
                {
                    continue;
                }

                uint len = LzWindow.CompareLength(buf, bufBack, 2, bufAvail);
                if (len >= niceLen)
                {
                    backRes = i;
                    lenRes = len;
                    mf.SkipAhead(len - 1);
                    return;
                }

                if (len > repLen)
                {
                    repIndex = i;
                    repLen = len;
                }
            }

            if (lenMain >= niceLen)
            {
                backRes = matches[matchesCount - 1].Dist + Reps;
                lenRes = lenMain;
                mf.SkipAhead(lenMain - 1);
                return;
            }

            uint backMain = 0;
            if (lenMain >= 2)
            {
                backMain = matches[matchesCount - 1].Dist;
                while (matchesCount > 1 && lenMain == matches[matchesCount - 2].Len + 1)
                {
                    if (!ChangePair(matches[matchesCount - 2].Dist, backMain))
                    {
                        break;
                    }

                    --matchesCount;
                    lenMain = matches[matchesCount - 1].Len;
                    backMain = matches[matchesCount - 1].Dist;
                }

                if (lenMain == 2 && backMain >= 0x80)
                {
                    lenMain = 1;
                }
            }

            if (repLen >= 2)
            {
                if (repLen + 1 >= lenMain
                    || (repLen + 2 >= lenMain && backMain > (1u << 9))
                    || (repLen + 3 >= lenMain && backMain > (1u << 15)))
                {
                    backRes = repIndex;
                    lenRes = repLen;
                    mf.SkipAhead(repLen - 1);
                    return;
                }
            }

            if (lenMain < 2 || bufAvail <= 2)
            {
                backRes = uint.MaxValue;
                lenRes = 1;
                return;
            }

            _longestMatchLength = mf.Find(_matches, out _matchesCount);
            if (_longestMatchLength >= 2)
            {
                uint newDist = matches[_matchesCount - 1].Dist;
                if ((_longestMatchLength >= lenMain && newDist < backMain)
                    || (_longestMatchLength == lenMain + 1 && !ChangePair(backMain, newDist))
                    || _longestMatchLength > lenMain + 1
                    || (_longestMatchLength + 1 >= lenMain && lenMain >= 3 && ChangePair(newDist, backMain)))
                {
                    backRes = uint.MaxValue;
                    lenRes = 1;
                    return;
                }
            }

            // The buffer moved on by the find above: the next byte now.
            ++buf;
            uint limit = Math.Max(2, lenMain - 1);
            for (uint i = 0; i < Reps; i++)
            {
                // Nearly always different from the first two bytes: those compared in line, the rest only then.
                byte* back = buf - Rep(i) - 1;
                if (Unsafe.ReadUnaligned<ushort>(buf) == Unsafe.ReadUnaligned<ushort>(back) && LzWindow.CompareLength(buf, back, 2, limit) == limit)
                {
                    backRes = uint.MaxValue;
                    lenRes = 1;
                    return;
                }
            }

            backRes = backMain + Reps;
            lenRes = lenMain;
            mf.SkipAhead(lenMain - 2);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint Rep(uint i) => i switch { 0 => _rep0, 1 => _rep1, 2 => _rep2, _ => _rep3 };
}

/// <summary>The LZMA encoder's options: liblzma's <c>lzma_options_lzma</c>, those LZMA2 reads.</summary>
internal record struct LzmaEncoderOptions
{
    public uint DictSize;
    public int Lc;
    public int Lp;
    public int Pb;
    public LzmaMode Mode;
    public uint NiceLen;
    public LzmaMatchFinder MatchFinder;
    public uint Depth;
}
