using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace ManagedCompressions.Brotli.Internal;

/// <summary>Whether <see cref="HashLongestMatch{THash, TTags}"/> keeps a tag beside each position.</summary>
internal interface IBucketTags
{
    static abstract bool Enabled { get; }
}

internal readonly struct NoBucketTags : IBucketTags
{
    public static bool Enabled => false;
}

/// <summary>
/// The tags of <see cref="HashLongestMatch{THash, TTags}"/>'s positions: eight bits of hash of the first four
/// bytes, four of the fifth, and four of hash of the fifth to the eighth. Two positions that have the first
/// <c>n</c> bytes in common have the same tag under <see cref="Mask"/>'s for matches of <c>n</c> bytes.
/// </summary>
internal readonly unsafe struct BucketTags : IBucketTags
{
    private const uint Multiplier = 2654435761;

    public static bool Enabled => true;

    /// <summary>The tag of the eight bytes at a position.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort Of(ulong bytes)
    {
        uint next = (uint)(bytes >> 32);
        uint folded = next ^ (next >> 4);
        return (ushort)((((uint)bytes * Multiplier) >> 24) | ((folded & 0xF) << 8) | (((next * Multiplier) >> 16) & 0xF000));
    }

    /// <summary>
    /// The bits of the tag that the matches better than <paramref name="bestScore"/> have in common with the
    /// position, <paramref name="backward"/> away and further: those of matches of four bytes, five or eight.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort Mask(nuint bestScore, nuint backward)
    {
        uint mask = bestScore >= HasherCommon.BackwardReferenceScore(4, backward) ? 0xFFFu : 0xFF;
        return (ushort)(bestScore >= HasherCommon.BackwardReferenceScore(7, backward) ? 0xFFFF : mask);
    }

    /// <summary>
    /// The entries of a ring whose tags are <paramref name="tag"/>'s under <paramref name="mask"/>: a bit
    /// each, the newest, just below <paramref name="top"/>, the highest.
    /// </summary>
    /// <param name="tags">The ring's tags, 16 to 256 of them.</param>
    /// <param name="ringMask">Their number less one.</param>
    /// <param name="top">The entry after the newest.</param>
    /// <param name="taken">The entries to look at from the newest; those looked at, 64 at most.</param>
    /// <param name="tag">The tag looked for.</param>
    /// <param name="mask">The bits compared.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Find(ushort* tags, nuint ringMask, nuint top, ref nuint taken, ushort tag, ushort mask)
    {
        tag &= mask;
        ulong found;
        if (ringMask < 64)
        {
            // The ring repeated over 64 bits, then rotated to put its newest entry first.
            found = ringMask switch
            {
                15 => Vector256.Equals(Vector256.Load(tags) & Vector256.Create(mask), Vector256.Create(tag)).ExtractMostSignificantBits() * 0x0001000100010001UL,
                31 => Find32(tags, tag, mask) * 0x0000000100000001UL,
                _ => Find32(tags, tag, mask) | (Find32(tags + 32, tag, mask) << 32),
            };
            found = BitOperations.RotateRight(found, (int)top);
        }
        else
        {
            // The newest entry's 64, less those above it.
            nuint newest = (top - 1) & ringMask;
            ushort* part = tags + (newest & ~(nuint)63);
            found = (Find32(part, tag, mask) | (Find32(part + 32, tag, mask) << 32)) << (int)(63 - (newest & 63));
            taken = Math.Min(taken, (newest & 63) + 1);
        }

        return found & (ulong.MaxValue << (int)(64 - taken));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Find32(ushort* tags, ushort tag, ushort mask)
    {
        if (Vector512.IsHardwareAccelerated)
        {
            return Vector512.Equals(Vector512.Load(tags) & Vector512.Create(mask), Vector512.Create(tag)).ExtractMostSignificantBits();
        }

        Vector256<ushort> masks = Vector256.Create(mask);
        Vector256<ushort> wanted = Vector256.Create(tag);
        Vector256<ushort> low = Vector256.Equals(Vector256.Load(tags) & masks, wanted);
        Vector256<ushort> high = Vector256.Equals(Vector256.Load(tags + 16) & masks, wanted);
        return Vector256.Narrow(low, high).ExtractMostSignificantBits();
    }
}
