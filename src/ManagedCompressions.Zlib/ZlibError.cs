namespace ManagedCompressions.Zlib;

/// <summary>
/// Why a decompressor refused its input: the check that failed. Each value but the last three is one
/// of the messages zlib-ng's <c>inflate</c> leaves in <c>strm-&gt;msg</c>, named after it, and the
/// decompressors find the same one where zlib-ng 2.2.5 would.
/// </summary>
public enum ZlibError
{
    /// <summary>No error: the last call decoded its stream, or has not refused anything yet.</summary>
    None = 0,

    /// <summary>The source ends inside the stream: <c>NeedMoreData</c>.</summary>
    Truncated,

    /// <summary>The destination cannot hold the content: <c>DestinationTooSmall</c>.</summary>
    DestinationTooSmall,

    /// <summary>"incorrect header check": a zlib header whose check bits are wrong, or, for gzip, a stream that does not start with 1F 8B.</summary>
    IncorrectHeaderCheck,

    /// <summary>"unknown compression method": a zlib or gzip header whose method is not 8 (DEFLATE).</summary>
    UnknownCompressionMethod,

    /// <summary>"invalid window size": a zlib header whose window is larger than 32 KiB, or than the decompressor's window.</summary>
    InvalidWindowSize,

    /// <summary>"unknown header flags set": a gzip header with a reserved flag set.</summary>
    UnknownHeaderFlags,

    /// <summary>"header crc mismatch": a gzip header whose CRC-16 is wrong.</summary>
    HeaderCrcMismatch,

    /// <summary>A zlib header that asks for a preset dictionary (<c>FDICT</c>), which the decompressors do not take: zlib's <c>Z_NEED_DICT</c>.</summary>
    NeedDictionary,

    /// <summary>"invalid block type": a block of type 3.</summary>
    InvalidBlockType,

    /// <summary>"invalid stored block lengths": a stored block whose length and its complement disagree.</summary>
    InvalidStoredBlockLengths,

    /// <summary>"too many length or distance symbols": a dynamic block with more than 286 literal/length codes or 30 distance codes.</summary>
    TooManyLengthOrDistanceSymbols,

    /// <summary>"invalid code lengths set": the code that codes the code lengths is over-subscribed or incomplete.</summary>
    InvalidCodeLengthsSet,

    /// <summary>"invalid bit length repeat": a repeat with no length to repeat, or past the end of the lengths.</summary>
    InvalidBitLengthRepeat,

    /// <summary>"invalid code -- missing end-of-block": a dynamic block without a code for its end.</summary>
    MissingEndOfBlock,

    /// <summary>"invalid literal/lengths set": the literal/length code is over-subscribed or incomplete.</summary>
    InvalidLiteralLengthsSet,

    /// <summary>"invalid distances set": the distance code is over-subscribed or incomplete.</summary>
    InvalidDistancesSet,

    /// <summary>"invalid literal/length code": a literal/length code with no symbol, or symbol 286 or 287.</summary>
    InvalidLiteralLengthCode,

    /// <summary>"invalid distance code": a distance code with no symbol, or symbol 30 or 31.</summary>
    InvalidDistanceCode,

    /// <summary>"invalid distance too far back": a match that reaches before the start of the content.</summary>
    InvalidDistanceTooFarBack,

    /// <summary>"incorrect data check": the Adler-32 or the CRC-32 of the content is wrong.</summary>
    IncorrectDataCheck,

    /// <summary>"incorrect length check": the size a gzip trailer records is not the content's.</summary>
    IncorrectLengthCheck,
}
