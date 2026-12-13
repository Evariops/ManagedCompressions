namespace ManagedCompressions.Internal;

/// <summary>
/// How much <see cref="CodecPool{TKey, TCodec}"/> keeps of the encoders and decoders of the
/// <see cref="Zlib.ZlibCompressionStream"/>s that create their own: an encoder's tables and buffers take
/// 330 KiB and more, on the pinned heap that only a full collection reclaims.
/// </summary>
internal static class PoolLimits
{
    /// <summary>The most a codec may hold to be kept: any zlib codec, whose memory does not grow with the content.</summary>
    public const long MaxRetainedBytes = 1L << 20;

    /// <summary>What the buffers that grew with the content may keep: zlib codecs have none.</summary>
    public const long GrownLimit = 4L << 20;
}
