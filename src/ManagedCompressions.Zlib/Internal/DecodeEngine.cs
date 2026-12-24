using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// A DEFLATE stream being decoded (RFC 1951), in its zlib (RFC 1950) or gzip (RFC 1952) wrapper or bare,
/// from one call to the next: the decompressors' common engine. Each call takes what the source holds
/// and writes what the destination has room for, and stops where either ends, at the end of the
/// stream, or at the first check that fails, which it reports from then on.
/// </summary>
/// <remarks>
/// <para>
/// The stream is read as a sequence of items, each taken whole or not at all: a block's header, a
/// stored block's lengths, a dynamic block's code lengths, a literal, a length with its distance. An
/// item the source ends inside is left for the next call, its bits kept, and every byte of the source
/// taken: a caller that feeds the stream in pieces never hands the same byte twice. An item that needs
/// room the destination lacks is left too, its bits kept, but the whole bytes read for it in this call
/// are handed back: so that when the stream ends, the bytes after it, which a caller keeps, were never
/// taken. The bits kept from one call to the next are therefore always fewer than the next item needs,
/// or those of the byte the last item ended in; a call that takes an item takes all of them.
/// </para>
/// <para>
/// A match that does not fit is copied as far as it does, and resumed by the next call.
/// </para>
/// <para>
/// The checks are zlib-ng's, as its <c>inflate</c> reports them, the zlib .NET ships: the tests and the
/// fuzzing compare the verdicts. Where a stream breaks several rules, the first one in the stream's
/// order is reported; a code is checked before the room it needs.
/// </para>
/// </remarks>
internal sealed unsafe partial class DecodeEngine
{
    private readonly uint[] _literalTable = Pinned<uint>(DecodeTable.LiteralTableSize);
    private readonly uint[] _distanceTable = Pinned<uint>(DecodeTable.DistanceTableSize);
    private readonly uint[] _codeLengthTable = Pinned<uint>(DecodeTable.CodeLengthTableSize);

    /// <summary>A dynamic block's code lengths: 286 literal/length codes and 30 distance codes at most.</summary>
    private readonly byte[] _lengths = Pinned<byte>(286 + 30 + RoomForARun);

    /// <summary>The masks of the bits past the root that index the dynamic tables' subtables, as <see cref="DecodeTable.Build"/> leaves them.</summary>
    private uint _literalSubtableMask;
    private uint _distanceSubtableMask;

    /// <summary>
    /// The start of a dynamic block's header the source ended inside, kept until the rest arrives: the
    /// header is read again from its start then. It holds at most 2,283 bits: 14 of counts, 57 of the
    /// code length code and 316 code lengths of 7 bits each, a repeat taking fewer bits per length.
    /// </summary>
    private readonly byte[] _stage = new byte[StageSize];

    private const int StageSize = 320;

    private Phase _phase;
    private ZlibError _error;
    private bool _lastBlock;
    private bool _fixedBlock;

    /// <summary>The bits read but not used yet, the next one lowest, and how many: 63 at most.</summary>
    private ulong _bits;
    private int _bitCount;

    /// <summary>The bytes of a stored block still to copy.</summary>
    private int _storedLeft;

    /// <summary>A match copied in part: the bytes left, and their distance.</summary>
    private int _matchLeft;
    private int _matchDistance;

    /// <summary>Whether a dynamic header is kept, which its first call found cut short.</summary>
    private bool _headerKept;

    /// <summary>The bytes of the dynamic header kept in <see cref="_stage"/>, and the bits the header started with.</summary>
    private int _staged;
    private ulong _stageBits;
    private int _stageBitCount;

    /// <summary>A zlib or gzip header's fixed part, or a trailer, as much of it as has arrived.</summary>
    private ulong _fieldBytes;
    private int _fieldHave;

    /// <summary>The gzip header's flags, the extra field's bytes still to skip, and the CRC-32 of the header so far.</summary>
    private int _gzipFlags;
    private int _extraLeft;
    private uint _headerCrc;

    /// <summary>The checksum of the content so far, and its size modulo 2^32.</summary>
    private uint _check;
    private uint _size;

    public DecodeEngine(ZlibFormat format)
    {
        Format = format;
        Reset();
    }

    public ZlibFormat Format { get; }

    /// <summary>Whether the stream has ended, its trailer checked.</summary>
    public bool Finished => _phase == Phase.Done;

    /// <summary>The memory the engine holds: its tables and its history buffer.</summary>
    public long RetainedBytes => (4L * (_literalTable.Length + _distanceTable.Length + _codeLengthTable.Length)) + _lengths.Length + _stage.Length + (_history?.Length ?? 0);

    /// <summary>Forgets the stream: the engine of a new one.</summary>
    public void Reset()
    {
        _phase = Format switch
        {
            ZlibFormat.Zlib => Phase.ZlibHeader,
            ZlibFormat.Gzip => Phase.GzipHeader,
            _ => Phase.BlockHeader,
        };
        _error = ZlibError.None;
        _lastBlock = false;
        _fixedBlock = false;
        _bits = 0;
        _bitCount = 0;
        _storedLeft = 0;
        _matchLeft = 0;
        _matchDistance = 0;
        _headerKept = false;
        _staged = 0;
        _fieldBytes = 0;
        _fieldHave = 0;
        _gzipFlags = 0;
        _extraLeft = 0;
        _headerCrc = 0;
        _check = Format == ZlibFormat.Zlib ? Adler32.Initial : Crc32.Initial;
        _size = 0;
        ResetHistory();
    }

    /// <summary>
    /// Decodes from <paramref name="source"/> into <paramref name="destination"/>: <see cref="ZlibError.None"/>
    /// once the stream has ended, <see cref="ZlibError.Truncated"/> when the source ended first (all of it
    /// taken), <see cref="ZlibError.DestinationTooSmall"/> when the destination did, or the check that
    /// failed, which every later call returns again without taking anything.
    /// </summary>
    public ZlibError Decode(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written)
    {
        if (_phase >= Phase.Done)
        {
            consumed = 0;
            written = 0;
            return _phase == Phase.Done ? ZlibError.None : _error;
        }

        ZlibError result;
        fixed (byte* src = &MemoryMarshal.GetReference(source))
        fixed (byte* dst = &MemoryMarshal.GetReference(destination))
        {
            var c = new Cursor
            {
                In = src,
                InStart = src,
                InEnd = src + source.Length,
                Out = dst,
                OutStart = dst,
                OutEnd = dst + destination.Length,
                Accounted = dst,
                Bits = _bits,
                Count = _bitCount,
            };

            result = Run(ref c);
            if (result != ZlibError.Truncated && result <= ZlibError.DestinationTooSmall)
            {
                // The whole bytes read ahead in this call go back: the item they belong to is taken again.
                GiveBack(ref c);
            }

            Account(ref c);
            AppendHistory(c.OutStart, c.Out);
            _bits = c.Bits;
            _bitCount = c.Count;
            consumed = (int)(c.In - src);
            written = (int)(c.Out - dst);
        }

        // The tables are pinned arrays the engine holds, read through pointers: it lives until here.
        GC.KeepAlive(this);
        if (result > ZlibError.DestinationTooSmall)
        {
            _phase = Phase.Failed;
            _error = result;
        }

        return result;
    }

    private ZlibError Run(ref Cursor c)
    {
        for (;;)
        {
            ZlibError result;
            switch (_phase)
            {
                case Phase.ZlibHeader:
                    result = ReadZlibHeader(ref c);
                    if (result != ZlibError.None)
                    {
                        return result;
                    }

                    _phase = Phase.BlockHeader;
                    break;

                case Phase.GzipHeader:
                case Phase.GzipExtraLength:
                case Phase.GzipExtra:
                case Phase.GzipName:
                case Phase.GzipComment:
                case Phase.GzipHeaderCrc:
                    result = ReadGzipHeader(ref c);
                    if (result != ZlibError.None)
                    {
                        return result;
                    }

                    _phase = Phase.BlockHeader;
                    break;

                case Phase.BlockHeader:
                    result = ReadBlockHeader(ref c);
                    if (result != ZlibError.None)
                    {
                        return result;
                    }

                    break;

                case Phase.StoredLengths:
                    result = ReadStoredLengths(ref c);
                    if (result != ZlibError.None)
                    {
                        return result;
                    }

                    break;

                case Phase.Stored:
                    result = CopyStored(ref c);
                    if (result != ZlibError.None)
                    {
                        return result;
                    }

                    _phase = _lastBlock ? Phase.AfterBlocks : Phase.BlockHeader;
                    break;

                case Phase.DynamicHeader:
                    result = ReadDynamicHeader(ref c);
                    if (result != ZlibError.None)
                    {
                        return result;
                    }

                    _fixedBlock = false;
                    _phase = Phase.Symbols;
                    break;

                case Phase.Symbols:
                    result = DecodeSymbols(ref c);
                    if (result != ZlibError.None)
                    {
                        return result;
                    }

                    _phase = _lastBlock ? Phase.AfterBlocks : Phase.BlockHeader;
                    break;

                case Phase.AfterBlocks:
                    // The DEFLATE data ends with the byte its last block ends in: the rest of that byte is
                    // padding, and the whole bytes read past it go back.
                    Drop(ref c, c.Count & 7);
                    GiveBack(ref c);
                    Debug.Assert(c.Count == 0, "no bytes read past the data but in this call");
                    if (Format == ZlibFormat.Deflate)
                    {
                        _phase = Phase.Done;
                        return ZlibError.None;
                    }

                    _fieldBytes = 0;
                    _fieldHave = 0;
                    _phase = Phase.Trailer;
                    break;

                case Phase.Trailer:
                    result = ReadTrailer(ref c);
                    if (result != ZlibError.None)
                    {
                        return result;
                    }

                    _phase = Phase.Done;
                    return ZlibError.None;

                default:
                    throw new UnreachableException();
            }
        }
    }

    /// <summary>
    /// The block's header: whether it is the last, and its type. The code of a block (fixed or dynamic)
    /// starts it; a stored block's lengths follow at the next byte.
    /// </summary>
    private ZlibError ReadBlockHeader(ref Cursor c)
    {
        if (!Need(ref c, 3))
        {
            return ZlibError.Truncated;
        }

        _lastBlock = (c.Bits & 1) != 0;
        uint type = (uint)(c.Bits >> 1) & 3;
        if (type == 3)
        {
            return ZlibError.InvalidBlockType;
        }

        Drop(ref c, 3);
        switch (type)
        {
            case 0:
                _phase = Phase.StoredLengths;
                break;
            case 1:
                _fixedBlock = true;
                _phase = Phase.Symbols;
                break;
            default:
                _staged = 0;
                _phase = Phase.DynamicHeader;
                break;
        }

        return ZlibError.None;
    }

    /// <summary>A stored block's LEN and NLEN, at the next byte boundary.</summary>
    private ZlibError ReadStoredLengths(ref Cursor c)
    {
        int padding = c.Count & 7;
        if (!Need(ref c, padding + 32))
        {
            return ZlibError.Truncated;
        }

        Drop(ref c, padding);
        uint length = (uint)c.Bits & 0xFFFF;
        uint complement = (uint)(c.Bits >> 16) & 0xFFFF;
        if (length != (complement ^ 0xFFFF))
        {
            return ZlibError.InvalidStoredBlockLengths;
        }

        Drop(ref c, 32);

        // The content is copied from the source: the whole bytes read ahead go back to it.
        GiveBack(ref c);
        Debug.Assert(c.Count == 0, "no bytes read ahead but in this call");
        _storedLeft = (int)length;
        _phase = Phase.Stored;
        return ZlibError.None;
    }

    /// <summary>A stored block's content, as far as the source and the destination allow.</summary>
    private ZlibError CopyStored(ref Cursor c)
    {
        nuint have = (nuint)(c.InEnd - c.In);
        nuint room = (nuint)(c.OutEnd - c.Out);
        nuint n = Math.Min((nuint)_storedLeft, Math.Min(have, room));
        Buffer.MemoryCopy(c.In, c.Out, n, n);
        c.In += n;
        c.Out += n;
        _storedLeft -= (int)n;
        if (_storedLeft == 0)
        {
            return ZlibError.None;
        }

        // zlib-ng copies what both sides allow, and reports a full destination before an ended source.
        return c.Out == c.OutEnd ? ZlibError.DestinationTooSmall : ZlibError.Truncated;
    }

    /// <summary>The checksum and size of the content written since the last account.</summary>
    private void Account(ref Cursor c)
    {
        nint length = (nint)(c.Out - c.Accounted);
        if (length == 0)
        {
            return;
        }

        if (Format == ZlibFormat.Zlib)
        {
            _check = Adler32.Update(_check, new ReadOnlySpan<byte>(c.Accounted, (int)length));
        }
        else if (Format == ZlibFormat.Gzip)
        {
            _check = Crc32.Update(_check, new ReadOnlySpan<byte>(c.Accounted, (int)length));
        }

        _size += (uint)length;
        c.Accounted = c.Out;
    }

    /// <summary>
    /// Reads whole bytes until the bit buffer holds <paramref name="needed"/> bits, 56 at most: false
    /// when the source ends first, every byte of it then read.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Need(ref Cursor c, int needed)
    {
        Debug.Assert(needed <= 56, "a buffer that can take the bits");
        while (c.Count < needed)
        {
            if (c.In == c.InEnd)
            {
                return false;
            }

            c.Bits |= (ulong)*c.In++ << c.Count;
            c.Count += 8;
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Drop(ref Cursor c, int count)
    {
        c.Bits >>= count;
        c.Count -= count;
    }

    /// <summary>
    /// Hands the whole bytes of the bit buffer back to the source, those read in this call: the bits
    /// above <see cref="Cursor.Count"/> are cleared, so that the bytes read again go where they were.
    /// </summary>
    private static void GiveBack(ref Cursor c)
    {
        nint back = Math.Min(c.Count >> 3, (nint)(c.In - c.InStart));
        c.In -= back;
        c.Count -= (int)back << 3;
        c.Bits &= (1UL << c.Count) - 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static T* Pointer<T>(T[] array)
        where T : unmanaged =>
        (T*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(array));

    /// <summary>An array on the pinned heap, so that the pointers taken to it hold for its life.</summary>
    internal static T[] Pinned<T>(int length)
        where T : unmanaged =>
        GC.AllocateUninitializedArray<T>(length, pinned: true);

    /// <summary>Where a call is: its source and destination, read and written up to <c>In</c> and <c>Out</c>, and the bit buffer.</summary>
    private struct Cursor
    {
        public byte* In;
        public byte* InStart;
        public byte* InEnd;
        public byte* Out;
        public byte* OutStart;
        public byte* OutEnd;

        /// <summary>Where the content not yet in the checksum starts.</summary>
        public byte* Accounted;
        public ulong Bits;
        public int Count;
    }

    /// <summary>Where the stream is. The order matters: <see cref="Done"/> and <see cref="Failed"/> end it.</summary>
    private enum Phase
    {
        ZlibHeader,
        GzipHeader,
        GzipExtraLength,
        GzipExtra,
        GzipName,
        GzipComment,
        GzipHeaderCrc,
        BlockHeader,
        StoredLengths,
        Stored,
        DynamicHeader,
        Symbols,
        AfterBlocks,
        Trailer,
        Done,
        Failed,
    }
}
