using System;

namespace ManagedCompressions.Lz4;

/// <summary>How an <see cref="Lz4FrameDecoder"/> reads its frames.</summary>
public sealed class Lz4FrameDecompressionOptions
{
    /// <summary>
    /// The dictionary the frames were compressed with, if any: <c>LZ4F_decompress_usingDict</c>. Only
    /// its last 64 KiB count. A frame's dictionary identifier, if it has one, is not checked against it.
    /// </summary>
    public ReadOnlyMemory<byte> Dictionary { get; set; }

    /// <summary>Whether the checksums that follow blocks are verified, when the frame has them. On by default.</summary>
    public bool VerifyBlockChecksums { get; set; } = true;

    /// <summary>Whether the checksum that ends a frame is verified, when the frame has one. On by default.</summary>
    public bool VerifyContentChecksum { get; set; } = true;

    /// <summary>
    /// Whether legacy frames (magic number <c>0x184C2102</c>), which the <c>lz4</c> program reads but
    /// <c>LZ4F_decompress</c> refuses, are read too: as the <c>lz4</c> program reads them, a legacy
    /// frame ends at the end of its stream, before another frame's magic number, or at a block size of
    /// zero. Off by default.
    /// </summary>
    public bool LegacyFrames { get; set; }
}
