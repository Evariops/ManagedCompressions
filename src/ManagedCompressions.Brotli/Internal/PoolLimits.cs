namespace ManagedCompressions.Internal;

/// <summary>
/// How much <see cref="CodecPool{TKey, TCodec}"/> keeps of the encoders and decoders of the
/// <see cref="Brotli.BrotliCompressionStream"/>s: an encoder's hash tables, ring buffer and meta-block
/// buffers, on the pinned heap that only a full collection reclaims, and a decoder's tables.
/// </summary>
internal static class PoolLimits
{
    /// <summary>
    /// The most a codec may hold to be kept: an encoder at the default quality, 4, and window, 22, holds
    /// some 10 MiB after 64 KiB of content, 17 MiB after 1 MiB, 25 MiB after 4 MiB, the ring buffer then
    /// full, and up to 45 MiB after more, 43 MiB on silesia.tar's files: its commands take the rest, more
    /// or fewer with the content. A decoder holds its tables alone, its buffers gone back to the shared
    /// array pool.
    /// </summary>
    public const long MaxRetainedBytes = 48L << 20;

    /// <summary>
    /// What an encoder may hold and keep its tables and buffers: one that holds more, at quality 9 after
    /// some 4 MiB of content for one, lets go of all of them, and its next stream builds them again, with a
    /// full collection or two on the way.
    /// </summary>
    public const long GrownLimit = 48L << 20;
}
