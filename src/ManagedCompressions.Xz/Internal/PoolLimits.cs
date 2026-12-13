namespace ManagedCompressions.Internal;

/// <summary>
/// How much <see cref="CodecPool{TKey, TCodec}"/> keeps of the encoders and decoders of the
/// <see cref="Xz.XzStream"/>s and <see cref="Xz.LzmaStream"/>s that create their own: an encoder's hash
/// tables take megabytes (16 MiB at preset 6), allocated and cleared; one at presets 7 to 9, whose hash
/// tables alone take 32 MiB and more, is left to the collector.
/// </summary>
internal static class PoolLimits
{
    /// <summary>The most a codec may hold to be kept: the hash tables of preset 6 and the buffers of a small content.</summary>
    public const long MaxRetainedBytes = 24L << 20;

    /// <summary>What the buffers that grew with the content may keep: those of a content of a few megabytes.</summary>
    public const long GrownLimit = 4L << 20;
}
