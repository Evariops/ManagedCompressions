using System;
using System.Buffers;
using System.Buffers.Binary;
using ManagedCompressions.Internal;
using ManagedCompressions.Xz.Internal;

namespace ManagedCompressions.Xz;

/// <summary>
/// Decompresses <c>.lzma</c> files (LZMA_Alone, the format of LZMA Utils before <c>.xz</c>) in fully
/// managed code, a whole file at once.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Decompress"/> reads the whole source as one file: a header of 13 bytes, then one LZMA
/// stream, ended by the content size the header declares or by the end of payload marker, or both. It
/// accepts and refuses what liblzma 5.8.4's <c>lzma_alone_decoder</c> does, and data after the file's
/// end as the <c>xz</c> program does; <see cref="LastError"/> says why. The format has no check: corrupt
/// data may decode to wrong content, which only the LZMA stream's own consistency can betray.
/// </para>
/// <para>
/// The destination is the dictionary: nothing is allocated whatever the header declares. An instance
/// keeps its LZMA state from one call to the next and allocates nothing once warm. It is not thread-safe.
/// </para>
/// </remarks>
public sealed class LzmaDecompressor
{
    private readonly LzmaSymbolDecoder _lzma = new();

    /// <summary>Creates a decompressor.</summary>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public LzmaDecompressor()
    {
        Platform.Require();
    }

    /// <summary>
    /// Why the last call refused its source, where the status it returned says what to do next;
    /// <see cref="XzError.None"/> after a call that returned <see cref="OperationStatus.Done"/>.
    /// </summary>
    public XzError LastError { get; private set; }

    /// <summary>Decompresses the <c>.lzma</c> file <paramref name="source"/> into the start of <paramref name="destination"/>.</summary>
    /// <param name="source">The whole file.</param>
    /// <param name="destination">Where the content is written.</param>
    /// <param name="bytesConsumed">The source's length, once it is decoded; otherwise 0.</param>
    /// <param name="bytesWritten">The size of the content, once it is decoded; otherwise 0.</param>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> once the file is decoded;
    /// <see cref="OperationStatus.NeedMoreData"/> when the source ends inside the file;
    /// <see cref="OperationStatus.DestinationTooSmall"/> when the content does not fit;
    /// <see cref="OperationStatus.InvalidData"/> when the source is not a valid <c>.lzma</c> file, or
    /// data follows its end.
    /// </returns>
    public OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten)
    {
        bytesConsumed = 0;
        bytesWritten = 0;
        XzError error = Decode(source, destination, out int written);
        LastError = error;
        switch (error)
        {
            case XzError.None:
                bytesConsumed = source.Length;
                bytesWritten = written;
                return OperationStatus.Done;
            case XzError.Truncated:
                return OperationStatus.NeedMoreData;
            case XzError.DestinationTooSmall:
                return OperationStatus.DestinationTooSmall;
            default:
                return OperationStatus.InvalidData;
        }
    }

    /// <summary>
    /// Reads the size of the content from the <c>.lzma</c> header at the start of <paramref name="source"/>,
    /// when it declares one: a claim, checked for nothing. Allocate from it only up to a limit of your own.
    /// </summary>
    /// <param name="source">The file's first 13 bytes at least.</param>
    /// <param name="length">The size the header declares.</param>
    /// <returns>Whether the source starts with a valid header that declares the content's size, under 2^63.</returns>
    public static bool TryGetUncompressedLength(ReadOnlySpan<byte> source, out long length)
    {
        length = 0;
        if (source.Length < LzmaAlone.HeaderSize || !LzmaAlone.TryReadProperties(source[0], out _, out _, out _))
        {
            return false;
        }

        ulong size = BinaryPrimitives.ReadUInt64LittleEndian(source[5..]);
        if (size > long.MaxValue)
        {
            return false;
        }

        length = (long)size;
        return true;
    }

    /// <summary>The file decoded as <c>lzma_alone_decoder</c> decodes it, given all of it; the error, if any.</summary>
    private unsafe XzError Decode(ReadOnlySpan<byte> source, Span<byte> destination, out int written)
    {
        written = 0;
        if (source.IsEmpty)
        {
            return XzError.Truncated;
        }

        // The properties byte is checked as soon as it is read; the rest of the header is not checked.
        if (!LzmaAlone.TryReadProperties(source[0], out int lc, out int lp, out int pb))
        {
            return XzError.NotLzma;
        }

        if (source.Length < LzmaAlone.HeaderSize)
        {
            return XzError.Truncated;
        }

        uint dictionary = BinaryPrimitives.ReadUInt32LittleEndian(source[1..]);
        ulong size = BinaryPrimitives.ReadUInt64LittleEndian(source[5..]);
        _lzma.Reset(lc, lp, pb);

        // No distance reaches past the destination: a dictionary larger than it holds no more.
        nint dictionarySize = (nint)Math.Min((Math.Max(dictionary, 4096u) + 15L) & ~15L, int.MaxValue);
        bool known = size != LzmaAlone.UnknownSize;
        LzmaStatus status;
        nint consumed;
        fixed (byte* src = source)
        fixed (byte* dst = destination)
        {
            byte* outputEnd = dst + destination.Length;
            byte* chunkEnd = known && size <= (ulong)destination.Length ? dst + (nint)size : outputEnd + 1;
            byte* position = dst;
            status = _lzma.DecodeChunk(
                src + LzmaAlone.HeaderSize, src + source.Length, out consumed, 0, dictionarySize, ref position, chunkEnd, outputEnd,
                known ? LzmaFlags.EndMarkerAllowed : LzmaFlags.EndMarkerRequired);
            written = (int)(position - dst);
        }

        return status switch
        {
            LzmaStatus.Done => LzmaAlone.HeaderSize + consumed < source.Length ? XzError.TrailingData : XzError.None,
            LzmaStatus.OutputFull => XzError.DestinationTooSmall,
            LzmaStatus.InputEnd => XzError.Truncated,
            _ => XzError.CorruptData,
        };
    }
}
