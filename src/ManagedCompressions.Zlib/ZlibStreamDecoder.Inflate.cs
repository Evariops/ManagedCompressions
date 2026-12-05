using System;
using System.Buffers.Binary;
using ManagedCompressions.Zlib.Internal;
using static ManagedCompressions.Zlib.Internal.DecodeTables;

namespace ManagedCompressions.Zlib;

/// <summary>
/// zlib-ng 2.2.5's <c>inflate()</c>, state for state: each state takes the bits it needs, one byte at a
/// time and only when it needs them, and when the input or the output runs out it returns, to resume
/// in the same state at the next call.
/// </summary>
/// <remarks>
/// While the input has <see cref="ZlibDecompressor.FastInputMargin"/> bytes and the output
/// <see cref="ZlibDecompressor.FastOutputMargin"/>, the one-shot decoder's fast loop decodes, with the
/// window as its history, where zlib-ng calls <c>inflate_fast</c>; as <c>inflate_fast</c> does, it gives
/// the whole bytes left in its buffer back to the input, so that the input taken is the same.
/// </remarks>
public sealed unsafe partial class ZlibStreamDecoder
{
    private const int Ok = 0;
    private const int StreamEnd = 1;
    private const int NeedDict = 2;
    private const int DataError = -3;
    private const int BufError = -5;

    private int Inflate(byte* src, int srcLength, byte* dst, int dstLength, out int consumed, out int written)
    {
        byte* next = src;
        byte* inEnd = src + srcLength;
        byte* put = dst;
        byte* outEnd = dst + dstLength;

        // The output the check and the total have yet to take in.
        byte* counted = dst;
        ulong hold = _hold;
        int bits = _bits;
        int ret = Ok;
        uint* lit = _fixed ? ZlibDecompressor.Pointer(FixedLiterals) : ZlibDecompressor.Pointer(_literals);
        uint* dist = _fixed ? ZlibDecompressor.Pointer(FixedDistances) : ZlibDecompressor.Pointer(_distances);
        byte* lengths = ZlibDecompressor.Pointer(_lengths);
        uint entry;
        int codeLength;
        uint copy;
        for (;;)
        {
            switch (_mode)
            {
                case Mode.Head:
                    if (_wrap == 0)
                    {
                        _mode = Mode.Type;
                        break;
                    }

                    if (!Need(ref hold, ref bits, ref next, inEnd, 16))
                    {
                        goto Leave;
                    }

                    if ((_wrap & 2) != 0 && hold == 0x8B1F)
                    {
                        _check = Crc(0, hold, 2);
                        hold = 0;
                        bits = 0;
                        _mode = Mode.Flags;
                        break;
                    }

                    if ((_wrap & 1) == 0 || ((((uint)hold & 0xFF) << 8) + (uint)(hold >> 8)) % 31 != 0)
                    {
                        Fail(ZlibError.IncorrectHeaderCheck);
                        break;
                    }

                    if ((hold & 0xF) != 8)
                    {
                        Fail(ZlibError.UnknownCompressionMethod);
                        break;
                    }

                    hold >>= 4;
                    bits -= 4;
                    if ((hold & 0xF) + 8 > WindowBits)
                    {
                        Fail(ZlibError.InvalidWindowSize);
                        break;
                    }

                    _flags = 0;
                    _check = Adler32.Initial;
                    _mode = (hold & 0x200) != 0 ? Mode.DictionaryId : Mode.Type;
                    hold = 0;
                    bits = 0;
                    break;

                case Mode.Flags:
                    if (!Need(ref hold, ref bits, ref next, inEnd, 16))
                    {
                        goto Leave;
                    }

                    _flags = (int)hold;
                    if ((_flags & 0xFF) != 8)
                    {
                        Fail(ZlibError.UnknownCompressionMethod);
                        break;
                    }

                    if ((_flags & 0xE000) != 0)
                    {
                        Fail(ZlibError.UnknownHeaderFlags);
                        break;
                    }

                    HeaderCrc(hold, 2);
                    hold = 0;
                    bits = 0;
                    _mode = Mode.Time;
                    goto case Mode.Time;

                case Mode.Time:
                    if (!Need(ref hold, ref bits, ref next, inEnd, 32))
                    {
                        goto Leave;
                    }

                    HeaderCrc(hold, 4);
                    hold = 0;
                    bits = 0;
                    _mode = Mode.Os;
                    goto case Mode.Os;

                case Mode.Os:
                    if (!Need(ref hold, ref bits, ref next, inEnd, 16))
                    {
                        goto Leave;
                    }

                    HeaderCrc(hold, 2);
                    hold = 0;
                    bits = 0;
                    _mode = Mode.ExtraLength;
                    goto case Mode.ExtraLength;

                case Mode.ExtraLength:
                    if ((_flags & 0x400) != 0)
                    {
                        if (!Need(ref hold, ref bits, ref next, inEnd, 16))
                        {
                            goto Leave;
                        }

                        _length = (ushort)hold;
                        HeaderCrc(hold, 2);
                        hold = 0;
                        bits = 0;
                    }

                    _mode = Mode.Extra;
                    goto case Mode.Extra;

                case Mode.Extra:
                    if ((_flags & 0x400) != 0)
                    {
                        copy = (uint)Math.Min(_length, (nuint)(inEnd - next));
                        if (copy != 0)
                        {
                            HeaderCrc(next, copy);
                            next += copy;
                            _length -= copy;
                        }

                        if (_length != 0)
                        {
                            goto Leave;
                        }
                    }

                    _length = 0;
                    _mode = Mode.Name;
                    goto case Mode.Name;

                case Mode.Name:
                case Mode.Comment:
                    if ((_flags & (_mode == Mode.Name ? 0x800 : 0x1000)) != 0)
                    {
                        if (next == inEnd)
                        {
                            goto Leave;
                        }

                        // To the zero that ends the string, or to the end of the input.
                        byte* end = next;
                        byte last;
                        do
                        {
                            last = *end++;
                        }
                        while (last != 0 && end < inEnd);

                        HeaderCrc(next, (uint)(end - next));
                        next = end;
                        if (last != 0)
                        {
                            goto Leave;
                        }
                    }

                    _length = 0;
                    _mode = _mode == Mode.Name ? Mode.Comment : Mode.HeaderCrc;
                    break;

                case Mode.HeaderCrc:
                    if ((_flags & 0x200) != 0)
                    {
                        if (!Need(ref hold, ref bits, ref next, inEnd, 16))
                        {
                            goto Leave;
                        }

                        if ((_wrap & 4) != 0 && hold != (_check & 0xFFFF))
                        {
                            Fail(ZlibError.HeaderCrcMismatch);
                            break;
                        }

                        hold = 0;
                        bits = 0;
                    }

                    if ((_wrap & 4) != 0 && _flags != 0)
                    {
                        _check = 0;
                    }

                    _mode = Mode.Type;
                    break;

                case Mode.DictionaryId:
                    if (!Need(ref hold, ref bits, ref next, inEnd, 32))
                    {
                        goto Leave;
                    }

                    _check = BinaryPrimitives.ReverseEndianness((uint)hold);
                    hold = 0;
                    bits = 0;
                    _mode = Mode.Dictionary;
                    goto case Mode.Dictionary;

                case Mode.Dictionary:
                    // zlib-ng asks for the dictionary, which the decoder does not take, at every call.
                    LastError = ZlibError.NeedDictionary;
                    _hold = hold;
                    _bits = bits;
                    consumed = (int)(next - src);
                    written = (int)(put - dst);
                    return NeedDict;

                case Mode.Type:
                    if (_last)
                    {
                        hold >>= bits & 7;
                        bits -= bits & 7;
                        _mode = Mode.Check;
                        break;
                    }

                    if (!Need(ref hold, ref bits, ref next, inEnd, 3))
                    {
                        goto Leave;
                    }

                    _last = (hold & 1) != 0;
                    hold >>= 1;
                    bits -= 1;
                    switch (hold & 3)
                    {
                        case 0:
                            _mode = Mode.Stored;
                            break;
                        case 1:
                            _fixed = true;
                            lit = ZlibDecompressor.Pointer(FixedLiterals);
                            dist = ZlibDecompressor.Pointer(FixedDistances);
                            _mode = Mode.Length;
                            break;
                        case 2:
                            _mode = Mode.Table;
                            break;
                        default:
                            Fail(ZlibError.InvalidBlockType);
                            break;
                    }

                    hold >>= 2;
                    bits -= 2;
                    break;

                case Mode.Stored:
                    hold >>= bits & 7;
                    bits -= bits & 7;
                    if (!Need(ref hold, ref bits, ref next, inEnd, 32))
                    {
                        goto Leave;
                    }

                    if ((hold & 0xFFFF) != ((hold >> 16) ^ 0xFFFF))
                    {
                        Fail(ZlibError.InvalidStoredBlockLengths);
                        break;
                    }

                    _length = (uint)hold & 0xFFFF;
                    hold = 0;
                    bits = 0;
                    _mode = Mode.Copy;
                    goto case Mode.Copy;

                case Mode.Copy:
                    copy = _length;
                    if (copy != 0)
                    {
                        copy = (uint)Math.Min(copy, Math.Min((nuint)(inEnd - next), (nuint)(outEnd - put)));
                        if (copy == 0)
                        {
                            goto Leave;
                        }

                        Buffer.MemoryCopy(next, put, copy, copy);
                        next += copy;
                        put += copy;
                        _length -= copy;
                        break;
                    }

                    _mode = Mode.Type;
                    break;

                case Mode.Table:
                    if (!Need(ref hold, ref bits, ref next, inEnd, 14))
                    {
                        goto Leave;
                    }

                    _literalCount = (int)(hold & 0x1F) + 257;
                    _distanceCount = (int)((hold >> 5) & 0x1F) + 1;
                    _codeCount = (int)((hold >> 10) & 0xF) + 4;
                    hold >>= 14;
                    bits -= 14;
                    if (_literalCount > 286 || _distanceCount > 30)
                    {
                        Fail(ZlibError.TooManyLengthOrDistanceSymbols);
                        break;
                    }

                    _have = 0;
                    _mode = Mode.LengthLengths;
                    goto case Mode.LengthLengths;

                case Mode.LengthLengths:
                {
                    ReadOnlySpan<byte> order = CodeLengthOrder;
                    while (_have < _codeCount)
                    {
                        if (!Need(ref hold, ref bits, ref next, inEnd, 3))
                        {
                            goto Leave;
                        }

                        lengths[order[_have++]] = (byte)(hold & 7);
                        hold >>= 3;
                        bits -= 3;
                    }

                    while (_have < 19)
                    {
                        lengths[order[_have++]] = 0;
                    }

                    if (!Build(lengths, 19, Kind.CodeLengths, ZlibDecompressor.Pointer(_codeLengths)))
                    {
                        Fail(ZlibError.InvalidCodeLengthsSet);
                        break;
                    }

                    _have = 0;
                    _mode = Mode.CodeLengths;
                    goto case Mode.CodeLengths;
                }

                case Mode.CodeLengths:
                {
                    uint* codes = ZlibDecompressor.Pointer(_codeLengths);
                    int total = _literalCount + _distanceCount;
                    while (_have < total)
                    {
                        for (;;)
                        {
                            entry = codes[hold & ((1u << CodeLengthBits) - 1)];
                            if ((int)(entry & 0xFF) <= bits)
                            {
                                break;
                            }

                            if (next == inEnd)
                            {
                                goto Leave;
                            }

                            hold |= (ulong)*next++ << bits;
                            bits += 8;
                        }

                        codeLength = (int)(entry & 0xFF);
                        uint value = entry >> 16;
                        if (value < 16)
                        {
                            hold >>= codeLength;
                            bits -= codeLength;
                            lengths[_have++] = (byte)value;
                            continue;
                        }

                        int extra = value == 16 ? 2 : value == 17 ? 3 : 7;
                        if (!Need(ref hold, ref bits, ref next, inEnd, codeLength + extra))
                        {
                            goto Leave;
                        }

                        hold >>= codeLength;
                        bits -= codeLength;
                        byte repeated = 0;
                        if (value == 16)
                        {
                            if (_have == 0)
                            {
                                Fail(ZlibError.InvalidBitLengthRepeat);
                                goto CodeLengthsDone;
                            }

                            repeated = lengths[_have - 1];
                        }

                        int repeat = (value == 18 ? 11 : 3) + (int)ZlibDecompressor.LowBits(hold, extra);
                        hold >>= extra;
                        bits -= extra;
                        if (_have + repeat > total)
                        {
                            Fail(ZlibError.InvalidBitLengthRepeat);
                            goto CodeLengthsDone;
                        }

                        new Span<byte>(lengths + _have, repeat).Fill(repeated);
                        _have += repeat;
                    }

                    if (lengths[256] == 0)
                    {
                        Fail(ZlibError.MissingEndOfBlock);
                        break;
                    }

                    if (!Build(lengths, _literalCount, Kind.LiteralLengths, ZlibDecompressor.Pointer(_literals)))
                    {
                        Fail(ZlibError.InvalidLiteralLengthsSet);
                        break;
                    }

                    if (!Build(lengths + _literalCount, _distanceCount, Kind.Distances, ZlibDecompressor.Pointer(_distances)))
                    {
                        Fail(ZlibError.InvalidDistancesSet);
                        break;
                    }

                    _fixed = false;
                    lit = ZlibDecompressor.Pointer(_literals);
                    dist = ZlibDecompressor.Pointer(_distances);
                    _mode = Mode.Length;
                    goto case Mode.Length;

                CodeLengthsDone:
                    break;
                }

                case Mode.Length:
                    if (inEnd - next >= ZlibDecompressor.FastInputMargin && outEnd - put >= ZlibDecompressor.FastOutputMargin)
                    {
                        var history = new WindowHistory(ZlibDecompressor.Pointer(_window), WindowSize, _windowHave, _windowNext);
                        int result = ZlibDecompressor.FastLoop(lit, dist, ref hold, ref bits, ref next, inEnd, dst, ref put, outEnd, history);

                        // As inflate_fast: the whole bytes left in the buffer go back to the input, and the bits
                        // above the ones kept are cleared.
                        next -= bits >> 3;
                        bits &= 7;
                        hold &= (1UL << bits) - 1;
                        if (result == ZlibDecompressor.BlockEnded)
                        {
                            _mode = Mode.Type;
                            break;
                        }

                        if (result != ZlibDecompressor.MarginReached)
                        {
                            Fail((ZlibError)result);
                            break;
                        }
                    }

                    if (!ZlibDecompressor.Decode(lit, LiteralBits, ref hold, ref bits, ref next, inEnd, out entry))
                    {
                        goto Leave;
                    }

                    codeLength = (int)((entry >> 8) & 0xF);
                    hold >>= codeLength;
                    bits -= codeLength;
                    if ((int)entry < 0)
                    {
                        _length = (entry >> 16) & 0xFF;
                        _mode = Mode.Literal;
                        break;
                    }

                    if ((entry & ExceptionalFlag) != 0)
                    {
                        if ((entry & EndOfBlockFlag) != 0)
                        {
                            _mode = Mode.Type;
                        }
                        else
                        {
                            Fail(ZlibError.InvalidLiteralLengthCode);
                        }

                        break;
                    }

                    _length = entry >> 16;
                    _extra = (byte)entry - codeLength;
                    _mode = Mode.LengthExtra;
                    goto case Mode.LengthExtra;

                case Mode.LengthExtra:
                    if (_extra != 0)
                    {
                        if (!Need(ref hold, ref bits, ref next, inEnd, _extra))
                        {
                            goto Leave;
                        }

                        _length += (uint)ZlibDecompressor.LowBits(hold, _extra);
                        hold >>= _extra;
                        bits -= _extra;
                    }

                    _mode = Mode.Distance;
                    goto case Mode.Distance;

                case Mode.Distance:
                    if (!ZlibDecompressor.Decode(dist, DistanceBits, ref hold, ref bits, ref next, inEnd, out entry))
                    {
                        goto Leave;
                    }

                    codeLength = (int)((entry >> 8) & 0xF);
                    hold >>= codeLength;
                    bits -= codeLength;
                    if ((entry & ExceptionalFlag) != 0)
                    {
                        Fail(ZlibError.InvalidDistanceCode);
                        break;
                    }

                    _offset = entry >> 16;
                    _extra = (byte)entry - codeLength;
                    _mode = Mode.DistanceExtra;
                    goto case Mode.DistanceExtra;

                case Mode.DistanceExtra:
                    if (_extra != 0)
                    {
                        if (!Need(ref hold, ref bits, ref next, inEnd, _extra))
                        {
                            goto Leave;
                        }

                        _offset += (uint)ZlibDecompressor.LowBits(hold, _extra);
                        hold >>= _extra;
                        bits -= _extra;
                    }

                    _mode = Mode.Match;
                    goto case Mode.Match;

                case Mode.Match:
                {
                    if (put == outEnd)
                    {
                        goto Leave;
                    }

                    nuint left = (nuint)(outEnd - put);
                    nuint produced = (nuint)(put - dst);
                    if (_offset > produced)
                    {
                        // From the window: up to the end of its stretch, the rest at the next pass.
                        copy = (uint)(_offset - produced);
                        if (copy > _windowHave)
                        {
                            Fail(ZlibError.InvalidDistanceTooFarBack);
                            break;
                        }

                        byte* from;
                        if (copy > _windowNext)
                        {
                            copy -= _windowNext;
                            from = ZlibDecompressor.Pointer(_window) + (WindowSize - copy);
                        }
                        else
                        {
                            from = ZlibDecompressor.Pointer(_window) + (_windowNext - copy);
                        }

                        copy = (uint)Math.Min(Math.Min(copy, _length), left);
                        Buffer.MemoryCopy(from, put, copy, copy);
                        put += copy;
                    }
                    else
                    {
                        copy = (uint)Math.Min(_length, left);
                        byte* from = put - _offset;
                        for (uint i = 0; i < copy; i++)
                        {
                            put[i] = from[i];
                        }

                        put += copy;
                    }

                    _length -= copy;
                    if (_length == 0)
                    {
                        _mode = Mode.Length;
                    }

                    break;
                }

                case Mode.Literal:
                    if (put == outEnd)
                    {
                        goto Leave;
                    }

                    *put++ = (byte)_length;
                    _mode = Mode.Length;
                    break;

                case Mode.Check:
                    if (_wrap != 0)
                    {
                        if (!Need(ref hold, ref bits, ref next, inEnd, 32))
                        {
                            goto Leave;
                        }

                        Count(counted, put);
                        counted = put;
                        uint stored = _flags != 0 ? (uint)hold : BinaryPrimitives.ReverseEndianness((uint)hold);
                        if ((_wrap & 4) != 0 && stored != _check)
                        {
                            Fail(ZlibError.IncorrectDataCheck);
                            break;
                        }

                        hold = 0;
                        bits = 0;
                    }

                    _mode = Mode.TrailerLength;
                    goto case Mode.TrailerLength;

                case Mode.TrailerLength:
                    if (_wrap != 0 && _flags != 0)
                    {
                        if (!Need(ref hold, ref bits, ref next, inEnd, 32))
                        {
                            goto Leave;
                        }

                        Count(counted, put);
                        counted = put;
                        if ((_wrap & 4) != 0 && (uint)hold != _total)
                        {
                            Fail(ZlibError.IncorrectLengthCheck);
                            break;
                        }

                        hold = 0;
                        bits = 0;
                    }

                    _mode = Mode.Done;
                    goto case Mode.Done;

                case Mode.Done:
                    ret = StreamEnd;
                    goto Leave;

                default:
                    LastError = _error;
                    ret = DataError;
                    goto Leave;
            }
        }

    Leave:
        // zlib-ng's updatewindow: the output kept for the next calls' matches, once there is any.
        if (_windowUsed != 0 || (put != dst && _mode < Mode.Bad))
        {
            UpdateWindow(put, (uint)(put - dst));
        }

        Count(counted, put);
        _hold = hold;
        _bits = bits;
        consumed = (int)(next - src);
        written = (int)(put - dst);
        if (ret >= Ok)
        {
            LastError = ZlibError.None;
        }

        if (ret == Ok && consumed == 0 && written == 0)
        {
            ret = BufError;
        }

        return ret;
    }

    /// <summary>Pulls bytes until the buffer holds <paramref name="needed"/> bits: false when the input ends first, as zlib-ng's <c>NEEDBITS</c>.</summary>
    private static bool Need(ref ulong hold, ref int bits, ref byte* next, byte* end, int needed) =>
        ZlibDecompressor.Need(ref hold, ref bits, ref next, end, needed);

    /// <summary>zlib-ng's <c>SET_BAD</c>: the stream is refused, now and at every later call.</summary>
    private void Fail(ZlibError error)
    {
        _error = error;
        _mode = Mode.Bad;
    }

    /// <summary>The output from <paramref name="from"/> to <paramref name="to"/> taken into the total and, with the checks, the check.</summary>
    private void Count(byte* from, byte* to)
    {
        nint length = (nint)(to - from);
        if (length == 0)
        {
            return;
        }

        _total += (uint)length;
        if ((_wrap & 4) != 0)
        {
            _check = _flags != 0 ? Crc32.Update(_check, from, length) : Adler32.Update(_check, from, length);
        }
    }

    /// <summary>zlib-ng's <c>CRC2</c> and <c>CRC4</c> of a gzip header's fields, when the header has a CRC-16.</summary>
    private void HeaderCrc(ulong hold, int bytes)
    {
        if ((_flags & 0x200) != 0 && (_wrap & 4) != 0)
        {
            _check = Crc(_check, hold, bytes);
        }
    }

    private void HeaderCrc(byte* data, uint length)
    {
        if ((_flags & 0x200) != 0 && (_wrap & 4) != 0)
        {
            _check = Crc32.Update(_check, data, (nint)length);
        }
    }

    private static uint Crc(uint crc, ulong hold, int bytes)
    {
        ulong word = hold;
        return Crc32.Update(crc, (byte*)&word, bytes);
    }

    /// <summary>
    /// zlib-ng's <c>updatewindow</c>: the last <paramref name="length"/> bytes of output before
    /// <paramref name="end"/> into the circular window, of which the last 32 KiB stay.
    /// </summary>
    private void UpdateWindow(byte* end, uint length)
    {
        byte* window = ZlibDecompressor.Pointer(_window);
        _windowUsed = WindowSize;
        if (length >= WindowSize)
        {
            Buffer.MemoryCopy(end - WindowSize, window, WindowSize, WindowSize);
            _windowNext = 0;
            _windowHave = WindowSize;
            return;
        }

        uint first = Math.Min(WindowSize - _windowNext, length);
        Buffer.MemoryCopy(end - length, window + _windowNext, first, first);
        length -= first;
        if (length != 0)
        {
            Buffer.MemoryCopy(end - length, window, length, length);
            _windowNext = length;
            _windowHave = WindowSize;
        }
        else
        {
            _windowNext += first;
            if (_windowNext == WindowSize)
            {
                _windowNext = 0;
            }

            if (_windowHave < WindowSize)
            {
                _windowHave += first;
            }
        }
    }
}
