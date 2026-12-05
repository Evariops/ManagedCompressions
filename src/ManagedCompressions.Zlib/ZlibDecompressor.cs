using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ManagedCompressions.Internal;
using ManagedCompressions.Zlib.Internal;

namespace ManagedCompressions.Zlib;

/// <summary>
/// Decompresses raw DEFLATE (RFC 1951), zlib (RFC 1950) or gzip (RFC 1952) streams in fully managed code.
/// </summary>
/// <remarks>
/// <para>
/// An instance keeps its decode tables from one stream to the next, so that it allocates nothing once
/// created. It is not thread-safe: use one per thread.
/// </para>
/// <para>
/// <see cref="Decompress(ReadOnlySpan{byte}, Span{byte}, out int, out int)"/> decodes one whole stream
/// per call, from the start of the source into the start of the destination, which must hold all of
/// its content: none of the three formats records its size up front. When the source ends before the
/// stream does, or the destination cannot hold it, it reports so without consuming or writing anything:
/// call again with the whole stream, or with a larger destination.
/// </para>
/// <para>
/// It accepts and refuses the streams zlib-ng 2.2.5's <c>inflate</c> does, the zlib that .NET ships, and
/// reports the check that failed as <see cref="LastError"/>, the one zlib-ng reports. Like .NET's
/// decoders, it takes no preset dictionary, and a gzip stream is one member.
/// </para>
/// </remarks>
public sealed unsafe partial class ZlibDecompressor
{
    private readonly uint[] _literals = Pinned<uint>(DecodeTables.LiteralEnough);
    private readonly uint[] _distances = Pinned<uint>(DecodeTables.DistanceEnough);
    private readonly uint[] _codeLengths = Pinned<uint>(1 << DecodeTables.CodeLengthBits);

    /// <summary>The code lengths of a dynamic block: 286 literal/length codes and 30 distance codes at most.</summary>
    private readonly byte[] _lengths = Pinned<byte>(286 + 30);

    /// <summary>Creates a decoder for a format.</summary>
    /// <param name="format">The container the streams come in.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="format"/> is not a <see cref="ZlibFormat"/>.</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public ZlibDecompressor(ZlibFormat format = ZlibFormat.Zlib)
    {
        Platform.Require();
        if ((uint)format > (uint)ZlibFormat.Gzip)
        {
            throw new ArgumentOutOfRangeException(nameof(format), format, "Not a ZlibFormat.");
        }

        Format = format;
    }

    /// <summary>The container the streams come in.</summary>
    public ZlibFormat Format { get; }

    /// <summary>
    /// Why the last call refused its stream: the check that failed, where the status it returned says
    /// what to do next. <see cref="ZlibError.None"/> after a call that returned
    /// <see cref="OperationStatus.Done"/>.
    /// </summary>
    public ZlibError LastError { get; private set; }

    /// <summary>
    /// Decompresses the stream that starts <paramref name="source"/> into the start of
    /// <paramref name="destination"/>.
    /// </summary>
    /// <param name="source">A stream, possibly followed by other data, which is left alone.</param>
    /// <param name="destination">Where the stream's content is written; it must hold all of it.</param>
    /// <param name="bytesConsumed">The size of the stream, once it is decoded; otherwise 0.</param>
    /// <param name="bytesWritten">The size of the stream's content, once it is decoded; otherwise 0.</param>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> once the stream is decoded;
    /// <see cref="OperationStatus.NeedMoreData"/> when the source ends inside the stream;
    /// <see cref="OperationStatus.DestinationTooSmall"/> when the content does not fit;
    /// <see cref="OperationStatus.InvalidData"/> when the stream is not valid.
    /// </returns>
    /// <remarks>
    /// The verdicts follow zlib-ng's, for an <c>inflate</c> called once with the whole source and the
    /// whole destination: a symbol that cannot be decoded is reported before a destination that is
    /// full, and a source that ends with a destination exactly full reports the destination.
    /// </remarks>
    public OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten)
    {
        bytesConsumed = 0;
        bytesWritten = 0;
        ZlibError error;
        int consumed;
        int written;
        fixed (byte* src = &MemoryMarshal.GetReference(source))
        fixed (byte* dst = &MemoryMarshal.GetReference(destination))
        {
            error = DecodeStream(src, source.Length, dst, destination.Length, out consumed, out written);
        }

        // The tables, read through pointers, are pinned arrays only the decompressor holds: it stays
        // alive until the stream is decoded, whatever the code after uses of it.
        GC.KeepAlive(this);
        LastError = error;
        switch (error)
        {
            case ZlibError.None:
                bytesConsumed = consumed;
                bytesWritten = written;
                return OperationStatus.Done;
            case ZlibError.Truncated:
                return OperationStatus.NeedMoreData;
            case ZlibError.DestinationTooSmall:
                return OperationStatus.DestinationTooSmall;
            default:
                return OperationStatus.InvalidData;
        }
    }

    /// <summary>
    /// Decompresses <paramref name="source"/>, which must be one whole stream and nothing else, into the
    /// start of <paramref name="destination"/>, as .NET 11's <c>ZLibDecoder.TryDecompress</c> does: false
    /// when the stream is truncated, invalid, followed by other data, or does not fit.
    /// </summary>
    public bool TryDecompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
    {
        if (Decompress(source, destination, out int consumed, out bytesWritten) == OperationStatus.Done && consumed == source.Length)
        {
            return true;
        }

        bytesWritten = 0;
        return false;
    }

    /// <summary>Clears <see cref="LastError"/>; the decoder holds no other state between calls.</summary>
    public void Reset() => LastError = ZlibError.None;

    private ZlibError DecodeStream(byte* src, int sourceLength, byte* dst, int destinationLength, out int consumed, out int written)
    {
        consumed = 0;
        written = 0;
        byte* inNext = src;
        byte* inEnd = src + sourceLength;
        byte* outNext = dst;
        byte* outEnd = dst + destinationLength;

        ZlibError error = Format switch
        {
            ZlibFormat.Zlib => ReadZlibHeader(ref inNext, inEnd),
            ZlibFormat.Gzip => ReadGzipHeader(ref inNext, inEnd),
            _ => ZlibError.None,
        };

        if (error == ZlibError.None)
        {
            error = DecodeBlocks(ref inNext, inEnd, dst, ref outNext, outEnd);
        }

        if (error == ZlibError.None && Format != ZlibFormat.Deflate)
        {
            error = Format == ZlibFormat.Zlib
                ? CheckZlibTrailer(ref inNext, inEnd, dst, outNext)
                : CheckGzipTrailer(ref inNext, inEnd, dst, outNext);
        }

        if (error == ZlibError.Truncated && outNext == outEnd)
        {
            // zlib-ng stops at the end of the input; with no room left either, .NET reports the room.
            return ZlibError.DestinationTooSmall;
        }

        if (error == ZlibError.None)
        {
            consumed = (int)(inNext - src);
            written = (int)(outNext - dst);
        }

        return error;
    }

    /// <summary>The zlib header: CMF and FLG, and the dictionary identifier a preset dictionary needs.</summary>
    private static ZlibError ReadZlibHeader(ref byte* inNext, byte* inEnd)
    {
        if (inEnd - inNext < 2)
        {
            return ZlibError.Truncated;
        }

        uint cmf = inNext[0];
        uint flg = inNext[1];
        if (((cmf << 8) | flg) % 31 != 0)
        {
            return ZlibError.IncorrectHeaderCheck;
        }

        if ((cmf & 0xF) != 8)
        {
            return ZlibError.UnknownCompressionMethod;
        }

        if ((cmf >> 4) + 8 > 15)
        {
            return ZlibError.InvalidWindowSize;
        }

        inNext += 2;
        if ((flg & 0x20) != 0)
        {
            // zlib-ng reads the dictionary's Adler-32, then asks for the dictionary.
            return inEnd - inNext < 4 ? ZlibError.Truncated : ZlibError.NeedDictionary;
        }

        return ZlibError.None;
    }

    /// <summary>
    /// The gzip header: ID1 ID2 CM FLG MTIME XFL OS, then the optional fields FLG announces, checked as
    /// zlib-ng checks them (its CRC-16 included) and otherwise skipped.
    /// </summary>
    private static ZlibError ReadGzipHeader(ref byte* inNext, byte* inEnd)
    {
        byte* start = inNext;
        if (inEnd - inNext < 2)
        {
            return ZlibError.Truncated;
        }

        if (inNext[0] != 0x1F || inNext[1] != 0x8B)
        {
            return ZlibError.IncorrectHeaderCheck;
        }

        if (inEnd - inNext < 4)
        {
            return ZlibError.Truncated;
        }

        if (inNext[2] != 8)
        {
            return ZlibError.UnknownCompressionMethod;
        }

        int flags = inNext[3];
        if ((flags & 0xE0) != 0)
        {
            return ZlibError.UnknownHeaderFlags;
        }

        // MTIME (4), XFL and OS: zlib-ng reads the first four bytes, then MTIME, then XFL and OS.
        if (inEnd - inNext < 10)
        {
            return ZlibError.Truncated;
        }

        inNext += 10;
        if ((flags & 0x04) != 0)
        {
            if (inEnd - inNext < 2)
            {
                return ZlibError.Truncated;
            }

            int extraLength = inNext[0] | (inNext[1] << 8);
            inNext += 2;
            if (inEnd - inNext < extraLength)
            {
                return ZlibError.Truncated;
            }

            inNext += extraLength;
        }

        if ((flags & 0x08) != 0 && !SkipString(ref inNext, inEnd))
        {
            return ZlibError.Truncated;
        }

        if ((flags & 0x10) != 0 && !SkipString(ref inNext, inEnd))
        {
            return ZlibError.Truncated;
        }

        if ((flags & 0x02) != 0)
        {
            if (inEnd - inNext < 2)
            {
                return ZlibError.Truncated;
            }

            uint crc = Crc32.Update(Crc32.Initial, start, (nint)(inNext - start));
            if ((inNext[0] | (inNext[1] << 8)) != (crc & 0xFFFF))
            {
                return ZlibError.HeaderCrcMismatch;
            }

            inNext += 2;
        }

        return ZlibError.None;
    }

    /// <summary>Moves past a zero-terminated string: false when the input ends first.</summary>
    private static bool SkipString(ref byte* inNext, byte* inEnd)
    {
        int length = new ReadOnlySpan<byte>(inNext, (int)(inEnd - inNext)).IndexOf((byte)0);
        if (length < 0)
        {
            return false;
        }

        inNext += length + 1;
        return true;
    }

    /// <summary>The Adler-32 of the content, big-endian.</summary>
    private static ZlibError CheckZlibTrailer(ref byte* inNext, byte* inEnd, byte* outStart, byte* outNext)
    {
        if (inEnd - inNext < 4)
        {
            return ZlibError.Truncated;
        }

        uint expected = BinaryPrimitives.ReadUInt32BigEndian(new ReadOnlySpan<byte>(inNext, 4));
        if (Adler32.Update(Adler32.Initial, outStart, (nint)(outNext - outStart)) != expected)
        {
            return ZlibError.IncorrectDataCheck;
        }

        inNext += 4;
        return ZlibError.None;
    }

    /// <summary>The CRC-32 of the content, then its size modulo 2^32, little-endian.</summary>
    private static ZlibError CheckGzipTrailer(ref byte* inNext, byte* inEnd, byte* outStart, byte* outNext)
    {
        if (inEnd - inNext < 4)
        {
            return ZlibError.Truncated;
        }

        if (Crc32.Update(Crc32.Initial, outStart, (nint)(outNext - outStart)) != Unsafe.ReadUnaligned<uint>(inNext))
        {
            return ZlibError.IncorrectDataCheck;
        }

        if (inEnd - inNext < 8)
        {
            return ZlibError.Truncated;
        }

        if ((uint)(outNext - outStart) != Unsafe.ReadUnaligned<uint>(inNext + 4))
        {
            return ZlibError.IncorrectLengthCheck;
        }

        inNext += 8;
        return ZlibError.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static T* Pointer<T>(T[] array)
        where T : unmanaged =>
        (T*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(array));

    /// <summary>An array on the pinned heap, so that the pointers taken to it hold for its life.</summary>
    internal static T[] Pinned<T>(int length)
        where T : unmanaged =>
        GC.AllocateUninitializedArray<T>(length, pinned: true);
}
