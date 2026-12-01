namespace ManagedCompressions.Xz;

/// <summary>
/// Why an <see cref="XzDecompressor"/>, or a <c>.lzma</c> decoder, refused its input: the check that failed, which
/// <see cref="XzDecompressor.LastError"/> reports after a call that did not return
/// <see cref="System.Buffers.OperationStatus.Done"/>. The status says what to do next; this says why.
/// Each value notes the <c>lzma_ret</c> liblzma returns for the same input. New checks may add values.
/// </summary>
public enum XzError
{
    /// <summary>Nothing was refused.</summary>
    None = 0,

    // ---- the source ends too soon: NeedMoreData

    /// <summary>
    /// The source ends inside a stream: <c>LZMA_BUF_ERROR</c> from <c>lzma_code</c> when it is given
    /// no more, <c>LZMA_DATA_ERROR</c> from <c>lzma_stream_buffer_decode</c>.
    /// </summary>
    Truncated,

    // ---- the content does not fit: DestinationTooSmall

    /// <summary>The content does not fit in the destination: <c>LZMA_BUF_ERROR</c>.</summary>
    DestinationTooSmall,

    // ---- the source is not valid .xz: InvalidData

    /// <summary>The source does not start with the <c>.xz</c> magic bytes: <c>LZMA_FORMAT_ERROR</c>.</summary>
    NotXz,

    /// <summary>A stream after the first does not start with the magic bytes: <c>LZMA_DATA_ERROR</c>.</summary>
    StreamHeaderMagic,

    /// <summary>A stream header's flags do not match their CRC32: <c>LZMA_DATA_ERROR</c>.</summary>
    StreamHeaderChecksum,

    /// <summary>A stream header's or footer's flags set reserved bits: <c>LZMA_OPTIONS_ERROR</c>.</summary>
    UnsupportedStreamFlags,

    /// <summary>
    /// The stream's check is one of the IDs the format reserves, and
    /// <see cref="XzDecompressionOptions.RejectUnsupportedChecks"/> refuses them: liblzma's
    /// <c>LZMA_UNSUPPORTED_CHECK</c>, which it only reports when asked to.
    /// </summary>
    UnsupportedCheck,

    /// <summary>A block header does not match its CRC32: <c>LZMA_DATA_ERROR</c>.</summary>
    BlockHeaderChecksum,

    /// <summary>
    /// A block header is malformed: a size or a filter field runs past it or is not encoded as the
    /// format requires, a compressed size of zero or past the format's limit, a filter ID the format
    /// reserves: <c>LZMA_DATA_ERROR</c>.
    /// </summary>
    BlockHeaderInvalid,

    /// <summary>A block header sets reserved bits, or its padding is not zeros: <c>LZMA_OPTIONS_ERROR</c>.</summary>
    UnsupportedBlockHeader,

    /// <summary>A block names a filter that is not one of the format's: <c>LZMA_OPTIONS_ERROR</c>.</summary>
    UnsupportedFilter,

    /// <summary>
    /// A filter's properties are invalid: LZMA2's dictionary size or reserved bits, a branch filter's
    /// start offset of another size than 0 or 4 bytes or not aligned to its instructions, a delta
    /// distance of another size than a byte: <c>LZMA_OPTIONS_ERROR</c>.
    /// </summary>
    InvalidFilterProperties,

    /// <summary>The filter chain is invalid: LZMA2 is not its last filter, or is not alone at the end: <c>LZMA_OPTIONS_ERROR</c>.</summary>
    InvalidFilterChain,

    /// <summary>A block's LZMA2 data is corrupt: <c>LZMA_DATA_ERROR</c>.</summary>
    CorruptData,

    /// <summary>
    /// A block's compressed or uncompressed size is not the one its header declares, or its data goes
    /// on past them: <c>LZMA_DATA_ERROR</c>.
    /// </summary>
    BlockSizeMismatch,

    /// <summary>A block's padding is not zeros: <c>LZMA_DATA_ERROR</c>.</summary>
    BlockPadding,

    /// <summary>A block's content does not match its check: <c>LZMA_DATA_ERROR</c>.</summary>
    CheckMismatch,

    /// <summary>
    /// The index is malformed, or does not describe the blocks the stream holds: their number, their
    /// sizes, in order: <c>LZMA_DATA_ERROR</c>.
    /// </summary>
    IndexInvalid,

    /// <summary>The index does not match its CRC32: <c>LZMA_DATA_ERROR</c>.</summary>
    IndexChecksum,

    /// <summary>A stream footer does not end with its magic bytes: <c>LZMA_DATA_ERROR</c>.</summary>
    StreamFooterMagic,

    /// <summary>A stream footer does not match its CRC32: <c>LZMA_DATA_ERROR</c>.</summary>
    StreamFooterChecksum,

    /// <summary>A stream footer's backward size is not the size of the index: <c>LZMA_DATA_ERROR</c>.</summary>
    BackwardSizeMismatch,

    /// <summary>A stream footer's flags are not those of its header: <c>LZMA_DATA_ERROR</c>.</summary>
    StreamFlagsMismatch,

    /// <summary>The padding after a stream is not a multiple of four zero bytes: <c>LZMA_DATA_ERROR</c>.</summary>
    StreamPadding,

    /// <summary>
    /// A block declares a dictionary larger than <see cref="XzDecompressionOptions.MaxDictionarySize"/>
    /// allows an <see cref="XzDecoder"/>: liblzma's <c>LZMA_MEMLIMIT_ERROR</c>.
    /// </summary>
    DictionaryTooLarge,

    // ---- .lzma files

    /// <summary>
    /// The source does not start as a <c>.lzma</c> file: its properties byte is over 224, or sets
    /// <c>lc + lp</c> over 4 (<c>LZMA_FORMAT_ERROR</c>).
    /// </summary>
    NotLzma,

    /// <summary>
    /// Data follows the end of the <c>.lzma</c> file, which the <c>xz</c> program refuses; liblzma's
    /// <c>lzma_alone_decoder</c> leaves it unread.
    /// </summary>
    TrailingData,
}
