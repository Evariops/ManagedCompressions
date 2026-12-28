using System;
using System.IO;
using ManagedCompressions.Internal;
using ManagedCompressions.Lz4.Internal;

namespace ManagedCompressions.Lz4;

/// <summary>
/// The LZ4 block format (Parquet's <c>LZ4_RAW</c>): sequences of a token, literals and a match, as
/// lz4's <c>lz4_Block_format.md</c> describes them, a block fed whole with no framing.
/// </summary>
/// <remarks>
/// <para>
/// The decoder reads any valid block, whatever wrote it, and refuses a literal or a match past either
/// end, an offset of zero or before the start, and a block that does not end with literals. Its fast
/// loop copies sixteen or thirty-two bytes at a time while the destination has room for it.
/// </para>
/// <para>
/// <see cref="Compress(ReadOnlySpan{byte}, Span{byte})"/> writes the bytes <c>LZ4_compress_default</c>
/// writes; <see cref="Lz4Compressor"/> takes the other levels, and keeps its tables between blocks.
/// </para>
/// <para>
/// A block holds neither its length nor its content's, and no end mark:
/// <see cref="Decompress(ReadOnlySpan{byte}, Span{byte})"/> and
/// <see cref="TryDecompress(ReadOnlySpan{byte}, Span{byte}, out int)"/> take the block alone.
/// <see cref="TryDecompressPartial(ReadOnlySpan{byte}, Span{byte}, out int)"/> takes one followed by other
/// bytes, when the content's length is known. A frame, which <see cref="Lz4FrameCompressor"/> writes, ends itself:
/// <see cref="Lz4FrameDecoder"/> reads one from a buffer larger than it, and leaves what follows alone.
/// </para>
/// </remarks>
public static unsafe class Lz4Block
{
    [ThreadStatic]
    private static Lz4Compressor? t_compressor;

    /// <summary>The most bytes <paramref name="length"/> bytes compress to: <c>LZ4_compressBound</c>.</summary>
    public static int MaxCompressedLength(int length) => Lz4Compressor.GetMaxCompressedLength(length);

    /// <summary>
    /// Decompresses <paramref name="source"/>, a whole block and nothing after it, into all of
    /// <paramref name="destination"/>.
    /// </summary>
    /// <remarks>
    /// A block records neither its length nor its content's, and ends with no mark: the decoder reads to
    /// the end of <paramref name="source"/>, as <c>LZ4_decompress_safe</c> does. Slice the buffer a
    /// compressor wrote to the length it returned: bytes after the block are read as more of it, and
    /// make it corrupt.
    /// </remarks>
    /// <exception cref="InvalidDataException">The block is corrupt, or does not decode to exactly the destination's length. The destination's bytes are then unspecified.</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public static void Decompress(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        Platform.Require();
        nint written;
        fixed (byte* src = source)
        fixed (byte* dst = destination)
        {
            written = Lz4Decoder.Decode(src, source.Length, dst, destination.Length);
        }

        if (written < 0)
        {
            ThrowCorrupt();
        }

        if (written != destination.Length)
        {
            throw new InvalidDataException("An LZ4 block holds fewer bytes than its destination.");
        }
    }

    /// <summary>
    /// Decompresses <paramref name="source"/>, a whole block and nothing after it, into
    /// <paramref name="destination"/>; false when the block is corrupt or its content does not fit.
    /// </summary>
    /// <remarks>
    /// A block records neither its length nor its content's, and ends with no mark: the decoder reads to
    /// the end of <paramref name="source"/>, as <c>LZ4_decompress_safe</c> does, and
    /// <paramref name="destination"/> only bounds the content. Slice the buffer a compressor wrote to the
    /// length it returned: bytes after the block are read as more of it, and the call returns false, or
    /// true with bytes past the content. On false, the destination's bytes are unspecified.
    /// <see cref="TryDecompressPartial(ReadOnlySpan{byte}, Span{byte}, out int)"/> reads a block whose length
    /// is not known.
    /// </remarks>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public static bool TryDecompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
    {
        Platform.Require();
        nint written;
        fixed (byte* src = source)
        fixed (byte* dst = destination)
        {
            written = Lz4Decoder.Decode(src, source.Length, dst, destination.Length);
        }

        bytesWritten = written < 0 ? 0 : (int)written;
        return written >= 0;
    }

    /// <summary>
    /// Decompresses the first bytes of a block, as many as <paramref name="destination"/> holds, and stops
    /// there: <c>LZ4_decompress_safe_partial</c>. False when what it reads of the block is corrupt.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For the start of a block, without the time the rest takes; and for a block followed by other bytes,
    /// such as padding, whose length is not known but whose content's is: with a
    /// <paramref name="destination"/> of exactly that length, what follows the block is never read.
    /// </para>
    /// <para>
    /// Compare <paramref name="bytesWritten"/> with the length expected: a block that holds less, or whose
    /// end is missing, may give what it has and return true. And give no larger
    /// <paramref name="destination"/> than the content when bytes follow the block: they are read as more of
    /// it, and the call returns false, or true with bytes past the content. On false, the destination's
    /// bytes are unspecified.
    /// </para>
    /// </remarks>
    /// <param name="source">The block, whole or not, and whatever follows it.</param>
    /// <param name="destination">Room for the bytes wanted, at most the content's length unless <paramref name="source"/> ends with the block.</param>
    /// <param name="bytesWritten">The bytes decompressed: the destination's length, or less when the block ends before.</param>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public static bool TryDecompressPartial(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
    {
        Platform.Require();
        nint written;
        fixed (byte* src = source)
        fixed (byte* dst = destination)
        {
            written = Lz4Decoder.DecodePartial(src, source.Length, dst, destination.Length);
        }

        bytesWritten = written < 0 ? 0 : (int)written;
        return written >= 0;
    }

    /// <summary>
    /// Compresses <paramref name="source"/> into <paramref name="destination"/>, which holds at least
    /// <see cref="MaxCompressedLength"/>, and returns the bytes written: <c>LZ4_compress_default</c>.
    /// </summary>
    public static int Compress(ReadOnlySpan<byte> source, Span<byte> destination) =>
        (t_compressor ??= new Lz4Compressor()).Compress(source, destination);

    private static void ThrowCorrupt() => throw new InvalidDataException("An LZ4 block is corrupt: a literal or a match reaches past its data.");
}
