using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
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

    /// <summary>What a zero adds to a probability before the shift that both bits share (<see cref="Updated"/>).</summary>
    private const int ZeroStep = (1 << MoveBits) - 1 - (int)BitModelTotal;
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

    // A length coder: choice, choice2, low[16][8], mid[16][8], high[256].
    private const int LenChoice = 0;
    private const int LenChoice2 = 1;
    private const int LenLow = 2;
    private const int LenMid = LenLow + (PosStatesMax << 3);
    private const int LenHigh = LenMid + (PosStatesMax << 3);
    private const int LenCoderSize = LenHigh + 256;

    /// <summary>The probabilities, pinned for the life of the decoder.</summary>
    private readonly ushort[] _probabilities = GC.AllocateUninitializedArray<ushort>(ProbabilityCount, pinned: true);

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
        LzmaFlags flags = LzmaFlags.None)
    {
        consumed = 0;
        SymbolState s = new() { State = _state, Rep0 = _rep0, Rep1 = _rep1, Rep2 = _rep2, Rep3 = _rep3, Position = position, InputEnd = inputEnd };
        if ((flags & LzmaFlags.Resume) != 0)
        {
            s.Range = _range;
            s.Code = _code;
            s.Input = input;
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

            s.Range = uint.MaxValue;
            s.Code = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<uint>(input + 1));
            s.Input = input + 5;
        }

        bool finishing = chunkEnd <= outputEnd;
        byte* limit = finishing ? chunkEnd : outputEnd;

        // Streaming: the decoding pauses between symbols short of input or of room for the longest match.
        bool moreInput = (flags & LzmaFlags.MoreInput) != 0;
        byte* roomEnd = (flags & LzmaFlags.KeepRoom) != 0 ? outputEnd - LzmaSymbolEncoder.MatchLenMax : null;

        // LZMA1: the end of payload marker, a match at the distance 2^32 - 1, ends data of an unknown
        // size, or may come once a known size is decoded; once it is, any symbol but the marker is corrupt.
        bool endMarkerValid = (flags & LzmaFlags.EndMarkerRequired) != 0;
        bool sizeEnded = false;

        // The input runs without checks up to fastEnd; past it, from the tail's copy of the last bytes.
        byte* realEnd = inputEnd;
        byte* fastEnd = inputEnd - InputRequired;
        nint switchConsumed = 0;
        bool inTail = false;

        // Positions count from the last dictionary reset, wherever it lies; before the first byte
        // after it, there is no previous byte and nothing to repeat.
        long origin = sinceReset - (long)(nint)position;
        byte* firstByte = sinceReset == 0 ? position : null;
        byte* historyStart = position - (nint)Math.Min(sinceReset, (long)dictionarySize);
        byte* fastLimit = roomEnd != null && !finishing && roomEnd < limit ? roomEnd + 1 : limit;
        LzmaStatus status;

        fixed (ushort* probs = _probabilities)
        fixed (byte* tail = _tail)
        {
            while (true)
            {
                // SAFETY: a symbol starts before fastEnd, InputRequired bytes at least from the end of what may
                // be read, and reads no more than those. Its bits read a byte at a time, going past each: where
                // they stop is the end of all they read.
                Bounds.Before(fastEnd - 1, InputRequired, s.InputEnd);

                // All but the first symbol after a dictionary reset and the one past the output's end.
                if (s.Input < fastEnd && s.Position < fastLimit && s.Position != firstByte)
                {
                    SymbolStop stop = DecodeSymbols(probs, ref s, fastEnd, fastLimit, limit, origin, dictionarySize, historyStart);
                    Bounds.Before(s.Input, 0, s.InputEnd);
                    if (inTail && s.Input > realEnd)
                    {
                        // The last symbol read past the input: whatever it decoded to, it does not count.
                        s.Position = s.SymbolStart;
                        status = LzmaStatus.InputEnd;
                        break;
                    }

                    if (stop == SymbolStop.Distance)
                    {
                        status = EndMarker(ref s, endMarkerValid, realEnd);
                        break;
                    }

                    if (stop == SymbolStop.Length)
                    {
                        status = finishing ? LzmaStatus.Corrupt : LzmaStatus.OutputFull;
                        break;
                    }

                    continue;
                }

                if (s.Input >= fastEnd)
                {
                    if (moreInput)
                    {
                        status = LzmaStatus.Paused;
                        break;
                    }

                    if (!inTail)
                    {
                        // The last bytes, then zeros: the loop runs on, and stops when a symbol has read past them.
                        nint left = (nint)(realEnd - s.Input);
                        Bounds.Range(0, Math.Max(left, 0) + InputRequired, _tail.Length);
                        new Span<byte>(tail, _tail.Length).Clear();
                        if (left > 0)
                        {
                            Buffer.MemoryCopy(s.Input, tail, _tail.Length, left);
                        }

                        switchConsumed = (nint)(s.Input - input);
                        s.Input = tail;
                        s.InputEnd = tail + _tail.Length;
                        realEnd = tail + Math.Max(left, 0);
                        fastEnd = realEnd + 1;
                        inTail = true;
                        continue;
                    }

                    status = LzmaStatus.InputEnd;
                    break;
                }

                if (s.Position == limit && finishing)
                {
                    // The chunk's end, where the range decoder ends.
                    status = Finish(ref s, realEnd);
                    if (status != LzmaStatus.Corrupt || (flags & LzmaFlags.EndMarkerAllowed) == 0)
                    {
                        break;
                    }

                    // The known size decoded and the range decoder not at its end: the next symbol
                    // must be the end of payload marker.
                    endMarkerValid = true;
                    sizeEnded = true;
                    finishing = false;
                }
                else if (s.Position > roomEnd && roomEnd != null && !finishing)
                {
                    status = LzmaStatus.Paused;
                    break;
                }

                // One symbol with every check. The output full before the chunk's end, liblzma decodes the
                // next symbol before it finds no room for it, with every check on the way, and so does this:
                // the symbol stops where it would write.
                byte* pos = s.Position;
                uint offset = (uint)(origin + (long)(nint)pos);
                uint posState = offset & _posMask;
                bool literal = DecodeBit(probs + IsMatch + (s.State << 4) + posState, ref s) == 0;
                uint symbol = 0;
                nint length = 1;
                if (literal)
                {
                    uint previous = pos == firstByte ? 0u : pos[-1];
                    symbol = DecodeLiteral(LiteralCoder(probs, offset, previous, _literalMask, _lc), pos, historyStart, ref s);
                }
                else if (DecodeBit(probs + IsRep + s.State, ref s) == 0)
                {
                    length = (nint)DecodeMatch(probs, posState, ref s);
                }
                else if (pos != firstByte)
                {
                    length = (nint)DecodeRepeat(probs, posState, ref s);
                }

                Bounds.Before(s.Input, 0, s.InputEnd);
                if (inTail && s.Input > realEnd)
                {
                    status = LzmaStatus.InputEnd;
                    break;
                }

                // Before the first byte, nothing to repeat either.
                if (!literal && !IsDistanceValid(s.Rep0, origin + (long)(nint)pos, dictionarySize))
                {
                    status = EndMarker(ref s, endMarkerValid, realEnd);
                    break;
                }

                nint count = Math.Min(length, (nint)(limit - pos));
                if (literal && count > 0)
                {
                    *pos = (byte)symbol;
                }
                else
                {
                    CopyBytes(pos, pos - s.Rep0 - 1, count);
                }

                s.Position += count;
                if (count < length)
                {
                    status = finishing || sizeEnded ? LzmaStatus.Corrupt : LzmaStatus.OutputFull;
                    break;
                }
            }

            consumed = (nint)(inTail ? switchConsumed + ((s.Input < realEnd ? s.Input : realEnd) - tail) : s.Input - input);
        }

        _state = s.State;
        _rep0 = s.Rep0;
        _rep1 = s.Rep1;
        _rep2 = s.Rep2;
        _rep3 = s.Rep3;
        _range = (uint)s.Range;
        _code = (uint)s.Code;
        position = s.Position;
        return status;
    }

    /// <summary>
    /// The range decoder's end, at a chunk's end or after the end of payload marker: one more byte when the
    /// range is low, then a code of zero.
    /// </summary>
    private static LzmaStatus Finish(ref SymbolState s, byte* inputEnd)
    {
        if (s.Range < TopValue)
        {
            if (s.Input >= inputEnd)
            {
                return LzmaStatus.InputEnd;
            }

            s.Range <<= 8;
            s.Code = (uint)(s.Code << 8) | *s.Input++;
        }

        return s.Code == 0 ? LzmaStatus.Done : LzmaStatus.Corrupt;
    }

    /// <summary>
    /// A distance past the dictionary: corrupt, the end of payload marker, a distance of 2^32 - 1, too
    /// unless it may end the data, where the range decoder ends as well.
    /// </summary>
    private static LzmaStatus EndMarker(ref SymbolState s, bool valid, byte* inputEnd) =>
        valid && s.Rep0 == uint.MaxValue ? Finish(ref s, inputEnd) : LzmaStatus.Corrupt;

    /// <summary>Why <see cref="DecodeSymbols"/> stopped.</summary>
    private enum SymbolStop
    {
        /// <summary>The end of the input or of the output is near.</summary>
        End,

        /// <summary>A match's distance is beyond the dictionary.</summary>
        Distance,

        /// <summary>A match is longer than the output's room, which it has filled.</summary>
        Length,
    }

    /// <summary>The decoder between two symbols, or two parts of one.</summary>
    private struct SymbolState
    {
        public uint State;
        public uint Rep0;
        public uint Rep1;
        public uint Rep2;
        public uint Rep3;

        /// <summary>The range decoder: 32-bit values, in 64 bits for a difference's sign to be its borrow.</summary>
        public ulong Range;
        public ulong Code;
        public byte* Input;
        public byte* Position;

        /// <summary>Where the last symbol of <see cref="DecodeSymbols"/> starts.</summary>
        public byte* SymbolStart;

        /// <summary>Where the bytes that <see cref="Input"/> may read end, for the assertions: the input's end, or the tail's.</summary>
        public byte* InputEnd;
    }

    /// <summary>
    /// The symbols until the input reaches <paramref name="fastEnd"/> or the output <paramref name="fastLimit"/>,
    /// none of them the first after a dictionary reset: what is left to check is a match's distance and,
    /// against <paramref name="limit"/>, its length.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A symbol's bits decode in methods of their own, one for each run of bits without a loop: a literal, a
    /// literal after a match, a length and its slot, a distance. Each bit waits for the one before it, and
    /// the wait is the decoder's time: 6 cycles where the range and the code are picked with conditional
    /// moves, 8 where a mask picks them. The JIT makes conditional moves of <c>condition ? a : b</c> in code
    /// that no loop goes through again, and in no other; and a method of a few hundred instructions keeps
    /// its values in registers, where one for the whole symbol spilled hundreds of them (x64, .NET 11).
    /// </para>
    /// <para>
    /// These methods are compiled once, at their first call, and without a profile
    /// (<see cref="MethodImplOptions.AggressiveOptimization"/>). With one, the JIT moves the range's
    /// normalization, taken once in ten bits, out of their line: a literal cost 15% more.
    /// </para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private SymbolStop DecodeSymbols(
        ushort* probs, ref SymbolState s, byte* fastEnd, byte* fastLimit, byte* limit, long origin, nint dictionarySize, byte* historyStart)
    {
        uint posMask = _posMask;
        uint literalMask = _literalMask;
        int lc = _lc;
        do
        {
            byte* pos = s.Position;
            s.SymbolStart = pos;
            uint offset = (uint)(origin + (long)(nint)pos);
            uint posState = offset & posMask;
            if (DecodeBit(probs + IsMatch + (s.State << 4) + posState, ref s) == 0)
            {
                Bounds.Within(pos - 1, 1, historyStart, pos);
                Bounds.Within(pos, 1, pos, limit);
                *pos = (byte)DecodeLiteral(LiteralCoder(probs, offset, pos[-1], literalMask, lc), pos, historyStart, ref s);
                s.Position = pos + 1;
                continue;
            }

            nint length;
            if (DecodeBit(probs + IsRep + s.State, ref s) == 0)
            {
                length = (nint)DecodeMatch(probs, posState, ref s);
                if (!IsDistanceValid(s.Rep0, origin + (long)(nint)pos, dictionarySize))
                {
                    return SymbolStop.Distance;
                }
            }
            else
            {
                length = (nint)DecodeRepeat(probs, posState, ref s);
            }

            uint distance = s.Rep0;
            byte* from = pos - distance - 1;
            Bounds.Within(from, 1, historyStart, pos);
            if (limit - pos < length + CopyExcess)
            {
                nint count = Math.Min(length, (nint)(limit - pos));
                CopyBytes(pos, from, count);
                s.Position = pos + count;
                if (count < length)
                {
                    return SymbolStop.Length;
                }

                continue;
            }

            s.Position = pos + length;
            Bounds.Within(pos, length + CopyExcess, pos, limit);
            CopyMatch(pos, from, length, distance);
        }
        while (s.Input < fastEnd && s.Position < fastLimit);

        return SymbolStop.End;
    }

    /// <summary>dict_is_distance_valid: within what the dictionary holds.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsDistanceValid(uint rep0, long sinceReset, nint dictionarySize) =>
        rep0 < (nuint)(sinceReset < dictionarySize ? (nint)sinceReset : dictionarySize);

    /// <summary>What <see cref="CopyMatch"/> may write past a match, at most.</summary>
    private const int CopyExcess = 31;

    /// <summary>
    /// A match of <paramref name="count"/> bytes from <paramref name="from"/>, <paramref name="distance"/> + 1
    /// bytes back: 16 bytes a step from a distance of 16, the first two whatever the length, 8 from 8, one
    /// byte repeated at the distance of 1, a byte at a time below. Each step reads what the steps before it
    /// wrote, as the format means; the steps write up to <see cref="CopyExcess"/> bytes past the match,
    /// which the caller has room for.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyMatch(byte* pos, byte* from, nint count, uint distance)
    {
        byte* end = pos + count;
        if (distance >= 15)
        {
            Bounds.Before(pos, 32, end + CopyExcess);
            Vector128.Store(Vector128.Load(from), pos);
            Vector128.Store(Vector128.Load(from + 16), pos + 16);
            for (nint i = 32; i < count; i += 16)
            {
                Bounds.Before(pos + i, 16, end + CopyExcess);
                Vector128.Store(Vector128.Load(from + i), pos + i);
            }
        }
        else if (distance >= 7)
        {
            do
            {
                Bounds.Before(pos, 8, end + CopyExcess);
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

    /// <summary>A match's bytes and no more, near the output's end.</summary>
    private static void CopyBytes(byte* pos, byte* from, nint count)
    {
        for (nint i = 0; i < count; i++)
        {
            pos[i] = from[i];
        }
    }

    /// <summary>The coder of a literal: by its position's low bits and the previous byte's high ones.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort* LiteralCoder(ushort* probs, uint offset, uint previous, uint literalMask, int lc) =>
        probs + Literal + (3 * ((((offset << 8) + previous) & literalMask) << lc));

    /// <summary>A literal, and the state after it: its byte in the low 8 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint DecodeLiteral(ushort* coder, byte* pos, byte* historyStart, ref SymbolState s)
    {
        uint state = s.State;
        if (state < LiteralStates)
        {
            s.State = state <= 3 ? 0 : state - 3;
            return DecodeByte(coder, ref s);
        }

        s.State = state <= 9 ? state - 3 : state - 6;
        Bounds.Within(pos - s.Rep0 - 1, 1, historyStart, pos);
        return DecodeMatchedByte(coder, pos[-(nint)s.Rep0 - 1], ref s);
    }

    /// <summary>A match, past its first two bits: its length, its distance into rep0, the state after it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint DecodeMatch(ushort* probs, uint posState, ref SymbolState s)
    {
        s.State = s.State < LiteralStates ? 7u : 10u;
        s.Rep3 = s.Rep2;
        s.Rep2 = s.Rep1;
        s.Rep1 = s.Rep0;
        uint lengthAndSlot = DecodeLengthAndSlot(probs, posState, ref s);
        uint slot = lengthAndSlot & 63;
        uint distance = slot;
        if (slot >= DistModelStart)
        {
            int bits = (int)(slot >> 1) - 1;
            distance = (2 | (slot & 1)) << bits;
            distance += slot < DistModelEnd
                ? DecodeNear(probs + DistSpecial + ((nint)distance - (nint)slot - 1), bits, ref s)
                : DecodeFar(probs + Align, bits - AlignBits, ref s);
        }

        s.Rep0 = distance;
        return lengthAndSlot >> 8;
    }

    /// <summary>
    /// A repeated match, past its first two bits: its length, 1 for a short repeat, its distance into rep0,
    /// the state after it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint DecodeRepeat(ushort* probs, uint posState, ref SymbolState s)
    {
        uint state = s.State;
        if (DecodeBit(probs + IsRep0 + state, ref s) == 0)
        {
            if (DecodeBit(probs + IsRep0Long + (state << 4) + posState, ref s) == 0)
            {
                s.State = state < LiteralStates ? 9u : 11u;
                return 1;
            }
        }
        else
        {
            uint distance;
            if (DecodeBit(probs + IsRep1 + state, ref s) == 0)
            {
                distance = s.Rep1;
            }
            else
            {
                if (DecodeBit(probs + IsRep2 + state, ref s) == 0)
                {
                    distance = s.Rep2;
                }
                else
                {
                    distance = s.Rep3;
                    s.Rep3 = s.Rep2;
                }

                s.Rep2 = s.Rep1;
            }

            s.Rep1 = s.Rep0;
            s.Rep0 = distance;
        }

        s.State = state < LiteralStates ? 8u : 11u;
        return DecodeRepeatLength(probs + RepLen, posState, ref s);
    }

    /// <summary>
    /// One bit in its probability, with a branch on it: <c>rc_if_0</c>, <c>rc_update_0</c>,
    /// <c>rc_update_1</c>. For the bits that say what a symbol is, which the decoder branches on.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint DecodeBit(ushort* prob, ref SymbolState s)
    {
        ulong range = s.Range;
        ulong code = s.Code;
        byte* inp = s.Input;
        uint bit = DecodeBit(prob, ref range, ref code, ref inp);
        s.Range = range;
        s.Code = code;
        s.Input = inp;
        return bit;
    }

    /// <inheritdoc cref="DecodeBit(ushort*, ref SymbolState)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint DecodeBit(ushort* prob, ref ulong range, ref ulong code, ref byte* inp)
    {
        Normalize(ref range, ref code, ref inp);
        uint p = *prob;
        ulong bound = (range >> BitModelTotalBits) * p;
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

    /// <summary>One more byte of the input into the code, when the range is low.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Normalize(ref ulong range, ref ulong code, ref byte* inp)
    {
        if (range < TopValue)
        {
            range <<= 8;
            code = (uint)(code << 8) | *inp++;
        }
    }

    /// <summary>
    /// One bit of a tree, <paramref name="node"/> going from a node to the child the bit names and
    /// <paramref name="p"/> to its probability, without a branch on the bit: each comes out about as often,
    /// where a mispredicted branch costs more than both sides.
    /// </summary>
    /// <remarks>
    /// The order is the JIT's: one comparison serves the three choices when nothing between them changes the
    /// processor's flags, and the statements between them keep it from making a branch of the three
    /// together. A node's two children lie side by side: both are read before the bit that picks one is
    /// known, so that no load waits for it.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DecodeNode(ushort* tree, ref nuint node, ref ulong p, ref ulong range, ref ulong code, ref byte* inp)
    {
        Normalize(ref range, ref code, ref inp);
        ulong bound = (range >> BitModelTotalBits) * p;
        ulong rest = code - bound;
        long zero = (long)rest >> 63;
        tree[node] = Updated(p, zero);
        range -= bound;
        node += node;
        range = code < bound ? bound : range;
        ulong p0 = tree[node];
        ulong p1 = tree[node + 1];
        p = code < bound ? p0 : p1;
        node = node + (nuint)zero + 1;
        code = code < bound ? code : rest;
    }

    /// <summary>The last bit of a tree, as <see cref="DecodeNode"/>: its node has no children to read.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DecodeLastNode(ushort* prob, ref nuint node, ulong p, ref ulong range, ref ulong code, ref byte* inp)
    {
        Normalize(ref range, ref code, ref inp);
        ulong bound = (range >> BitModelTotalBits) * p;
        ulong rest = code - bound;
        long zero = (long)rest >> 63;
        *prob = Updated(p, zero);
        range -= bound;
        node += node;
        range = code < bound ? bound : range;
        node = node + (nuint)zero + 1;
        code = code < bound ? code : rest;
    }

    /// <summary>
    /// A probability after its bit, all ones in <paramref name="zero"/> for a zero and none for a one:
    /// <c>p - (p >> 5)</c> after a one becomes <c>p + ((2048 - p) >> 5)</c>, both by one shift.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort Updated(ulong p, long zero) => (ushort)(p - (ulong)((long)(p + (ulong)(zero & ZeroStep)) >> MoveBits));

    /// <summary>
    /// One bit of a literal after a match, as <see cref="DecodeNode"/>. The coder holds three trees: a plain
    /// literal's, then, as long as the literal agrees with the byte at rep0, those for a zero and for a one
    /// there. <paramref name="node"/> holds both the tree, from its bit 8, and the node, and
    /// <paramref name="match"/> the byte at rep0, the bit to come at 0x100.
    /// </summary>
    /// <remarks>
    /// The two nodes that may come next lie in different trees, but both are known before the bit: read
    /// ahead too, where liblzma's assembly waits for the bit to name one, then for its load.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DecodeMatchedNode(ushort* coder, ref nuint node, ref nuint match, ref ulong p, ref ulong range, ref ulong code, ref byte* inp)
    {
        Normalize(ref range, ref code, ref inp);
        ulong bound = (range >> BitModelTotalBits) * p;
        ulong rest = code - bound;
        long zero = (long)rest >> 63;
        ushort updated = Updated(p, zero);

        // 0x100 where the bit would agree with the byte at rep0, for a zero and for a one.
        nuint agrees0 = node & 0x100;
        nuint agrees1 = (node >> 1) & 0x100;
        nuint child = 2 * (nuint)(byte)node;
        match += match;
        nuint node0 = child + agrees0 + (match & agrees0);
        nuint node1 = child + 1 + agrees1 + (match & agrees1);
        Bounds.Index((nint)node, LiteralCoderSize);
        Bounds.Index((nint)node0, LiteralCoderSize);
        Bounds.Index((nint)node1, LiteralCoderSize);
        range -= bound;
        range = code < bound ? bound : range;
        ulong p0 = coder[node0];
        ulong p1 = coder[node1];
        p = code < bound ? p0 : p1;
        coder[node] = updated;
        code = code < bound ? code : rest;
        node = node1 + ((node0 - node1) & (nuint)zero);
    }

    /// <summary>A tree of 8 bits, most significant first: the byte in the result's low 8 bits.</summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static uint DecodeByte(ushort* tree, ref SymbolState s)
    {
        ulong range = s.Range;
        ulong code = s.Code;
        byte* inp = s.Input;
        nuint node = 1;
        ulong p = tree[1];
        DecodeNode(tree, ref node, ref p, ref range, ref code, ref inp);
        DecodeNode(tree, ref node, ref p, ref range, ref code, ref inp);
        DecodeNode(tree, ref node, ref p, ref range, ref code, ref inp);
        DecodeNode(tree, ref node, ref p, ref range, ref code, ref inp);
        DecodeNode(tree, ref node, ref p, ref range, ref code, ref inp);
        DecodeNode(tree, ref node, ref p, ref range, ref code, ref inp);
        DecodeNode(tree, ref node, ref p, ref range, ref code, ref inp);
        DecodeLastNode(tree + node, ref node, p, ref range, ref code, ref inp);
        s.Range = range;
        s.Code = code;
        s.Input = inp;
        return (uint)node;
    }

    /// <summary>A literal after a match, <paramref name="matchByte"/> the byte at rep0: the byte in the result's low 8 bits.</summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static uint DecodeMatchedByte(ushort* coder, uint matchByte, ref SymbolState s)
    {
        ulong range = s.Range;
        ulong code = s.Code;
        byte* inp = s.Input;
        nuint match = (nuint)matchByte << 1;
        nuint node = 0x101 + (match & 0x100);
        ulong p = coder[node];
        DecodeMatchedNode(coder, ref node, ref match, ref p, ref range, ref code, ref inp);
        DecodeMatchedNode(coder, ref node, ref match, ref p, ref range, ref code, ref inp);
        DecodeMatchedNode(coder, ref node, ref match, ref p, ref range, ref code, ref inp);
        DecodeMatchedNode(coder, ref node, ref match, ref p, ref range, ref code, ref inp);
        DecodeMatchedNode(coder, ref node, ref match, ref p, ref range, ref code, ref inp);
        DecodeMatchedNode(coder, ref node, ref match, ref p, ref range, ref code, ref inp);
        DecodeMatchedNode(coder, ref node, ref match, ref p, ref range, ref code, ref inp);
        nuint symbol = (byte)node;
        DecodeLastNode(coder + node, ref symbol, p, ref range, ref code, ref inp);
        s.Range = range;
        s.Code = code;
        s.Input = inp;
        return (uint)symbol;
    }

    /// <summary>A match's length, 2 to 273, from a length coder: <c>len_decode_fast</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint DecodeLength(ushort* coder, uint posState, ref SymbolState s, ref ulong range, ref ulong code, ref byte* inp)
    {
        ushort* tree = coder + LenLow + (posState << 3);
        uint first = MatchLenMin;
        if (DecodeBit(coder + LenChoice, ref range, ref code, ref inp) != 0)
        {
            tree += LenMid - LenLow;
            first = MatchLenMin + 8;
            if (DecodeBit(coder + LenChoice2, ref range, ref code, ref inp) != 0)
            {
                s.Range = range;
                s.Code = code;
                s.Input = inp;
                uint high = (byte)DecodeByte(coder + LenHigh, ref s);
                range = s.Range;
                code = s.Code;
                inp = s.Input;
                return MatchLenMin + 16 + high;
            }
        }

        nuint node = 1;
        ulong p = tree[1];
        DecodeNode(tree, ref node, ref p, ref range, ref code, ref inp);
        DecodeNode(tree, ref node, ref p, ref range, ref code, ref inp);
        DecodeLastNode(tree + node, ref node, p, ref range, ref code, ref inp);
        return first + (uint)node - 8;
    }

    /// <summary>A repeated match's length.</summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static uint DecodeRepeatLength(ushort* coder, uint posState, ref SymbolState s)
    {
        ulong range = s.Range;
        ulong code = s.Code;
        byte* inp = s.Input;
        uint length = DecodeLength(coder, posState, ref s, ref range, ref code, ref inp);
        s.Range = range;
        s.Code = code;
        s.Input = inp;
        return length;
    }

    /// <summary>A match's length, times 256, and its distance's slot, a tree of 6 bits that the length picks.</summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static uint DecodeLengthAndSlot(ushort* probs, uint posState, ref SymbolState s)
    {
        ulong range = s.Range;
        ulong code = s.Code;
        byte* inp = s.Input;
        uint length = DecodeLength(probs + MatchLen, posState, ref s, ref range, ref code, ref inp);
        ushort* tree = probs + DistSlot + (Math.Min(length - MatchLenMin, DistStates - 1) << 6);
        nuint node = 1;
        ulong p = tree[1];
        DecodeNode(tree, ref node, ref p, ref range, ref code, ref inp);
        DecodeNode(tree, ref node, ref p, ref range, ref code, ref inp);
        DecodeNode(tree, ref node, ref p, ref range, ref code, ref inp);
        DecodeNode(tree, ref node, ref p, ref range, ref code, ref inp);
        DecodeNode(tree, ref node, ref p, ref range, ref code, ref inp);
        DecodeLastNode(tree + node, ref node, p, ref range, ref code, ref inp);
        s.Range = range;
        s.Code = code;
        s.Input = inp;
        return (length << 8) + (uint)node - 64;
    }

    /// <summary>
    /// The low bits of a distance from 4 to 127, all of them past its slot: a tree of 1 to 5 bits, least
    /// significant first.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static uint DecodeNear(ushort* tree, int bits, ref SymbolState s)
    {
        ulong range = s.Range;
        ulong code = s.Code;
        byte* inp = s.Input;
        nuint node = 1;
        ulong p = tree[1];

        // A last bit reads the children it has not: the probabilities that follow the tree's, discarded.
        DecodeNode(tree, ref node, ref p, ref range, ref code, ref inp);
        if (bits > 1)
        {
            DecodeNode(tree, ref node, ref p, ref range, ref code, ref inp);
            if (bits > 2)
            {
                DecodeNode(tree, ref node, ref p, ref range, ref code, ref inp);
                if (bits > 3)
                {
                    DecodeNode(tree, ref node, ref p, ref range, ref code, ref inp);
                    if (bits > 4)
                    {
                        DecodeLastNode(tree + node, ref node, p, ref range, ref code, ref inp);
                    }
                }
            }
        }

        s.Range = range;
        s.Code = code;
        s.Input = inp;
        return ReversedBits[(int)((uint)node << (5 - bits)) & 31];
    }

    /// <summary>The 5 bits of an index, the first of them last.</summary>
    private static ReadOnlySpan<byte> ReversedBits =>
        [0, 16, 8, 24, 4, 20, 12, 28, 2, 18, 10, 26, 6, 22, 14, 30, 1, 17, 9, 25, 5, 21, 13, 29, 3, 19, 11, 27, 7, 23, 15, 31];

    /// <summary>
    /// The low bits of a distance from 128, past its slot: <paramref name="direct"/> bits, 2 to 26, without
    /// probabilities, then 4 of a tree, least significant first.
    /// </summary>
    /// <remarks>
    /// A bit without a probability halves the range, rounded down, and compares the code with it. Once the
    /// range is normalized its low 8 bits are zero, and stay so from one normalization to the next: nothing
    /// is rounded any more, and the bits that remain are the quotient of the code, the input's next bytes
    /// after it, by what the range becomes. One division reads them, in place of a loop of up to 26 turns
    /// whose end and whose normalizations no branch predictor sees coming.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static uint DecodeFar(ushort* align, int direct, ref SymbolState s)
    {
        ulong range = s.Range;
        ulong code = s.Code;
        byte* inp = s.Input;
        ulong high = 0;
        while (true)
        {
            if (range < TopValue)
            {
                Normalize(ref range, ref code, ref inp);

                // The code is below the range but in a corrupt chunk, whose bits then take the loop's way.
                if (code < range)
                {
                    // The range is normalized again before each bit that finds it low: `bytes` times. The four
                    // bytes read lie within what a symbol may read, InputRequired: at most 15 are read before
                    // them, for 18 bits of at most 6.05 bits of input each and 8 halvings.
                    Bounds.Before(inp, sizeof(uint), s.InputEnd);
                    int bytes = (direct + BitOperations.LeadingZeroCount((uint)range) - 1) >> 3;
                    ulong next = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<uint>(inp));
                    ulong value = (code << (8 * bytes)) | (next >> (32 - (8 * bytes)));
                    ulong unit = (range << (8 * bytes)) >> direct;
                    ulong quotient = value / unit;
                    high = (high << direct) + quotient;
                    code = value - (quotient * unit);
                    range = unit;
                    inp += bytes;
                    break;
                }
            }

            range >>= 1;
            ulong rest = code - range;
            long zero = (long)rest >> 63;
            code = rest + (range & (ulong)zero);
            high = (high << 1) + (ulong)(zero + 1);
            if (--direct == 0)
            {
                break;
            }
        }

        nuint node = 1;
        ulong p = align[1];
        DecodeNode(align, ref node, ref p, ref range, ref code, ref inp);
        DecodeNode(align, ref node, ref p, ref range, ref code, ref inp);
        DecodeNode(align, ref node, ref p, ref range, ref code, ref inp);
        DecodeLastNode(align + node, ref node, p, ref range, ref code, ref inp);
        s.Range = range;
        s.Code = code;
        s.Input = inp;
        return ((uint)high << AlignBits) + ReversedBits[(int)((uint)node << 1) & 31];
    }
}
