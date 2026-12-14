using System;
using System.Buffers.Binary;
using ManagedCompressions.Lz4.Internal;
using static ManagedCompressions.Lz4.Internal.Lz4FrameFormat;

namespace ManagedCompressions.Lz4;

/// <summary>What concerns an LZ4 frame as a whole, outside of a decoder or an encoder.</summary>
public static class Lz4Frame
{
    /// <summary>
    /// The largest frame <see cref="Lz4FrameCompressor"/> makes of <paramref name="length"/> bytes with
    /// <paramref name="options"/> (lz4frame's defaults when null): <c>LZ4F_compressFrameBound</c>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative, or its bound exceeds <see cref="long.MaxValue"/>.</exception>
    public static long GetMaxCompressedLength(long length, Lz4FrameCompressionOptions? options = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        options ??= new Lz4FrameCompressionOptions();
        return Lz4FrameWriter.Bounded(Lz4FrameWriter.FrameBound(length, options.BlockSize, options.BlockChecksum, options.ContentChecksum), length, nameof(length));
    }

    /// <summary>
    /// Reads the header of the frame <paramref name="source"/> starts with, as <c>LZ4F_getFrameInfo</c>
    /// does: false when the source holds less than the whole header, or when the header is not valid.
    /// A legacy frame is read too, whose header is its magic number alone.
    /// </summary>
    /// <remarks>
    /// The content size the header declares is a claim, which only decoding the frame checks: allocate
    /// from it only up to a limit of your own.
    /// </remarks>
    public static bool TryGetFrameInfo(ReadOnlySpan<byte> source, out Lz4FrameInfo info)
    {
        info = default;
        if (source.Length < MagicSize)
        {
            return false;
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(source);
        if ((magic & SkippableMask) == SkippableMagic)
        {
            if (source.Length < MagicSize + 4)
            {
                return false;
            }

            info = new Lz4FrameInfo(Lz4FrameKind.Skippable, MagicSize + 4, Lz4BlockSize.None, false, false, false, BinaryPrimitives.ReadUInt32LittleEndian(source[MagicSize..]), null);
            return true;
        }

        if (magic == LegacyMagic)
        {
            info = new Lz4FrameInfo(Lz4FrameKind.Legacy, MagicSize, Lz4BlockSize.None, true, false, false, null, null);
            return true;
        }

        return magic == Magic
            && source.Length >= MinHeaderSize
            && CheckFlags(source[4]) == Lz4Error.None
            && source.Length >= HeaderLength(source[4])
            && Lz4FrameFormat.Decode(source, out info) == Lz4Error.None;
    }
}
