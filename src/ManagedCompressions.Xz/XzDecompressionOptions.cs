using System;

namespace ManagedCompressions.Xz;

/// <summary>The type of a stream's check, from its flags: what each of its blocks ends with.</summary>
/// <remarks>
/// The format reserves the other IDs from 0 to 15, with sizes of 4 to 64 bytes and no algorithm yet.
/// liblzma skips such checks without verifying them, and so does the decoder, unless
/// <see cref="XzDecompressionOptions.RejectUnsupportedChecks"/> refuses them.
/// </remarks>
public enum XzCheck
{
    /// <summary>No check.</summary>
    None = 0,

    /// <summary>CRC-32, IEEE's polynomial (4 bytes).</summary>
    Crc32 = 1,

    /// <summary>CRC-64, ECMA-182's polynomial, reflected (8 bytes): xz's default.</summary>
    Crc64 = 4,

    /// <summary>SHA-256 (32 bytes).</summary>
    Sha256 = 10,
}

/// <summary>How an <see cref="XzDecompressor"/> reads its streams.</summary>
public sealed class XzDecompressionOptions
{
    /// <summary>The default of <see cref="MaxDictionarySize"/>: 128 MiB, above the 64 MiB of xz's presets 8 and 9.</summary>
    public const long DefaultMaxDictionarySize = 128L << 20;

    /// <summary>The largest <see cref="MaxDictionarySize"/>: 1 GiB, whose window is 1.5 GiB.</summary>
    public const long MaxDictionarySizeLimit = 1L << 30;

    private long _maxDictionarySize = DefaultMaxDictionarySize;

    /// <summary>
    /// The largest dictionary a block may declare to an <see cref="XzDecoder"/>, which holds a window of
    /// it and half as much again: a block that declares more is refused
    /// (<see cref="XzError.DictionaryTooLarge"/>), as liblzma refuses a stream over its memory limit.
    /// <see cref="DefaultMaxDictionarySize"/> by default, up to <see cref="MaxDictionarySizeLimit"/>.
    /// <see cref="XzDecompressor"/>, whose dictionary is its destination, does not read it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative or over <see cref="MaxDictionarySizeLimit"/>.</exception>
    public long MaxDictionarySize
    {
        get => _maxDictionarySize;
        set => _maxDictionarySize = value is >= 0 and <= MaxDictionarySizeLimit
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, $"The dictionary limit is 0 to {MaxDictionarySizeLimit} bytes.");
    }

    /// <summary>
    /// Whether the checks that end blocks go unverified: liblzma's <c>LZMA_IGNORE_CHECK</c>, for speed
    /// where the data is trusted or verified otherwise. The CRC32 of the headers and of the index are
    /// verified all the same. Off by default.
    /// </summary>
    public bool IgnoreChecks { get; set; }

    /// <summary>
    /// Whether a stream whose check is one of the IDs the format reserves is refused
    /// (<see cref="XzError.UnsupportedCheck"/>), rather than read without verifying its checks as liblzma
    /// does. Off by default.
    /// </summary>
    public bool RejectUnsupportedChecks { get; set; }

    /// <summary>
    /// The most blocks <see cref="XzDecoder"/> and <see cref="XzStream"/> decode at once, on the thread
    /// pool: 1 by default, the calling thread alone; 0 or less for <see cref="Environment.ProcessorCount"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Above 1, a block whose header declares both its sizes, as those of <c>xz -T</c> (the default since
    /// xz 5.6) and of <see cref="XzEncoder"/> on several threads, is gathered whole and decoded on the
    /// pool while the next ones arrive; a block without sizes is decoded on the calling thread, once
    /// the blocks before it are out. The content comes out in its order, and the verdict on invalid
    /// data is the one the calling thread alone gives (a block that fails is decoded again on it); the
    /// content given out before a refusal may be shorter. <see cref="XzDecompressor.DecompressAsync"/>
    /// takes its degree as an argument instead.
    /// </para>
    /// <para>
    /// Up to twice the degree of blocks are in flight, the degree of them decoding at once. Each holds
    /// its compressed bytes and its content, in buffers of the shared array pool counted as it hands them
    /// out (up to the power of two above each), at most <see cref="MaxParallelMemory"/> for all of them:
    /// a call waits for the oldest before a block would take more, or once twice the degree of them are
    /// in flight, and a block too large for that memory alone is decoded on the calling thread, as
    /// liblzma's <c>memlimit_threading</c> has it. A degree over 16,384, the most threads liblzma takes,
    /// counts as 16,384.
    /// </para>
    /// <para>
    /// A call that waits for a block blocks its thread, that of <see cref="XzStream.ReadAsync(Memory{byte}, System.Threading.CancellationToken)"/>
    /// included, as liblzma's <c>lzma_code</c> blocks its own; the blocks themselves go on on the pool.
    /// A block no thread of the pool has begun by then is decoded by the calling thread.
    /// </para>
    /// </remarks>
    public int MaxDegreeOfParallelism { get; set; } = 1;

    /// <summary>The default of <see cref="MaxParallelMemory"/>: 512 MiB.</summary>
    public const long DefaultMaxParallelMemory = 512L << 20;

    private long _maxParallelMemory = DefaultMaxParallelMemory;

    /// <summary>
    /// The memory the blocks in flight may hold together when <see cref="MaxDegreeOfParallelism"/> is
    /// above 1, the buffers of their compressed bytes and of their content as the array pool hands
    /// them out: <see cref="DefaultMaxParallelMemory"/> by default.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public long MaxParallelMemory
    {
        get => _maxParallelMemory;
        set => _maxParallelMemory = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "The memory is not negative.");
    }

    /// <summary>The degree the decoder runs at.</summary>
    internal int Degree => Internal.WorkerSlots.DegreeOf(MaxDegreeOfParallelism);
}
