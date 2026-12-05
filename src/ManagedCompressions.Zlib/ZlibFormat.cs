namespace ManagedCompressions.Zlib;

/// <summary>The container around the DEFLATE data.</summary>
public enum ZlibFormat
{
    /// <summary>Raw DEFLATE (RFC 1951): no header, no checksum. What <c>DeflateStream</c> reads and writes.</summary>
    Deflate = 0,

    /// <summary>The zlib format (RFC 1950): a 2-byte header and an Adler-32 checksum. What <c>ZLibStream</c> reads and writes.</summary>
    Zlib = 1,

    /// <summary>The gzip format (RFC 1952): a 10-byte header, a CRC-32 and the size of the content. What <c>GZipStream</c> reads and writes.</summary>
    Gzip = 2,
}
