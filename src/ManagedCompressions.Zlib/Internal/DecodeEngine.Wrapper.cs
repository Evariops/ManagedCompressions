using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>The zlib and gzip wrappers: their headers and their trailers, read a byte at a time as they arrive.</summary>
internal sealed unsafe partial class DecodeEngine
{
    private const int GzipHeaderCrc = 0x02;
    private const int GzipExtra = 0x04;
    private const int GzipName = 0x08;
    private const int GzipComment = 0x10;
    private const int GzipReserved = 0xE0;

    /// <summary>
    /// The zlib header: CMF and FLG, checked in that order: the check bits, the method, the window. A
    /// preset dictionary is refused once its identifier has arrived, as zlib-ng asks for it then.
    /// </summary>
    private ZlibError ReadZlibHeader(ref Cursor c)
    {
        if (!Field(ref c, 2))
        {
            return ZlibError.Truncated;
        }

        uint cmf = (uint)_fieldBytes & 0xFF;
        uint flg = (uint)(_fieldBytes >> 8) & 0xFF;
        if (((cmf << 8) | flg) % 31 != 0)
        {
            return ZlibError.IncorrectHeaderCheck;
        }

        if ((cmf & 0xF) != 8)
        {
            return ZlibError.UnknownCompressionMethod;
        }

        if ((cmf >> 4) > 7)
        {
            return ZlibError.InvalidWindowSize;
        }

        if ((flg & 0x20) != 0)
        {
            return Field(ref c, 6) ? ZlibError.NeedDictionary : ZlibError.Truncated;
        }

        _fieldBytes = 0;
        _fieldHave = 0;
        return ZlibError.None;
    }

    /// <summary>
    /// The gzip header: ID1 ID2 CM FLG, checked once the four have arrived, MTIME XFL OS, then the fields
    /// FLG announces, skipped, and the header's CRC-16, checked.
    /// </summary>
    private ZlibError ReadGzipHeader(ref Cursor c)
    {
        for (;;)
        {
            switch (_phase)
            {
                case Phase.GzipHeader:
                    if (_fieldHave < 4)
                    {
                        // The magic is checked as soon as it has arrived; the method and the flags together.
                        bool four = Field(ref c, 4);
                        if (_fieldHave >= 2 && (_fieldBytes & 0xFFFF) != 0x8B1F)
                        {
                            return ZlibError.IncorrectHeaderCheck;
                        }

                        if (!four)
                        {
                            return ZlibError.Truncated;
                        }

                        if (((_fieldBytes >> 16) & 0xFF) != 8)
                        {
                            return ZlibError.UnknownCompressionMethod;
                        }

                        _gzipFlags = (int)(_fieldBytes >> 24) & 0xFF;
                        if ((_gzipFlags & GzipReserved) != 0)
                        {
                            return ZlibError.UnknownHeaderFlags;
                        }

                        if ((_gzipFlags & GzipHeaderCrc) != 0)
                        {
                            // The four bytes, the first lowest: in memory order on a little-endian processor.
                            uint first = (uint)_fieldBytes;
                            _headerCrc = Crc32.Update(Crc32.Initial, MemoryMarshal.AsBytes(new ReadOnlySpan<uint>(in first)));
                        }
                    }

                    // MTIME, XFL and OS, which nothing checks.
                    if (!SkipHeader(ref c, 10 - _fieldHave, out int skipped))
                    {
                        _fieldHave += skipped;
                        return ZlibError.Truncated;
                    }

                    _fieldBytes = 0;
                    _fieldHave = 0;
                    _phase = Phase.GzipExtraLength;
                    break;

                case Phase.GzipExtraLength:
                    if ((_gzipFlags & GzipExtra) == 0)
                    {
                        _phase = Phase.GzipName;
                        break;
                    }

                    byte* start = c.In;
                    bool complete = Field(ref c, 2);
                    HeaderBytes(start, c.In);
                    if (!complete)
                    {
                        return ZlibError.Truncated;
                    }

                    _extraLeft = (int)(_fieldBytes & 0xFFFF);
                    _fieldBytes = 0;
                    _fieldHave = 0;
                    _phase = Phase.GzipExtra;
                    break;

                case Phase.GzipExtra:
                    if (!SkipHeader(ref c, _extraLeft, out int extra))
                    {
                        _extraLeft -= extra;
                        return ZlibError.Truncated;
                    }

                    _extraLeft = 0;
                    _phase = Phase.GzipName;
                    break;

                case Phase.GzipName:
                    if ((_gzipFlags & GzipName) != 0 && !SkipString(ref c))
                    {
                        return ZlibError.Truncated;
                    }

                    _phase = Phase.GzipComment;
                    break;

                case Phase.GzipComment:
                    if ((_gzipFlags & GzipComment) != 0 && !SkipString(ref c))
                    {
                        return ZlibError.Truncated;
                    }

                    _phase = Phase.GzipHeaderCrc;
                    break;

                case Phase.GzipHeaderCrc:
                    if ((_gzipFlags & GzipHeaderCrc) != 0)
                    {
                        if (!Field(ref c, 2))
                        {
                            return ZlibError.Truncated;
                        }

                        if ((_fieldBytes & 0xFFFF) != (_headerCrc & 0xFFFF))
                        {
                            return ZlibError.HeaderCrcMismatch;
                        }

                        _fieldBytes = 0;
                        _fieldHave = 0;
                    }

                    return ZlibError.None;

                default:
                    return ZlibError.None;
            }
        }
    }

    /// <summary>
    /// The trailer: zlib's Adler-32, big-endian; gzip's CRC-32, then the content's size modulo 2^32,
    /// little-endian, each checked as soon as it has arrived.
    /// </summary>
    private ZlibError ReadTrailer(ref Cursor c)
    {
        Account(ref c);
        if (Format == ZlibFormat.Zlib)
        {
            if (!Field(ref c, 4))
            {
                return ZlibError.Truncated;
            }

            return BinaryPrimitives.ReverseEndianness((uint)_fieldBytes) == _check ? ZlibError.None : ZlibError.IncorrectDataCheck;
        }

        bool complete = Field(ref c, 8);
        if (_fieldHave >= 4 && (uint)_fieldBytes != _check)
        {
            return ZlibError.IncorrectDataCheck;
        }

        if (!complete)
        {
            return ZlibError.Truncated;
        }

        return (uint)(_fieldBytes >> 32) == _size ? ZlibError.None : ZlibError.IncorrectLengthCheck;
    }

    /// <summary>
    /// Gathers the next bytes of a field until <see cref="_fieldBytes"/> holds <paramref name="length"/>
    /// of them, 8 at most, the first lowest: false when the source ends first, all of it taken.
    /// </summary>
    private bool Field(ref Cursor c, int length)
    {
        while (_fieldHave < length)
        {
            if (c.In == c.InEnd)
            {
                return false;
            }

            _fieldBytes |= (ulong)*c.In++ << (8 * _fieldHave);
            _fieldHave++;
        }

        return true;
    }

    /// <summary>Skips up to <paramref name="length"/> bytes of the header: false, with how many, when the source ends first.</summary>
    private bool SkipHeader(ref Cursor c, int length, out int skipped)
    {
        skipped = (int)Math.Min(length, c.InEnd - c.In);
        HeaderBytes(c.In, c.In + skipped);
        c.In += skipped;
        return skipped == length;
    }

    /// <summary>Skips a zero-terminated string, its zero included: false when the source ends first, all of it taken.</summary>
    private bool SkipString(ref Cursor c)
    {
        var rest = new ReadOnlySpan<byte>(c.In, (int)(c.InEnd - c.In));
        int zero = rest.IndexOf((byte)0);
        byte* end = zero < 0 ? c.InEnd : c.In + zero + 1;
        HeaderBytes(c.In, end);
        c.In = end;
        return zero >= 0;
    }

    /// <summary>Adds header bytes past the first four to the header's CRC, when it has one.</summary>
    private void HeaderBytes(byte* start, byte* end)
    {
        if ((_gzipFlags & GzipHeaderCrc) != 0 && end > start)
        {
            _headerCrc = Crc32.Update(_headerCrc, new ReadOnlySpan<byte>(start, (int)(end - start)));
        }
    }
}
