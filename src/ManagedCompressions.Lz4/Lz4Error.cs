namespace ManagedCompressions.Lz4;

/// <summary>
/// Why an <see cref="Lz4FrameDecoder"/> refused its input: the check that failed, named after lz4's
/// <c>LZ4F_errorCodes</c>, the ones <c>LZ4F_decompress</c> returns.
/// </summary>
public enum Lz4Error
{
    /// <summary>Nothing was refused.</summary>
    None = 0,

    /// <summary>
    /// The magic number is not an LZ4 frame's, a skippable frame's, nor, when
    /// <see cref="Lz4FrameDecompressionOptions.LegacyFrames"/> allows them, a legacy frame's:
    /// <c>frameType_unknown</c>.
    /// </summary>
    FrameTypeUnknown,

    /// <summary>The descriptor's version is not 01: <c>headerVersion_wrong</c>.</summary>
    HeaderVersionWrong,

    /// <summary>A reserved bit of the descriptor is set: <c>reservedFlag_set</c>.</summary>
    ReservedFlagSet,

    /// <summary>
    /// The block maximum size is not one the format defines, or a block is larger than it:
    /// <c>maxBlockSize_invalid</c>.
    /// </summary>
    MaxBlockSizeInvalid,

    /// <summary>The descriptor's checksum does not match it: <c>headerChecksum_invalid</c>.</summary>
    HeaderChecksumInvalid,

    /// <summary>A block's checksum does not match its bytes: <c>blockChecksum_invalid</c>.</summary>
    BlockChecksumInvalid,

    /// <summary>
    /// A block is not valid LZ4, reaches before the content and dictionary it may use, or decodes to
    /// more than the block maximum size: <c>decompressionFailed</c>.
    /// </summary>
    DecompressionFailed,

    /// <summary>The content's size is not the one the header declares: <c>frameSize_wrong</c>.</summary>
    FrameSizeWrong,

    /// <summary>The content's checksum does not match it: <c>contentChecksum_invalid</c>.</summary>
    ContentChecksumInvalid,
}
