using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Xz.Internal;

/// <summary>How an LZMA chunk's decoding stopped.</summary>
internal enum LzmaStatus
{
    /// <summary>The chunk's content is decoded and its range coder ends as an LZMA2 chunk must.</summary>
    Done,

    /// <summary>The output reached its end before the chunk's.</summary>
    OutputFull,

    /// <summary>The input ended before the chunk did: a byte was needed at or past the input's end.</summary>
    InputEnd,

    /// <summary>The chunk is corrupt: a distance past the dictionary, a match past the chunk's end, a range coder that does not end at zero.</summary>
    Corrupt,

    /// <summary>
    /// Streaming, the decoding stopped between two symbols, for want of input (<see cref="LzmaFlags.MoreInput"/>)
    /// or of room (<see cref="LzmaFlags.KeepRoom"/>): it resumes there with <see cref="LzmaFlags.Resume"/>.
    /// </summary>
    Paused,
}

/// <summary>How <see cref="LzmaSymbolDecoder.DecodeChunk"/> decodes: an LZMA2 chunk by default.</summary>
[Flags]
internal enum LzmaFlags
{
    None = 0,

    /// <summary>The range decoder goes on from where the last call left it, rather than start on the input's first five bytes.</summary>
    Resume = 1,

    /// <summary>More input may follow: the decoding stops between two symbols when fewer than 20 bytes are left.</summary>
    MoreInput = 2,

    /// <summary>The decoding stops between two symbols when less room than the longest match is left, the end of the content aside.</summary>
    KeepRoom = 4,

    /// <summary>LZMA1 with a known size: past it, the end of payload marker may come, as <c>LZMA_LZMA1EXT_ALLOW_EOPM</c> allows.</summary>
    EndMarkerAllowed = 8,

    /// <summary>LZMA1 of an unknown size: the end of payload marker ends it.</summary>
    EndMarkerRequired = 16,
}

/// <summary>
/// LZMA's decoder, as liblzma 5.8.5 decodes the LZMA chunks of LZMA2 (<c>lzma_decoder.c</c>,
/// <c>range_decoder.h</c>): the range decoder, the probabilities, the state machine and the four
/// repeated distances, which last from one chunk to the next until a chunk resets them.
/// </summary>
/// <remarks>
/// <para>
/// A chunk decodes into a linear output that holds the dictionary before it: the content since the
/// last dictionary reset, of which the last <c>dictionarySize</c> bytes are reachable. The output is
/// the destination itself when the whole content is decoded at once, and a window when it streams.
/// </para>
/// <para>
/// The loop decodes a symbol at a time without checking the input, as liblzma's fast mode does,
/// while 20 bytes of it remain, more than any symbol reads. The last bytes of the input are copied
/// into a buffer of zeros, where the same loop goes on: a symbol that reads past them has run out of
/// input, which it reports before anything it decoded from the zeros, an invalid distance included.
/// </para>
/// </remarks>
internal sealed unsafe class LzmaSymbolDecoder
{
    // liblzma's lzma_common.h and range_common.h.
    private const int States = 12;
    private const int LiteralStates = 7;
    private const int PosStatesMax = 16;
    private const uint TopValue = 1u << 24;
    private const int BitModelTotalBits = 11;
    private const uint BitModelTotal = 1u << BitModelTotalBits;
    private const int MoveBits = 5;

    /// <summary>
    /// What a zero adds to a probability before the shift that both bits share: <c>p - (p >> 5)</c> after a one
    /// becomes <c>p + ((2048 - p) >> 5)</c>, so that the update has no branch.
    /// </summary>
    private const uint ZeroStep = unchecked((1u << MoveBits) - 1 - BitModelTotal);
    private const int MatchLenMin = 2;
    private const int DistStates = 4;
    private const int DistModelStart = 4;
    private const int DistModelEnd = 14;
    private const int FullDistances = 128;
    private const int AlignBits = 4;

    /// <summary>The input a symbol may read, at most: liblzma's <c>LZMA_IN_REQUIRED</c>.</summary>
    public const int InputRequired = 20;

    // The probabilities, one table: liblzma's lzma_lzma1_decoder, field by field.
    private const int IsMatch = 0;
    private const int IsRep = IsMatch + (States * PosStatesMax);
    private const int IsRep0 = IsRep + States;
    private const int IsRep1 = IsRep0 + States;
    private const int IsRep2 = IsRep1 + States;
    private const int IsRep0Long = IsRep2 + States;
    private const int DistSlot = IsRep0Long + (States * PosStatesMax);
    private const int DistSpecial = DistSlot + (DistStates << 6);
    private const int Align = DistSpecial + (FullDistances - DistModelEnd);
    private const int MatchLen = Align + (1 << AlignBits);
    private const int RepLen = MatchLen + LenCoderSize;
    private const int Literal = RepLen + LenCoderSize;
    private const int LiteralCoderSize = 0x300;
    private const int ProbabilityCount = Literal + (LiteralCoderSize << 4);

    /// <summary>
    /// What <see cref="DecodeMatched"/> reads past a literal coder, and discards: at the last bit, the
    /// children of a node that has none. After the last coder, the table holds as much.
    /// </summary>
    private const int LiteralReadAhead = 0x100;

    // A length coder: choice, choice2, low[16][8], mid[16][8], high[256].
    private const int LenChoice = 0;
    private const int LenChoice2 = 1;
    private const int LenLow = 2;
    private const int LenMid = LenLow + (PosStatesMax << 3);
    private const int LenHigh = LenMid + (PosStatesMax << 3);
    private const int LenCoderSize = LenHigh + 256;

    /// <summary>The probabilities, pinned for the life of the decoder.</summary>
    private readonly ushort[] _probabilities = GC.AllocateUninitializedArray<ushort>(ProbabilityCount + LiteralReadAhead, pinned: true);

    /// <summary>The input's last bytes, followed by zeros, for the loop to run to their end.</summary>
    private readonly byte[] _tail = GC.AllocateArray<byte>(InputRequired + 64, pinned: true);

    private uint _state;
    private uint _rep0;
    private uint _rep1;
    private uint _rep2;
    private uint _rep3;

    /// <summary>The range decoder between two calls, for <see cref="LzmaFlags.Resume"/>.</summary>
    private uint _range;
    private uint _code;
    private int _lc;
    private int _lp;
    private int _pb;
    private uint _posMask;
    private uint _literalMask;

    /// <summary>
    /// Takes new properties and resets the state, as an LZMA2 chunk with a state reset does
    /// (<c>lzma_decoder_reset</c>): every probability to one half, the state to literal after literal,
    /// the four distances to zero.
    /// </summary>
    public void Reset(int lc, int lp, int pb)
    {
        _lc = lc;
        _lp = lp;
        _pb = pb;
        _posMask = (1u << pb) - 1;
        _literalMask = (0x100u << lp) - (0x100u >> lc);
        _state = 0;
        _rep0 = _rep1 = _rep2 = _rep3 = 0;
        _probabilities.AsSpan(0, Literal + (LiteralCoderSize << (lc + lp))).Fill((ushort)(BitModelTotal >> 1));
    }

    /// <summary>Resets the state with the properties it has.</summary>
    public void ResetState() => Reset(_lc, _lp, _pb);

    /// <summary>What <see cref="Save"/> keeps: the probabilities in use.</summary>
    private ushort[]? _savedProbabilities;
    private uint _savedState;
    private uint _savedRep0;
    private uint _savedRep1;
    private uint _savedRep2;
    private uint _savedRep3;
    private uint _savedRange;
    private uint _savedCode;

    /// <summary>
    /// Keeps the state between two symbols, for a decoding that may run out of input to be undone
    /// (<see cref="Restore"/>): the streaming decoders try the last bytes of what they hold as if the
    /// input ended there.
    /// </summary>
    public void Save()
    {
        int count = Literal + (LiteralCoderSize << (_lc + _lp));
        _savedProbabilities ??= new ushort[ProbabilityCount];
        _probabilities.AsSpan(0, count).CopyTo(_savedProbabilities);
        (_savedState, _savedRep0, _savedRep1, _savedRep2, _savedRep3, _savedRange, _savedCode) = (_state, _rep0, _rep1, _rep2, _rep3, _range, _code);
    }

    /// <summary>Goes back to the state <see cref="Save"/> kept.</summary>
    public void Restore()
    {
        int count = Literal + (LiteralCoderSize << (_lc + _lp));
        _savedProbabilities.AsSpan(0, count).CopyTo(_probabilities);
        (_state, _rep0, _rep1, _rep2, _rep3, _range, _code) = (_savedState, _savedRep0, _savedRep1, _savedRep2, _savedRep3, _savedRange, _savedCode);
    }

    /// <summary>
    /// Decodes an LZMA chunk: a range coder started afresh, then symbols until
    /// <paramref name="chunkEnd"/>, or <paramref name="outputEnd"/> before it.
    /// </summary>
    /// <param name="input">The chunk's compressed bytes, from its range coder's first byte.</param>
    /// <param name="inputEnd">Where the input ends: the chunk's compressed end and one byte more, as liblzma reads it, or the source's end before that.</param>
    /// <param name="consumed">The input read, up to the input's end.</param>
    /// <param name="sinceReset">The content decoded since the last dictionary reset, up to <paramref name="position"/>: the positions' low bits, and the reach of distances. The output holds at least as much of it as the dictionary's size before <paramref name="position"/>.</param>
    /// <param name="dictionarySize">The dictionary's size, as liblzma rounds it: no distance reaches farther.</param>
    /// <param name="position">Where the chunk's content starts; on return, where decoding stopped.</param>
    /// <param name="chunkEnd">Where the chunk's content ends; past the output's end when it is unknown.</param>
    /// <param name="outputEnd">Where the output ends.</param>
    /// <param name="flags">LZMA1 and streaming: how the range decoder starts, where the decoding pauses, how the data ends.</param>
    public LzmaStatus DecodeChunk(
        byte* input, byte* inputEnd, out nint consumed, long sinceReset, nint dictionarySize, ref byte* position, byte* chunkEnd, byte* outputEnd,
        LzmaFlags flags = LzmaFlags.None) =>
        flags == LzmaFlags.None
            ? Decode<Chunk>(input, inputEnd, out consumed, sinceReset, dictionarySize, ref position, chunkEnd, outputEnd, LzmaFlags.None)
            : Decode<Flagged>(input, inputEnd, out consumed, sinceReset, dictionarySize, ref position, chunkEnd, outputEnd, flags);

    /// <summary>How <see cref="Decode"/> is compiled: for LZMA2's chunks, without flags, or for any flags.</summary>
    private interface IMode
    {
        /// <summary>No flag: what the JIT then leaves out of the loop, the pauses and the end of payload marker.</summary>
        static abstract bool Plain { get; }
    }

    private struct Chunk : IMode
    {
        public static bool Plain => true;
    }

    private struct Flagged : IMode
    {
        public static bool Plain => false;
    }

    /// <inheritdoc cref="DecodeChunk"/>
    private LzmaStatus Decode<TMode>(
        byte* input, byte* inputEnd, out nint consumed, long sinceReset, nint dictionarySize, ref byte* position, byte* chunkEnd, byte* outputEnd,
        LzmaFlags flags)
        where TMode : struct, IMode
    {
        consumed = 0;
        uint range;
        uint code;
        byte* inp;
        if (!TMode.Plain && (flags & LzmaFlags.Resume) != 0)
        {
            range = _range;
            code = _code;
            inp = input;
        }
        else
        {
            // rc_read_init: five bytes, the first of them zero; the code is the next four, big-endian.
            if (inputEnd - input < 5)
            {
                if (inputEnd > input && input[0] != 0)
                {
                    return LzmaStatus.Corrupt;
                }

                consumed = (nint)(inputEnd - input);
                return LzmaStatus.InputEnd;
            }

            if (input[0] != 0)
            {
                return LzmaStatus.Corrupt;
            }

            range = uint.MaxValue;
            code = (uint)((input[1] << 24) | (input[2] << 16) | (input[3] << 8) | input[4]);
            inp = input + 5;
        }

        bool finishing = chunkEnd <= outputEnd;
        byte* limit = finishing ? chunkEnd : outputEnd;
        byte* pos = position;

        // Streaming: the decoding pauses between symbols short of input or of room for the longest match.
        bool moreInput = !TMode.Plain && (flags & LzmaFlags.MoreInput) != 0;
        byte* roomEnd = !TMode.Plain && (flags & LzmaFlags.KeepRoom) != 0 ? outputEnd - LzmaSymbolEncoder.MatchLenMax : null;

        // LZMA1: the end of payload marker, a match at the distance 2^32 - 1, ends data of an unknown
        // size, or may come once a known size is decoded; once it is, any symbol but the marker is corrupt.
        bool endMarkerValid = !TMode.Plain && (flags & LzmaFlags.EndMarkerRequired) != 0;
        bool sizeEnded = false;

        // The input runs without checks up to fastEnd; past it, from the tail's copy of the last bytes.
        byte* realEnd = inputEnd;
        byte* fastEnd = inputEnd - InputRequired;
        nint switchConsumed = 0;
        bool inTail = false;
        bool extra;

        uint state = _state;
        uint rep0 = _rep0;
        uint rep1 = _rep1;
        uint rep2 = _rep2;
        uint rep3 = _rep3;
        uint posMask = _posMask;
        int lc = _lc;
        uint literalMask = _literalMask;
        LzmaStatus status;

        // Positions count from the last dictionary reset, wherever it lies; before the first byte
        // after it, there is no previous byte and nothing to repeat.
        uint originLow = (uint)sinceReset - (uint)(nuint)position;
        long originSince = sinceReset - (long)(nint)position;
        byte* firstByte = sinceReset == 0 ? position : null;

        // LZMA2's chunks: far from every end, symbols go through a loop of their own (FastSymbols).
        byte* fastLimit = limit - (LzmaSymbolEncoder.MatchLenMax + 16);

        fixed (ushort* probs = _probabilities)
        fixed (byte* tail = _tail)
        {
            while (true)
            {
                // Not in the tail's copy, whose zeros after the last bytes only the checks below catch.
                if (TMode.Plain && !inTail && inp < fastEnd && pos < fastLimit && pos != firstByte)
                {
                    // Through a copy: the locals passed by reference would live in memory in this loop too.
                    FastState fast = new()
                    {
                        State = state, Rep0 = rep0, Rep1 = rep1, Rep2 = rep2, Rep3 = rep3, Range = range, Code = code, Inp = inp, Pos = pos,
                    };
                    bool valid = FastSymbols(
                        probs, ref fast, fastEnd, fastLimit, posMask, lc, literalMask, originLow, originSince, dictionarySize, HistoryStart(position, sinceReset, dictionarySize));
                    state = fast.State;
                    rep0 = fast.Rep0;
                    rep1 = fast.Rep1;
                    rep2 = fast.Rep2;
                    rep3 = fast.Rep3;
                    range = fast.Range;
                    code = fast.Code;
                    inp = fast.Inp;
                    pos = fast.Pos;
                    if (!valid)
                    {
                        status = LzmaStatus.Corrupt;
                        break;
                    }

                    continue;
                }

                if (inp >= fastEnd)
                {
                    if (moreInput)
                    {
                        status = LzmaStatus.Paused;
                        break;
                    }

                    if (!inTail)
                    {
                        // The last bytes, then zeros: the loop runs on, and stops when a symbol has read past them.
                        nint left = (nint)(realEnd - inp);
                        Bounds.Range(0, Math.Max(left, 0) + InputRequired, _tail.Length);
                        new Span<byte>(tail, _tail.Length).Clear();
                        if (left > 0)
                        {
                            Buffer.MemoryCopy(inp, tail, _tail.Length, left);
                        }

                        switchConsumed = (nint)(inp - input);
                        inp = tail;
                        realEnd = tail + Math.Max(left, 0);
                        fastEnd = realEnd + 1;
                        inTail = true;
                    }

                    if (inp > realEnd)
                    {
                        status = LzmaStatus.InputEnd;
                        break;
                    }
                }

                if (pos == limit && finishing)
                {
                    // The chunk's end: one more byte when the range is low, then a code of zero.
                    if (range < TopValue)
                    {
                        if (inp >= realEnd)
                        {
                            status = LzmaStatus.InputEnd;
                            break;
                        }

                        range <<= 8;
                        code = (code << 8) | *inp++;
                    }

                    if (code == 0 || TMode.Plain || (flags & LzmaFlags.EndMarkerAllowed) == 0)
                    {
                        status = code == 0 ? LzmaStatus.Done : LzmaStatus.Corrupt;
                        break;
                    }

                    // The known size decoded and the range decoder not at its end: the next symbol
                    // must be the end of payload marker.
                    endMarkerValid = true;
                    sizeEnded = true;
                    finishing = false;
                }
                else if (pos > roomEnd && roomEnd != null && !finishing)
                {
                    status = LzmaStatus.Paused;
                    break;
                }

                // The output full before the chunk's end, liblzma decodes the next symbol before it
                // finds no room for it, with every check on the way, and so does this: the symbol
                // stops where it would write.
                extra = pos == limit;

                // SAFETY: the caller keeps the dictionary in the output before `position`, and distances are
                // checked against it: reads stay from HistoryStart to `pos`.
                uint offset = (uint)(nuint)pos + originLow;
                uint posState = offset & posMask;
                ushort* prob = probs + IsMatch + (state << 4) + posState;
                if (DecodeBit(prob, ref range, ref code, ref inp) == 0)
                {
                    // A literal, in the coder of its position's low bits and the previous byte's high ones.
                    uint previous = pos == firstByte ? 0u : pos[-1];
                    ushort* literal = probs + Literal + (3 * ((((offset << 8) + previous) & literalMask) << lc));
                    uint symbol = 1;
                    if (state < LiteralStates)
                    {
                        state = state <= 3 ? 0 : state - 3;
                        symbol = DecodeTreeFrom(literal, 1, 0x100, ref range, ref code, ref inp);
                    }
                    else
                    {
                        state = state <= 9 ? state - 3 : state - 6;
                        Bounds.Within(pos - rep0 - 1, 1, HistoryStart(position, sinceReset, dictionarySize), pos);
                        uint matchByte = pos[-(nint)rep0 - 1];
                        symbol = DecodeMatched(literal, matchByte, ref range, ref code, ref inp);
                    }

                    if (inTail && inp > realEnd)
                    {
                        status = LzmaStatus.InputEnd;
                        break;
                    }

                    if (extra)
                    {
                        status = sizeEnded ? LzmaStatus.Corrupt : LzmaStatus.OutputFull;
                        break;
                    }

                    Bounds.Within(pos, 1, pos, limit);
                    *pos++ = (byte)symbol;
                    continue;
                }

                uint length;
                if (DecodeBit(probs + IsRep + state, ref range, ref code, ref inp) == 0)
                {
                    // A match: its length, then its distance.
                    state = state < LiteralStates ? 7u : 10u;
                    rep3 = rep2;
                    rep2 = rep1;
                    rep1 = rep0;
                    length = DecodeLength(probs + MatchLen, posState, ref range, ref code, ref inp);

                    ushort* slotProbs = probs + DistSlot + ((length < DistStates + MatchLenMin ? length - MatchLenMin : DistStates - 1) << 6);
                    uint slot = DecodeTreeFlat(slotProbs, 6, ref range, ref code, ref inp);
                    if (slot < DistModelStart)
                    {
                        rep0 = slot;
                    }
                    else
                    {
                        int limitBits = (int)(slot >> 1) - 1;
                        rep0 = (2 | (slot & 1)) << limitBits;
                        if (slot < DistModelEnd)
                        {
                            // A reverse tree of 1 to 5 bits, in the special distances' probabilities.
                            ushort* special = probs + DistSpecial + ((nint)rep0 - (nint)slot - 1);
                            uint symbol = 1;
                            uint add = 1;
                            do
                            {
                                uint bit = DecodeBit(special + symbol, ref range, ref code, ref inp);
                                symbol = (symbol << 1) | bit;
                                rep0 += bit == 0 ? 0 : add;
                                add <<= 1;
                            }
                            while (--limitBits > 0);
                        }
                        else
                        {
                            // Direct bits, then four aligned ones in a reverse tree.
                            int direct = limitBits - AlignBits;
                            uint high = 0;
                            do
                            {
                                if (range < TopValue)
                                {
                                    range <<= 8;
                                    code = (code << 8) | *inp++;
                                }

                                range >>= 1;
                                code -= range;
                                uint mask = 0u - (code >> 31);
                                code += range & mask;
                                high = (high << 1) + (mask + 1);
                            }
                            while (--direct > 0);

                            rep0 += high << AlignBits;
                            ushort* align = probs + Align;
                            uint b0 = 1 + DecodeBitFlat(align + 1, ref range, ref code, ref inp);
                            uint b1 = 1 + DecodeBitFlat(align + 2 + b0, ref range, ref code, ref inp);
                            uint b2 = 1 + DecodeBitFlat(align + 4 + b0 + (b1 << 1), ref range, ref code, ref inp);
                            uint b3 = 1 + DecodeBitFlat(align + 8 + b0 + (b1 << 1) + (b2 << 2), ref range, ref code, ref inp);
                            rep0 += b0 | (b1 << 1) | (b2 << 2) | (b3 << 3);
                        }
                    }

                    if (inTail && inp > realEnd)
                    {
                        status = LzmaStatus.InputEnd;
                        break;
                    }

                    // dict_is_distance_valid: within what the dictionary holds. The end of payload
                    // marker, a distance of 2^32 - 1, is refused here too unless it may end the data:
                    // then the range decoder ends there, its code at zero.
                    long since = originSince + (long)(nint)pos;
                    nint full = since < dictionarySize ? (nint)since : dictionarySize;
                    if (rep0 >= (nuint)full)
                    {
                        status = LzmaStatus.Corrupt;
                        if (rep0 == uint.MaxValue && endMarkerValid)
                        {
                            if (range < TopValue)
                            {
                                if (inp >= realEnd)
                                {
                                    status = LzmaStatus.InputEnd;
                                    break;
                                }

                                range <<= 8;
                                code = (code << 8) | *inp++;
                            }

                            status = code == 0 ? LzmaStatus.Done : LzmaStatus.Corrupt;
                        }

                        break;
                    }
                }
                else
                {
                    // A repeated match: nothing to repeat before the first byte.
                    if (pos == firstByte)
                    {
                        status = inTail && inp > realEnd ? LzmaStatus.InputEnd : LzmaStatus.Corrupt;
                        break;
                    }

                    if (DecodeBit(probs + IsRep0 + state, ref range, ref code, ref inp) == 0)
                    {
                        if (DecodeBit(probs + IsRep0Long + (state << 4) + posState, ref range, ref code, ref inp) == 0)
                        {
                            // A short repeat: one byte at rep0.
                            state = state < LiteralStates ? 9u : 11u;
                            if (inTail && inp > realEnd)
                            {
                                status = LzmaStatus.InputEnd;
                                break;
                            }

                            if (extra)
                            {
                                status = sizeEnded ? LzmaStatus.Corrupt : LzmaStatus.OutputFull;
                                break;
                            }

                            Bounds.Within(pos - rep0 - 1, 1, HistoryStart(position, sinceReset, dictionarySize), pos);
                            Bounds.Within(pos, 1, pos, limit);
                            *pos = pos[-(nint)rep0 - 1];
                            pos++;
                            continue;
                        }
                    }
                    else
                    {
                        uint distance;
                        if (DecodeBit(probs + IsRep1 + state, ref range, ref code, ref inp) == 0)
                        {
                            distance = rep1;
                        }
                        else
                        {
                            if (DecodeBit(probs + IsRep2 + state, ref range, ref code, ref inp) == 0)
                            {
                                distance = rep2;
                            }
                            else
                            {
                                distance = rep3;
                                rep3 = rep2;
                            }

                            rep2 = rep1;
                        }

                        rep1 = rep0;
                        rep0 = distance;
                    }

                    state = state < LiteralStates ? 8u : 11u;
                    length = DecodeLength(probs + RepLen, posState, ref range, ref code, ref inp);
                    if (inTail && inp > realEnd)
                    {
                        status = LzmaStatus.InputEnd;
                        break;
                    }
                }

                // dict_repeat: the match up to the limit. Past the chunk's end, the chunk is corrupt.
                nint room = (nint)(limit - pos);
                nint count = Math.Min((nint)length, room);
                byte* from = pos - rep0 - 1;
                Bounds.Within(from, 1, HistoryStart(position, sinceReset, dictionarySize), pos);
                Bounds.Within(pos, count, pos, limit);
                if (room - count >= 16)
                {
                    // A match is a few bytes: copied in wide steps, each read after the step before it is
                    // written, up to 15 bytes past its end, which the output has room for below its limit
                    // and which the next symbols write over.
                    Bounds.Within(pos, count + 15, pos, limit);
                    Bounds.Within(from, count + 15, HistoryStart(position, sinceReset, dictionarySize), limit);
                    CopyMatch(pos, from, count, rep0);
                }
                else if (rep0 + 1 >= (nuint)count)
                {
                    Buffer.MemoryCopy(from, pos, count, count);
                }
                else
                {
                    for (nint i = 0; i < count; i++)
                    {
                        pos[i] = from[i];
                    }
                }

                pos += count;
                if (count < length)
                {
                    status = finishing || sizeEnded ? LzmaStatus.Corrupt : LzmaStatus.OutputFull;
                    break;
                }
            }

            consumed = (nint)(inTail ? switchConsumed + ((inp < realEnd ? inp : realEnd) - tail) : inp - input);
        }

        _state = state;
        _rep0 = rep0;
        _rep1 = rep1;
        _rep2 = rep2;
        _rep3 = rep3;
        _range = range;
        _code = code;
        position = pos;
        return status;
    }

    /// <summary>
    /// The symbols of an LZMA2 chunk while the input holds the most a symbol reads
    /// (<paramref name="fastEnd"/>) and the output the longest match and its copy's excess
    /// (<paramref name="fastLimit"/>), past the first byte after a dictionary reset: none of
    /// <see cref="Decode"/>'s other checks can fire, and this loop leaves them out, with the variables
    /// they keep alive. False on a distance beyond the dictionary; the state is written back either way.
    /// </summary>
    /// <remarks>
    /// rep1 to rep3, which only matches and repeated matches touch, stay in <paramref name="fast"/>, in
    /// memory, as liblzma's assembly keeps them: the registers go to the values every bit uses. With them
    /// in locals, the loop spilled in its literals' bits and gained 0.5 to 2% where this one gains 2.5 to
    /// 7% (x64, .NET 11).
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool FastSymbols(
        ushort* probs, ref FastState fast,
        byte* fastEnd, byte* fastLimit, uint posMask, int lc, uint literalMask, uint originLow, long originSince, nint dictionarySize, byte* historyStart)
    {
        uint state = fast.State;
        uint rep0 = fast.Rep0;
        uint range = fast.Range;
        uint code = fast.Code;
        byte* inp = fast.Inp;
        byte* pos = fast.Pos;
        bool valid = true;
        do
        {
            uint offset = (uint)(nuint)pos + originLow;
            uint posState = offset & posMask;
            if (DecodeBit(probs + IsMatch + (state << 4) + posState, ref range, ref code, ref inp) == 0)
            {
                Bounds.Within(pos - 1, 1, historyStart, pos);
                ushort* literal = probs + Literal + (3 * ((((offset << 8) + pos[-1]) & literalMask) << lc));
                uint symbol = 1;
                if (state < LiteralStates)
                {
                    state = state <= 3 ? 0 : state - 3;
                    symbol = DecodeTreeFrom(literal, 1, 0x100, ref range, ref code, ref inp);
                }
                else
                {
                    state = state <= 9 ? state - 3 : state - 6;
                    Bounds.Within(pos - rep0 - 1, 1, historyStart, pos);
                    uint matchByte = pos[-(nint)rep0 - 1];
                    symbol = DecodeMatched(literal, matchByte, ref range, ref code, ref inp);
                }

                Bounds.Within(pos, 1, pos, fastLimit);
                *pos++ = (byte)symbol;
                continue;
            }

            uint length;
            if (DecodeBit(probs + IsRep + state, ref range, ref code, ref inp) == 0)
            {
                state = state < LiteralStates ? 7u : 10u;
                fast.Rep3 = fast.Rep2;
                fast.Rep2 = fast.Rep1;
                fast.Rep1 = rep0;
                length = DecodeLength(probs + MatchLen, posState, ref range, ref code, ref inp);
                ushort* slotProbs = probs + DistSlot + ((length < DistStates + MatchLenMin ? length - MatchLenMin : DistStates - 1) << 6);
                uint slot = DecodeTreeFlat(slotProbs, 6, ref range, ref code, ref inp);
                if (slot < DistModelStart)
                {
                    rep0 = slot;
                }
                else
                {
                    int limitBits = (int)(slot >> 1) - 1;
                    rep0 = (2 | (slot & 1)) << limitBits;
                    if (slot < DistModelEnd)
                    {
                        ushort* special = probs + DistSpecial + ((nint)rep0 - (nint)slot - 1);
                        uint symbol = 1;
                        uint add = 1;
                        do
                        {
                            uint bit = DecodeBit(special + symbol, ref range, ref code, ref inp);
                            symbol = (symbol << 1) | bit;
                            rep0 += bit == 0 ? 0 : add;
                            add <<= 1;
                        }
                        while (--limitBits > 0);
                    }
                    else
                    {
                        int direct = limitBits - AlignBits;
                        uint high = 0;
                        do
                        {
                            if (range < TopValue)
                            {
                                range <<= 8;
                                code = (code << 8) | *inp++;
                            }

                            range >>= 1;
                            code -= range;
                            uint mask = 0u - (code >> 31);
                            code += range & mask;
                            high = (high << 1) + (mask + 1);
                        }
                        while (--direct > 0);

                        rep0 += high << AlignBits;
                        ushort* align = probs + Align;
                        uint b0 = 1 + DecodeBitFlat(align + 1, ref range, ref code, ref inp);
                        uint b1 = 1 + DecodeBitFlat(align + 2 + b0, ref range, ref code, ref inp);
                        uint b2 = 1 + DecodeBitFlat(align + 4 + b0 + (b1 << 1), ref range, ref code, ref inp);
                        uint b3 = 1 + DecodeBitFlat(align + 8 + b0 + (b1 << 1) + (b2 << 2), ref range, ref code, ref inp);
                        rep0 += b0 | (b1 << 1) | (b2 << 2) | (b3 << 3);
                    }
                }

                // dict_is_distance_valid; LZMA2 has no end of payload marker.
                long since = originSince + (long)(nint)pos;
                nint full = since < dictionarySize ? (nint)since : dictionarySize;
                if (rep0 >= (nuint)full)
                {
                    valid = false;
                    break;
                }
            }
            else
            {
                if (DecodeBit(probs + IsRep0 + state, ref range, ref code, ref inp) == 0)
                {
                    if (DecodeBit(probs + IsRep0Long + (state << 4) + posState, ref range, ref code, ref inp) == 0)
                    {
                        state = state < LiteralStates ? 9u : 11u;
                        Bounds.Within(pos - rep0 - 1, 1, historyStart, pos);
                        Bounds.Within(pos, 1, pos, fastLimit);
                        *pos = pos[-(nint)rep0 - 1];
                        pos++;
                        continue;
                    }
                }
                else
                {
                    uint distance;
                    if (DecodeBit(probs + IsRep1 + state, ref range, ref code, ref inp) == 0)
                    {
                        distance = fast.Rep1;
                    }
                    else
                    {
                        if (DecodeBit(probs + IsRep2 + state, ref range, ref code, ref inp) == 0)
                        {
                            distance = fast.Rep2;
                        }
                        else
                        {
                            distance = fast.Rep3;
                            fast.Rep3 = fast.Rep2;
                        }

                        fast.Rep2 = fast.Rep1;
                    }

                    fast.Rep1 = rep0;
                    rep0 = distance;
                }

                state = state < LiteralStates ? 8u : 11u;
                length = DecodeLength(probs + RepLen, posState, ref range, ref code, ref inp);
            }

            // The whole match fits, its copy's excess too: wide steps.
            byte* from = pos - rep0 - 1;
            Bounds.Within(from, 1, historyStart, pos);
            Bounds.Within(pos, (nint)length + 15, pos, fastLimit + LzmaSymbolEncoder.MatchLenMax + 16);
            CopyMatch(pos, from, (nint)length, rep0);
            pos += length;
        }
        while (inp < fastEnd && pos < fastLimit);

        fast.State = state;
        fast.Rep0 = rep0;
        fast.Range = range;
        fast.Code = code;
        fast.Inp = inp;
        fast.Pos = pos;
        return valid;
    }

    /// <summary>The decoder's state, into <see cref="FastSymbols"/> and back.</summary>
    private struct FastState
    {
        public uint State;
        public uint Rep0;
        public uint Rep1;
        public uint Rep2;
        public uint Rep3;
        public uint Range;
        public uint Code;
        public byte* Inp;
        public byte* Pos;
    }

    /// <summary>
    /// A match of <paramref name="count"/> bytes from <paramref name="from"/>, <paramref name="distance"/> + 1
    /// bytes back: 16 bytes a step from a distance of 16, 8 from 8, one byte repeated at the distance of 1,
    /// a byte at a time below. Each step reads what the steps before it wrote, as the format means; the
    /// steps write up to 15 bytes past the match, which the caller has room for.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyMatch(byte* pos, byte* from, nint count, uint distance)
    {
        byte* end = pos + count;
        if (distance >= 15)
        {
            do
            {
                Vector128.Store(Vector128.Load(from), pos);
                pos += 16;
                from += 16;
            }
            while (pos < end);
        }
        else if (distance >= 7)
        {
            do
            {
                Unsafe.WriteUnaligned(pos, Unsafe.ReadUnaligned<ulong>(from));
                pos += 8;
                from += 8;
            }
            while (pos < end);
        }
        else if (distance == 0)
        {
            Unsafe.InitBlockUnaligned(pos, *from, (uint)count);
        }
        else
        {
            do
            {
                *pos++ = *from++;
            }
            while (pos < end);
        }
    }

    /// <summary>The first byte a distance may reach, for the assertions: the dictionary before the chunk.</summary>
    private static byte* HistoryStart(byte* position, long sinceReset, nint dictionarySize) =>
        position - (nint)Math.Min(sinceReset, (long)dictionarySize);

    /// <summary>One bit in its probability: <c>rc_if_0</c>, <c>rc_update_0</c>, <c>rc_update_1</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint DecodeBit(ushort* prob, ref uint range, ref uint code, ref byte* inp)
    {
        if (range < TopValue)
        {
            range <<= 8;
            code = (code << 8) | *inp++;
        }

        uint p = *prob;
        uint bound = (range >> BitModelTotalBits) * p;
        if (code < bound)
        {
            range = bound;
            *prob = (ushort)(p + ((BitModelTotal - p) >> MoveBits));
            return 0;
        }

        range -= bound;
        code -= bound;
        *prob = (ushort)(p - (p >> MoveBits));
        return 1;
    }


    /// <summary>
    /// One bit, as <see cref="DecodeBit"/>, without a branch on its value: for the bits that come out either
    /// way about as often, where a mispredicted branch costs more than both sides. Returns the bit less one,
    /// 0 for a one and all ones for a zero: the borrow of the 64-bit difference between the code and the
    /// bound, which the JIT has no branch to make of.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint DecodeBitFlat(ushort* prob, ref uint range, ref uint code, ref byte* inp)
    {
        if (range < TopValue)
        {
            range <<= 8;
            code = (code << 8) | *inp++;
        }

        uint p = *prob;
        uint bound = (range >> BitModelTotalBits) * p;
        ulong difference = (ulong)code - bound;
        uint zero = (uint)(difference >> 32);
        uint low = bound & zero;
        range = low | ((range - bound) & ~zero);
        code = (uint)difference + low;
        *prob = (ushort)(p - (uint)((int)(p + (zero & ZeroStep)) >> MoveBits));
        return zero;
    }

    /// <summary>A tree of <paramref name="bits"/> bits, most significant first: the symbol, less 2^bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint DecodeTree(ushort* probs, int bits, ref uint range, ref uint code, ref byte* inp)
    {
        uint symbol = 1;
        uint end = 1u << bits;
        do
        {
            symbol = (symbol << 1) | DecodeBit(probs + symbol, ref range, ref code, ref inp);
        }
        while (symbol < end);

        return symbol - end;
    }

    /// <summary><see cref="DecodeTree"/> without a branch on the bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint DecodeTreeFlat(ushort* probs, int bits, ref uint range, ref uint code, ref byte* inp) =>
        DecodeTreeFrom(probs, 1, 1u << bits, ref range, ref code, ref inp) - (1u << bits);

    /// <summary>
    /// A literal after a match, its tree picked at each bit by the bit of the byte at rep0, as long as they
    /// agree; the bits after the first that differs are a plain literal's. A node's children are read before
    /// the bit is known, as in <see cref="DecodeTreeFrom"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint DecodeMatched(ushort* probs, uint matchByte, ref uint range, ref uint code, ref byte* inp)
    {
        // While the literal agrees with the byte at rep0, the tree is that byte's: its bit is at 0x100.
        uint symbol = 1;
        matchByte <<= 1;
        uint at = 0x101 + (matchByte & 0x100);
        uint p = probs[at];
        do
        {
            if (range < TopValue)
            {
                range <<= 8;
                code = (code << 8) | *inp++;
            }

            uint matchBit = matchByte & 0x100;
            matchByte <<= 1;
            uint next = (2 * symbol) + 0x100 + (matchByte & 0x100);
            Bounds.Index((nint)at, LiteralCoderSize);
            Bounds.Range((nint)next, 2, LiteralCoderSize + LiteralReadAhead);
            uint children = Unsafe.ReadUnaligned<uint>(probs + next);
            uint bound = (range >> BitModelTotalBits) * p;
            ulong difference = (ulong)code - bound;
            uint zero = (uint)(difference >> 32);
            uint low = bound & zero;
            range = low | ((range - bound) & ~zero);
            code = (uint)difference + low;
            probs[at] = (ushort)(p - (uint)((int)(p + (zero & ZeroStep)) >> MoveBits));
            symbol = (symbol << 1) + 1 + zero;
            if (((matchBit ^ zero) & 0x100) == 0)
            {
                // The bit differs: a plain literal's from here on.
                return symbol < 0x100 ? DecodeTreeFrom(probs, symbol, 0x100, ref range, ref code, ref inp) : symbol;
            }

            at = next + 1 + zero;
            p = (children << (int)(zero & 16)) >> 16;
        }
        while (symbol < 0x100);

        return symbol;
    }

    /// <summary>
    /// A tree's bits from the node <paramref name="symbol"/> down to <paramref name="end"/>, without a branch
    /// on them. A node's two children lie side by side: both are read before the bit that picks one is known,
    /// so that no load waits on it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint DecodeTreeFrom(ushort* probs, uint symbol, uint end, ref uint range, ref uint code, ref byte* inp)
    {
        uint p = probs[symbol];
        do
        {
            if (range < TopValue)
            {
                range <<= 8;
                code = (code << 8) | *inp++;
            }

            uint children = Unsafe.ReadUnaligned<uint>(probs + (2 * (nuint)symbol));
            uint bound = (range >> BitModelTotalBits) * p;
            ulong difference = (ulong)code - bound;
            uint zero = (uint)(difference >> 32);
            uint low = bound & zero;
            range = low | ((range - bound) & ~zero);
            code = (uint)difference + low;
            probs[symbol] = (ushort)(p - (uint)((int)(p + (zero & ZeroStep)) >> MoveBits));
            symbol = (symbol << 1) + 1 + zero;
            p = (children << (int)(zero & 16)) >> 16;
        }
        while (symbol < end);

        return symbol;
    }

    /// <summary>A match's length, 2 to 273, from a length coder: <c>len_decode_fast</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint DecodeLength(ushort* coder, uint posState, ref uint range, ref uint code, ref byte* inp)
    {
        if (DecodeBit(coder + LenChoice, ref range, ref code, ref inp) == 0)
        {
            return MatchLenMin + DecodeTree(coder + LenLow + (posState << 3), 3, ref range, ref code, ref inp);
        }

        if (DecodeBit(coder + LenChoice2, ref range, ref code, ref inp) == 0)
        {
            return MatchLenMin + 8 + DecodeTree(coder + LenMid + (posState << 3), 3, ref range, ref code, ref inp);
        }

        return MatchLenMin + 16 + DecodeTree(coder + LenHigh, 8, ref range, ref code, ref inp);
    }
}
