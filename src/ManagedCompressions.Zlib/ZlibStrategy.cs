namespace ManagedCompressions.Zlib;

/// <summary>
/// How the compressor looks for matches and codes its blocks: zlib's <c>strategy</c>, with the values of
/// zlib's constants and of .NET's <c>ZLibCompressionStrategy</c>.
/// </summary>
public enum ZlibStrategy
{
    /// <summary><c>Z_DEFAULT_STRATEGY</c>: the level decides.</summary>
    Default = 0,

    /// <summary><c>Z_FILTERED</c>: matches of 5 bytes or fewer are written as literals, for data from a filter or a predictor.</summary>
    Filtered = 1,

    /// <summary><c>Z_HUFFMAN_ONLY</c>: no matches, literals only, each block with its Huffman code.</summary>
    HuffmanOnly = 2,

    /// <summary><c>Z_RLE</c>: matches at a distance of 1 only, runs of a byte.</summary>
    RunLengthEncoding = 3,

    /// <summary><c>Z_FIXED</c>: the fixed Huffman codes of RFC 1951 for every block that is not stored.</summary>
    Fixed = 4,
}
