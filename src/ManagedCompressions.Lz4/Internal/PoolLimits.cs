namespace ManagedCompressions.Internal;

/// <summary>
/// How much <see cref="CodecPool{TKey, TCodec}"/> keeps of the frame encoders and decoders of the
/// <see cref="Lz4.Lz4Stream"/>s that create their own: an encoder's input buffer (a block and 128 KiB)
/// and tables, a decoder's window.
/// </summary>
internal static class PoolLimits
{
    /// <summary>The most a codec may hold to be kept: blocks of 4 MiB, gathered and decoded, take 8.3 MiB.</summary>
    public const long MaxRetainedBytes = 16L << 20;

    /// <summary>What the buffers that grew with a call may keep: those of a block of 4 MiB.</summary>
    public const long GrownLimit = 9L << 20;
}
