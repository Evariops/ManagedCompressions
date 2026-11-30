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
}
