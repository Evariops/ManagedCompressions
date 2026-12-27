using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Xz.Internal;

/// <summary>A length encoder's prices, for the normal mode: <c>lzma_length_encoder</c>'s tables.</summary>
internal sealed unsafe class LengthPrices
{
    /// <summary>The prices by position state, 272 lengths each, pinned for the life of the encoder.</summary>
    public readonly uint[] Prices = GC.AllocateUninitializedArray<uint>((16 * 272) + LzmaSymbolEncoder.LengthsAtOnce, pinned: true);
    public readonly uint* Pointer;
    public readonly uint[] Counters = new uint[16];
    public uint TableSize;

    public LengthPrices() => Pointer = (uint*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(Prices));
}

/// <summary>A position of the normal parser's plan: <c>lzma_optimal</c>.</summary>
internal struct LzmaOptimal
{
    public byte State;
    public bool Prev1IsLiteral;
    public bool Prev2;
    public ushort PosPrev;
    public ushort PosPrev2;
    public uint BackPrev;
    public uint BackPrev2;
    public uint Back0;
    public uint Back1;
    public uint Back2;
    public uint Back3;
}

/// <summary>The normal mode's parser and its prices: <c>lzma_encoder_optimum_normal.c</c>.</summary>
internal sealed unsafe partial class LzmaSymbolEncoder
{
    private const int MoveReducingBits = 4;
    private const int BitPriceShiftBits = 4;
    private const uint InfinityPrice = 1u << 30;

    /// <summary>The lengths <see cref="Reach"/> prices at a time: the tables it reads have as many entries more.</summary>
    internal const int LengthsAtOnce = 8;

    /// <summary>The price of a bit by its probability: <c>lzma_rc_prices</c>, as price_tablegen.c computes it.</summary>
    private static readonly byte[] RcPricesArray = BuildPrices();

    /// <summary>
    /// <see cref="RcPricesArray"/>, pinned: a probability is below 2^11, so its index below 128, which the
    /// JIT cannot know, and would check at every price.
    /// </summary>
    private static readonly byte* RcPrices = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(RcPricesArray));

    private readonly LengthPrices _matchLenPrices = new();
    private readonly LengthPrices _repLenPrices = new();

    // The distance prices, pinned for the life of the encoder, and read through pointers in the parser's loops.
    private readonly uint[] _distSlotPricesArray = GC.AllocateUninitializedArray<uint>(DistStates << DistSlotBits, pinned: true);
    private readonly uint[] _distPricesArray = GC.AllocateUninitializedArray<uint>(DistStates * FullDistances, pinned: true);
    private readonly uint[] _alignPricesArray = GC.AllocateUninitializedArray<uint>(AlignSize, pinned: true);
    private readonly uint* _distSlotPrices;
    private readonly uint* _distPrices;
    private readonly uint* _alignPrices;

    public LzmaSymbolEncoder()
    {
        _distSlotPrices = (uint*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_distSlotPricesArray));
        _distPrices = (uint*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_distPricesArray));
        _alignPrices = (uint*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_alignPricesArray));
    }

    private LzmaOptimal[] _opts = [];

    /// <summary>The prices of <see cref="_opts"/>, apart: the loops over lengths compare several at a time.</summary>
    private uint[] _optPrices = [];
    private uint _distTableSize;
    private uint _matchPriceCount;
    private uint _alignPriceCount;
    private uint _optsEndIndex;
    private uint _optsCurrentIndex;

    private static byte[] BuildPrices()
    {
        byte[] prices = GC.AllocateArray<byte>((int)(BitModelTotal >> MoveReducingBits), pinned: true);
        for (uint i = (1u << MoveReducingBits) / 2; i < BitModelTotal; i += 1u << MoveReducingBits)
        {
            uint w = i;
            uint bitCount = 0;
            for (int j = 0; j < BitPriceShiftBits; j++)
            {
                w *= w;
                bitCount <<= 1;
                while (w >= (1u << 16))
                {
                    w >>= 1;
                    ++bitCount;
                }
            }

            prices[i >> MoveReducingBits] = (byte)((BitModelTotalBits << BitPriceShiftBits) - 15 - bitCount);
        }

        return prices;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint BitPrice(uint prob, uint bit)
    {
        Bounds.Index((nint)((prob ^ ((0u - bit) & (BitModelTotal - 1))) >> MoveReducingBits), RcPricesArray.Length);
        return RcPrices[(prob ^ ((0u - bit) & (BitModelTotal - 1))) >> MoveReducingBits];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Bit0Price(uint prob)
    {
        Bounds.Index((nint)(prob >> MoveReducingBits), RcPricesArray.Length);
        return RcPrices[prob >> MoveReducingBits];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Bit1Price(uint prob)
    {
        Bounds.Index((nint)((prob ^ (BitModelTotal - 1)) >> MoveReducingBits), RcPricesArray.Length);
        return RcPrices[(prob ^ (BitModelTotal - 1)) >> MoveReducingBits];
    }

    private static uint BitTreePrice(ushort* probs, int bitLevels, uint symbol)
    {
        uint price = 0;
        symbol += 1u << bitLevels;
        do
        {
            uint bit = symbol & 1;
            symbol >>= 1;
            price += BitPrice(probs[symbol], bit);
        }
        while (symbol != 1);

        return price;
    }

    private static uint ReverseBitTreePrice(ushort* probs, int bitLevels, uint symbol)
    {
        uint price = 0;
        uint index = 1;
        do
        {
            uint bit = symbol & 1;
            symbol >>= 1;
            price += BitPrice(probs[index], bit);
            index = (index << 1) + bit;
        }
        while (--bitLevels != 0);

        return price;
    }

    /// <summary>The normal mode's tables' sizes: from <c>lzma_lzma_encoder_create</c>.</summary>
    private void CreateNormal(in LzmaEncoderOptions options)
    {
        uint logSize = 0;
        while ((1u << (int)logSize) < options.DictSize)
        {
            ++logSize;
        }

        _distTableSize = logSize * 2;
        uint niceLen = Math.Max((uint)options.MatchFinder & 0x0F, options.NiceLen);
        _matchLenPrices.TableSize = niceLen + 1 - MatchLenMin;
        _repLenPrices.TableSize = niceLen + 1 - MatchLenMin;
        if (_optPrices.Length == 0)
        {
            // Both, unless the second is there: memory may lack for it alone.
            _opts = GC.AllocateArray<LzmaOptimal>(Opts, pinned: true);
            _optPrices = GC.AllocateUninitializedArray<uint>(Opts + LengthsAtOnce, pinned: true);
        }
    }

    /// <summary>The normal mode's part of a reset: the length prices, the counters, the plan.</summary>
    private void ResetNormal(uint posStates)
    {
        fixed (ushort* probs = _probs)
        {
            for (uint posState = 0; posState < posStates; posState++)
            {
                UpdateLengthPrices(probs + MatchLenCoder, _matchLenPrices, posState);
            }

            for (uint posState = 0; posState < posStates; posState++)
            {
                UpdateLengthPrices(probs + RepLenCoder, _repLenPrices, posState);
            }
        }

        _matchPriceCount = uint.MaxValue / 2;
        _alignPriceCount = uint.MaxValue / 2;
        _optsEndIndex = 0;
        _optsCurrentIndex = 0;
    }

    /// <summary>A length encoder's prices for a position state: <c>length_update_prices</c>.</summary>
    private static void UpdateLengthPrices(ushort* coder, LengthPrices lengths, uint posState)
    {
        uint tableSize = lengths.TableSize;
        lengths.Counters[posState] = tableSize;
        uint a0 = Bit0Price(coder[LenChoice]);
        uint a1 = Bit1Price(coder[LenChoice]);
        uint b0 = a1 + Bit0Price(coder[LenChoice2]);
        uint b1 = a1 + Bit1Price(coder[LenChoice2]);
        fixed (uint* table = lengths.Prices)
        {
            uint* prices = table + (posState * 272);
            uint i;
            for (i = 0; i < tableSize && i < LenLowSymbols; ++i)
            {
                prices[i] = a0 + BitTreePrice(coder + LenLow + (posState << 3), 3, i);
            }

            for (; i < tableSize && i < LenLowSymbols + LenMidSymbols; ++i)
            {
                prices[i] = b0 + BitTreePrice(coder + LenMid + (posState << 3), 3, i - LenLowSymbols);
            }

            for (; i < tableSize; ++i)
            {
                prices[i] = b1 + BitTreePrice(coder + LenHigh, 8, i - LenLowSymbols - LenMidSymbols);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint LenPrice(LengthPrices lengths, uint len, uint posState)
    {
        Bounds.Index((nint)((posState * 272) + len - MatchLenMin), lengths.Prices.Length);
        return lengths.Pointer[(posState * 272) + len - MatchLenMin];
    }

    /// <summary>
    /// A length coder's prices for <paramref name="posState"/>, indexed by the length itself: what the
    /// parser's loops over lengths read, the table's row found once.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint* LenPrices(LengthPrices lengths, uint posState) => lengths.Pointer + (posState * 272) - MatchLenMin;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private uint LiteralPrice(ushort* probs, uint pos, uint prevByte, bool matchMode, uint matchByte, uint symbol)
    {
        ushort* subcoder = probs + Literal + (3 * ((((pos << 8) + prevByte) & _literalMask) << _lc));
        if (!matchMode)
        {
            return BitTreePrice(subcoder, 8, symbol);
        }

        uint price = 0;
        uint offset = 0x100;
        symbol += 1u << 8;
        do
        {
            matchByte <<= 1;
            uint matchBit = matchByte & offset;
            uint index = offset + matchBit + (symbol >> 8);
            uint bit = (symbol >> 7) & 1;
            price += BitPrice(subcoder[index], bit);
            symbol <<= 1;
            offset &= ~(matchByte ^ symbol);
        }
        while (symbol < (1u << 16));

        return price;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ShortRepPrice(ushort* probs, uint state, uint posState) =>
        Bit0Price(probs[IsRep0 + state]) + Bit0Price(probs[IsRep0Long + (state << 4) + posState]);

    private static uint PureRepPrice(ushort* probs, uint repIndex, uint state, uint posState)
    {
        uint price;
        if (repIndex == 0)
        {
            price = Bit0Price(probs[IsRep0 + state]);
            price += Bit1Price(probs[IsRep0Long + (state << 4) + posState]);
        }
        else
        {
            price = Bit1Price(probs[IsRep0 + state]);
            if (repIndex == 1)
            {
                price += Bit0Price(probs[IsRep1 + state]);
            }
            else
            {
                price += Bit1Price(probs[IsRep1 + state]);
                price += BitPrice(probs[IsRep2 + state], repIndex - 2);
            }
        }

        return price;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint RepPrice(ushort* probs, uint repIndex, uint len, uint state, uint posState) =>
        LenPrice(_repLenPrices, len, posState) + PureRepPrice(probs, repIndex, state, posState);

    /// <summary>
    /// A distance's price in <paramref name="distState"/>, its length's aside: from the length of 5, the
    /// state is always the last, and the price that of the distance alone.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint DistPrice(uint dist, uint distState)
    {
        if (dist < FullDistances)
        {
            Bounds.Index((nint)((distState * FullDistances) + dist), _distPricesArray.Length);
            return _distPrices[(distState * FullDistances) + dist];
        }

        Bounds.Index((nint)((distState << DistSlotBits) + GetDistSlot(dist)), _distSlotPricesArray.Length);
        return _distSlotPrices[(distState << DistSlotBits) + GetDistSlot(dist)] + _alignPrices[dist & AlignMask];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint DistState(uint len) => len < DistStates + MatchLenMin ? len - MatchLenMin : DistStates - 1;

    private void FillDistPrices(ushort* probs)
    {
        for (uint distState = 0; distState < DistStates; ++distState)
        {
            uint slotBase = distState << DistSlotBits;
            ushort* slotProbs = probs + DistSlot + slotBase;
            for (uint slot = 0; slot < _distTableSize; ++slot)
            {
                _distSlotPrices[slotBase + slot] = BitTreePrice(slotProbs, DistSlotBits, slot);
            }

            for (uint slot = DistModelEnd; slot < _distTableSize; ++slot)
            {
                _distSlotPrices[slotBase + slot] += (((slot >> 1) - 1) - AlignBits) << BitPriceShiftBits;
            }

            for (uint i = 0; i < DistModelStart; ++i)
            {
                _distPrices[(distState * FullDistances) + i] = _distSlotPrices[slotBase + i];
            }
        }

        for (uint i = DistModelStart; i < FullDistances; ++i)
        {
            uint slot = GetDistSlot(i);
            int footerBits = (int)(slot >> 1) - 1;
            uint baseDist = (2 | (slot & 1)) << footerBits;
            uint price = ReverseBitTreePrice(probs + DistSpecial + ((nint)baseDist - (nint)slot - 1), footerBits, i - baseDist);
            for (uint distState = 0; distState < DistStates; ++distState)
            {
                _distPrices[(distState * FullDistances) + i] = price + _distSlotPrices[(distState << DistSlotBits) + slot];
            }
        }

        _matchPriceCount = 0;
    }

    private void FillAlignPrices(ushort* probs)
    {
        for (uint i = 0; i < AlignSize; ++i)
        {
            _alignPrices[i] = ReverseBitTreePrice(probs + Align, AlignBits, i);
        }

        _alignPriceCount = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MakeLiteral(LzmaOptimal* optimal)
    {
        optimal->BackPrev = uint.MaxValue;
        optimal->Prev1IsLiteral = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MakeShortRep(LzmaOptimal* optimal)
    {
        optimal->BackPrev = 0;
        optimal->Prev1IsLiteral = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint UpdateLiteral(uint state) => state <= 3 ? 0 : state <= 9 ? state - 3 : state - 6;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint UpdateMatch(uint state) => state < LiteralStates ? 7u : 10u;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint UpdateLongRep(uint state) => state < LiteralStates ? 8u : 11u;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint UpdateShortRep(uint state) => state < LiteralStates ? 9u : 11u;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Back(LzmaOptimal* optimal, uint i) => i switch
    {
        0 => optimal->Back0,
        1 => optimal->Back1,
        2 => optimal->Back2,
        _ => optimal->Back3,
    };

    /// <summary>The plan read back from its end, as the steps to take from its start: <c>backward</c>.</summary>
    private void Backward(LzmaOptimal* opts, out uint lenRes, out uint backRes, uint cur)
    {
        _optsEndIndex = cur;
        uint posMem = opts[cur].PosPrev;
        uint backMem = opts[cur].BackPrev;
        do
        {
            if (opts[cur].Prev1IsLiteral)
            {
                MakeLiteral(opts + posMem);
                opts[posMem].PosPrev = (ushort)(posMem - 1);
                if (opts[cur].Prev2)
                {
                    opts[posMem - 1].Prev1IsLiteral = false;
                    opts[posMem - 1].PosPrev = opts[cur].PosPrev2;
                    opts[posMem - 1].BackPrev = opts[cur].BackPrev2;
                }
            }

            uint posPrev = posMem;
            uint backCur = backMem;
            backMem = opts[posPrev].BackPrev;
            posMem = opts[posPrev].PosPrev;
            opts[posPrev].BackPrev = backCur;
            opts[posPrev].PosPrev = (ushort)cur;
            cur = posPrev;
        }
        while (cur != 0);

        _optsCurrentIndex = opts[0].PosPrev;
        lenRes = opts[0].PosPrev;
        backRes = opts[0].BackPrev;
    }

    private void OptimumNormal(LzWindow mf, out uint backRes, out uint lenRes, uint position)
    {
        fixed (LzmaOptimal* opts = _opts)
        fixed (uint* prices = _optPrices)
        fixed (ushort* probs = _probs)
        {
            if (_optsEndIndex != _optsCurrentIndex)
            {
                lenRes = opts[_optsCurrentIndex].PosPrev - _optsCurrentIndex;
                backRes = opts[_optsCurrentIndex].BackPrev;
                _optsCurrentIndex = opts[_optsCurrentIndex].PosPrev;
                return;
            }

            if (mf.ReadAhead == 0)
            {
                if (_matchPriceCount >= (1 << 7))
                {
                    FillDistPrices(probs);
                }

                if (_alignPriceCount >= AlignSize)
                {
                    FillAlignPrices(probs);
                }
            }

            uint lenEnd = Helper1(mf, opts, prices, probs, out backRes, out lenRes, position);
            if (lenEnd == uint.MaxValue)
            {
                return;
            }

            uint* reps = stackalloc uint[Reps];
            reps[0] = _rep0;
            reps[1] = _rep1;
            reps[2] = _rep2;
            reps[3] = _rep3;
            uint cur;
            fixed (byte* buffer = mf.Buffer)
            {
                for (cur = 1; cur < lenEnd; ++cur)
                {
                    _longestMatchLength = mf.Find(_matches, out _matchesCount);
                    if (_longestMatchLength >= mf.NiceLen)
                    {
                        break;
                    }

                    lenEnd = Helper2(opts, prices, probs, reps, buffer + mf.ReadPos - 1, lenEnd, position + cur, cur, mf.NiceLen, Math.Min(mf.Avail + 1, (uint)Opts - 1 - cur));
                }
            }

            Backward(opts, out lenRes, out backRes, cur);
        }
    }

    /// <summary>
    /// Takes the steps of the lengths <paramref name="from"/> to <paramref name="to"/> from
    /// <paramref name="cur"/>, where each costs less than what reaches as far so far: <paramref name="price"/>,
    /// and that of the length. Few do: they are compared several at a time.
    /// </summary>
    private static void Reach(LzmaOptimal* opts, uint* prices, uint cur, uint* lenPrices, uint from, uint to, uint price, uint back)
    {
        prices += cur;
        opts += cur;
        if (!Vector256.IsHardwareAccelerated)
        {
            for (uint len = from; len <= to; len++)
            {
                Step(opts + len, prices + len, price + lenPrices[len], cur, back);
            }

            return;
        }

        // SAFETY: both tables have LengthsAtOnce entries past the last length's. The prices are far below 2^31.
        Vector256<int> start = Vector256.Create((int)price);
        for (uint len = from; len <= to; len += LengthsAtOnce)
        {
            Vector256<int> reached = start + Vector256.Load((int*)lenPrices + len);
            uint better = Vector256.LessThan(reached, Vector256.Load((int*)prices + len)).ExtractMostSignificantBits();
            if (to - len < LengthsAtOnce - 1)
            {
                better &= (2u << (int)(to - len)) - 1;
            }

            for (; better != 0; better &= better - 1)
            {
                uint at = len + (uint)BitOperations.TrailingZeroCount(better);
                Step(opts + at, prices + at, price + lenPrices[at], cur, back);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Step(LzmaOptimal* opt, uint* best, uint price, uint cur, uint back)
    {
        if (price < *best)
        {
            *best = price;
            opt->PosPrev = (ushort)cur;
            opt->BackPrev = back;
            opt->Prev1IsLiteral = false;
        }
    }

    /// <summary>
    /// The same for a match's lengths, from <paramref name="from"/> to its own, whose distance's price depends
    /// on the length up to 5. Returns the price of the last.
    /// </summary>
    private uint ReachMatch(LzmaOptimal* opts, uint* prices, uint cur, uint* lenPrices, uint from, LzmaMatch match, uint price)
    {
        uint len = from;
        uint reached;
        do
        {
            if (len >= DistStates + MatchLenMin - 1)
            {
                price += DistPrice(match.Dist, DistStates - 1);
                Reach(opts, prices, cur, lenPrices, len, match.Len, price, match.Dist + Reps);
                return price + lenPrices[match.Len];
            }

            reached = price + DistPrice(match.Dist, len - MatchLenMin) + lenPrices[len];
            Step(opts + cur + len, prices + cur + len, reached, cur, match.Dist + Reps);
        }
        while (len++ < match.Len);

        return reached;
    }

    /// <summary>
    /// The step of a match of <paramref name="len"/> bytes, a literal, then <paramref name="len2"/> bytes more
    /// at the same distance: <paramref name="price"/> and <paramref name="state"/> are those after the match.
    /// Returns the farthest position reached.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private uint ReachPastLiteral(
        LzmaOptimal* opts, uint* prices, ushort* probs, byte* buf, uint position, uint cur, uint lenEnd, uint state, uint len, uint len2, uint price, uint dist, uint back)
    {
        byte* bufBack = buf - dist - 1;
        uint posState = (position + len) & _posMask;
        price += Bit0Price(probs[IsMatch + (state << 4) + posState])
            + LiteralPrice(probs, position + len, buf[len - 1], true, bufBack[len], buf[len]);
        state = UpdateLiteral(state);
        posState = (posState + 1) & _posMask;
        price += Bit1Price(probs[IsMatch + (state << 4) + posState])
            + Bit1Price(probs[IsRep + state])
            + RepPrice(probs, 0, len2, state, posState);
        uint offset = cur + len + 1 + len2;
        while (lenEnd < offset)
        {
            prices[++lenEnd] = InfinityPrice;
        }

        if (price < prices[offset])
        {
            prices[offset] = price;
            opts[offset].PosPrev = (ushort)(cur + len + 1);
            opts[offset].BackPrev = 0;
            opts[offset].Prev1IsLiteral = true;
            opts[offset].Prev2 = true;
            opts[offset].PosPrev2 = (ushort)cur;
            opts[offset].BackPrev2 = back;
        }

        return lenEnd;
    }

    private uint Helper1(LzWindow mf, LzmaOptimal* opts, uint* prices, ushort* probs, out uint backRes, out uint lenRes, uint position)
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

        uint bufAvail = Math.Min(mf.Avail + 1, MatchLenMax);
        backRes = uint.MaxValue;
        lenRes = 1;
        if (bufAvail < 2)
        {
            return uint.MaxValue;
        }

        fixed (byte* buffer = mf.Buffer)
        fixed (LzmaMatch* matches = _matches)
        {
            byte* buf = buffer + mf.ReadPos - 1;
            uint* repLens = stackalloc uint[Reps];
            uint repMaxIndex = 0;
            for (uint i = 0; i < Reps; ++i)
            {
                byte* bufBack = buf - Rep(i) - 1;
                if (Unsafe.ReadUnaligned<ushort>(buf) != Unsafe.ReadUnaligned<ushort>(bufBack))
                {
                    repLens[i] = 0;
                    continue;
                }

                repLens[i] = LzWindow.CompareLength(buf, bufBack, 2, bufAvail);
                if (repLens[i] > repLens[repMaxIndex])
                {
                    repMaxIndex = i;
                }
            }

            if (repLens[repMaxIndex] >= niceLen)
            {
                backRes = repMaxIndex;
                lenRes = repLens[repMaxIndex];
                mf.SkipAhead(lenRes - 1);
                return uint.MaxValue;
            }

            if (lenMain >= niceLen)
            {
                backRes = matches[matchesCount - 1].Dist + Reps;
                lenRes = lenMain;
                mf.SkipAhead(lenMain - 1);
                return uint.MaxValue;
            }

            uint currentByte = *buf;
            uint matchByte = *(buf - _rep0 - 1);
            if (lenMain < 2 && currentByte != matchByte && repLens[repMaxIndex] < 2)
            {
                return uint.MaxValue;
            }

            opts[0].State = (byte)_state;
            uint posState = position & _posMask;
            prices[1] = Bit0Price(probs[IsMatch + (_state << 4) + posState])
                + LiteralPrice(probs, position, buf[-1], _state >= LiteralStates, matchByte, currentByte);
            MakeLiteral(opts + 1);
            uint matchPrice = Bit1Price(probs[IsMatch + (_state << 4) + posState]);
            uint repMatchPrice = matchPrice + Bit1Price(probs[IsRep + _state]);
            if (matchByte == currentByte)
            {
                uint shortRepPrice = repMatchPrice + ShortRepPrice(probs, _state, posState);
                if (shortRepPrice < prices[1])
                {
                    prices[1] = shortRepPrice;
                    MakeShortRep(opts + 1);
                }
            }

            uint lenEnd = Math.Max(lenMain, repLens[repMaxIndex]);
            if (lenEnd < 2)
            {
                backRes = opts[1].BackPrev;
                return uint.MaxValue;
            }

            opts[1].PosPrev = 0;
            opts[0].Back0 = _rep0;
            opts[0].Back1 = _rep1;
            opts[0].Back2 = _rep2;
            opts[0].Back3 = _rep3;
            uint len = lenEnd;
            do
            {
                prices[len] = InfinityPrice;
            }
            while (--len >= 2);

            uint* repLenPrices = LenPrices(_repLenPrices, posState);
            for (uint i = 0; i < Reps; ++i)
            {
                uint repLen = repLens[i];
                if (repLen < 2)
                {
                    continue;
                }

                uint price = repMatchPrice + PureRepPrice(probs, i, _state, posState);
                Reach(opts, prices, 0, repLenPrices, 2, repLen, price, i);
            }

            uint normalMatchPrice = matchPrice + Bit0Price(probs[IsRep + _state]);
            uint* matchLenPrices = LenPrices(_matchLenPrices, posState);
            len = repLens[0] >= 2 ? repLens[0] + 1 : 2;
            if (len <= lenMain)
            {
                uint i = 0;
                while (len > matches[i].Len)
                {
                    ++i;
                }

                for (; i < matchesCount; ++i)
                {
                    ReachMatch(opts, prices, 0, matchLenPrices, len, matches[i], normalMatchPrice);
                    len = matches[i].Len + 1;
                }
            }

            return lenEnd;
        }
    }

    private uint Helper2(LzmaOptimal* opts, uint* prices, ushort* probs, uint* reps, byte* buf, uint lenEnd, uint position, uint cur, uint niceLen, uint bufAvailFull)
    {
        uint matchesCount = _matchesCount;
        uint newLen = _longestMatchLength;
        uint posPrev = opts[cur].PosPrev;
        uint state;
        if (opts[cur].Prev1IsLiteral)
        {
            --posPrev;
            if (opts[cur].Prev2)
            {
                state = opts[opts[cur].PosPrev2].State;
                state = opts[cur].BackPrev2 < Reps ? UpdateLongRep(state) : UpdateMatch(state);
            }
            else
            {
                state = opts[posPrev].State;
            }

            state = UpdateLiteral(state);
        }
        else
        {
            state = opts[posPrev].State;
        }

        if (posPrev == cur - 1)
        {
            state = opts[cur].BackPrev == 0 ? UpdateShortRep(state) : UpdateLiteral(state);
        }
        else
        {
            uint pos;
            if (opts[cur].Prev1IsLiteral && opts[cur].Prev2)
            {
                posPrev = opts[cur].PosPrev2;
                pos = opts[cur].BackPrev2;
                state = UpdateLongRep(state);
            }
            else
            {
                pos = opts[cur].BackPrev;
                state = pos < Reps ? UpdateLongRep(state) : UpdateMatch(state);
            }

            LzmaOptimal* prev = opts + posPrev;
            if (pos < Reps)
            {
                reps[0] = Back(prev, pos);
                uint i;
                for (i = 1; i <= pos; ++i)
                {
                    reps[i] = Back(prev, i - 1);
                }

                for (; i < Reps; ++i)
                {
                    reps[i] = Back(prev, i);
                }
            }
            else
            {
                reps[0] = pos - Reps;
                for (uint i = 1; i < Reps; ++i)
                {
                    reps[i] = Back(prev, i - 1);
                }
            }
        }

        opts[cur].State = (byte)state;
        opts[cur].Back0 = reps[0];
        opts[cur].Back1 = reps[1];
        opts[cur].Back2 = reps[2];
        opts[cur].Back3 = reps[3];
        uint curPrice = prices[cur];
        uint currentByte = *buf;
        uint matchByte = *(buf - reps[0] - 1);
        uint posState = position & _posMask;
        uint* repLenPrices = LenPrices(_repLenPrices, posState);
        uint* matchLenPrices = LenPrices(_matchLenPrices, posState);
        // A literal's bits are priced once the bit before them leaves it a chance: half of the time or less.
        uint curAnd1Price = curPrice + Bit0Price(probs[IsMatch + (state << 4) + posState]);
        bool literalPriced = curAnd1Price < prices[cur + 1];
        if (literalPriced)
        {
            curAnd1Price += LiteralPrice(probs, position, buf[-1], state >= LiteralStates, matchByte, currentByte);
        }

        bool nextIsLiteral = false;
        if (curAnd1Price < prices[cur + 1])
        {
            prices[cur + 1] = curAnd1Price;
            opts[cur + 1].PosPrev = (ushort)cur;
            MakeLiteral(opts + cur + 1);
            nextIsLiteral = true;
        }

        uint matchPrice = curPrice + Bit1Price(probs[IsMatch + (state << 4) + posState]);
        uint repMatchPrice = matchPrice + Bit1Price(probs[IsRep + state]);
        if (matchByte == currentByte && !(opts[cur + 1].PosPrev < cur && opts[cur + 1].BackPrev == 0))
        {
            uint shortRepPrice = repMatchPrice + ShortRepPrice(probs, state, posState);
            if (shortRepPrice <= prices[cur + 1])
            {
                prices[cur + 1] = shortRepPrice;
                opts[cur + 1].PosPrev = (ushort)cur;
                MakeShortRep(opts + cur + 1);
                nextIsLiteral = true;
            }
        }

        if (bufAvailFull < 2)
        {
            return lenEnd;
        }

        uint bufAvail = Math.Min(bufAvailFull, niceLen);
        if (!nextIsLiteral && matchByte != currentByte)
        {
            byte* bufBack = buf - reps[0] - 1;
            uint limit = Math.Min(bufAvailFull, niceLen + 1);
            uint lenTest = LzWindow.CompareLength(buf, bufBack, 1, limit) - 1;
            if (lenTest >= 2)
            {
                if (!literalPriced)
                {
                    curAnd1Price += LiteralPrice(probs, position, buf[-1], state >= LiteralStates, matchByte, currentByte);
                }

                uint state2 = UpdateLiteral(state);
                uint posStateNext = (position + 1) & _posMask;
                uint nextRepMatchPrice = curAnd1Price + Bit1Price(probs[IsMatch + (state2 << 4) + posStateNext])
                    + Bit1Price(probs[IsRep + state2]);
                uint offset = cur + 1 + lenTest;
                while (lenEnd < offset)
                {
                    prices[++lenEnd] = InfinityPrice;
                }

                uint curAndLenPrice = nextRepMatchPrice + RepPrice(probs, 0, lenTest, state2, posStateNext);
                if (curAndLenPrice < prices[offset])
                {
                    prices[offset] = curAndLenPrice;
                    opts[offset].PosPrev = (ushort)(cur + 1);
                    opts[offset].BackPrev = 0;
                    opts[offset].Prev1IsLiteral = true;
                    opts[offset].Prev2 = false;
                }
            }
        }

        uint startLen = 2;
        for (uint repIndex = 0; repIndex < Reps; ++repIndex)
        {
            byte* bufBack = buf - reps[repIndex] - 1;
            if (Unsafe.ReadUnaligned<ushort>(buf) != Unsafe.ReadUnaligned<ushort>(bufBack))
            {
                continue;
            }

            uint lenTest = LzWindow.CompareLength(buf, bufBack, 2, bufAvail);
            while (lenEnd < cur + lenTest)
            {
                prices[++lenEnd] = InfinityPrice;
            }

            uint price = repMatchPrice + PureRepPrice(probs, repIndex, state, posState);
            Reach(opts, prices, cur, repLenPrices, 2, lenTest, price, repIndex);
            if (repIndex == 0)
            {
                startLen = lenTest + 1;
            }

            uint lenTest2 = lenTest + 1;
            uint limit = Math.Min(bufAvailFull, lenTest2 + niceLen);
            if (lenTest2 < limit)
            {
                lenTest2 = LzWindow.CompareLength(buf, bufBack, lenTest2, limit);
            }

            lenTest2 -= lenTest + 1;
            if (lenTest2 >= 2)
            {
                price += LenPrice(_repLenPrices, lenTest, posState);
                lenEnd = ReachPastLiteral(opts, prices, probs, buf, position, cur, lenEnd, UpdateLongRep(state), lenTest, lenTest2, price, reps[repIndex], repIndex);
            }
        }

        fixed (LzmaMatch* matches = _matches)
        {
            if (newLen > bufAvail)
            {
                newLen = bufAvail;
                matchesCount = 0;
                while (newLen > matches[matchesCount].Len)
                {
                    ++matchesCount;
                }

                matches[matchesCount++].Len = newLen;
            }

            if (newLen >= startLen)
            {
                uint normalMatchPrice = matchPrice + Bit0Price(probs[IsRep + state]);
                while (lenEnd < cur + newLen)
                {
                    prices[++lenEnd] = InfinityPrice;
                }

                uint i = 0;
                while (startLen > matches[i].Len)
                {
                    ++i;
                }

                for (uint lenTest = startLen; i < matchesCount; ++i)
                {
                    uint curBack = matches[i].Dist;
                    uint curAndLenPrice = ReachMatch(opts, prices, cur, matchLenPrices, lenTest, matches[i], normalMatchPrice);
                    lenTest = matches[i].Len;
                    byte* bufBack = buf - curBack - 1;
                    uint lenTest2 = lenTest + 1;
                    uint limit = Math.Min(bufAvailFull, lenTest2 + niceLen);
                    if (lenTest2 < limit)
                    {
                        lenTest2 = LzWindow.CompareLength(buf, bufBack, lenTest2, limit);
                    }

                    lenTest2 -= lenTest + 1;
                    if (lenTest2 >= 2)
                    {
                        lenEnd = ReachPastLiteral(opts, prices, probs, buf, position, cur, lenEnd, UpdateMatch(state), lenTest, lenTest2, curAndLenPrice, curBack, curBack + Reps);
                    }

                    ++lenTest;
                }
            }
        }

        return lenEnd;
    }
}
