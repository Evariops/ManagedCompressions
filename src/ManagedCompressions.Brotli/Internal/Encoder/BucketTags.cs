using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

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
                15 => Find16(tags, tag, mask) * 0x0001000100010001UL,
                31 => Find32(tags, tag, mask) * 0x0000000100000001UL,
                _ => Find64(tags, tag, mask),
            };
            found = BitOperations.RotateRight(found, (int)top);
        }
        else
        {
            // The newest entry's 64, less those above it.
            nuint newest = (top - 1) & ringMask;
            ushort* part = tags + (newest & ~(nuint)63);
            found = Find64(part, tag, mask) << (int)(63 - (newest & 63));
            taken = Math.Min(taken, (newest & 63) + 1);
        }

        return found & (ulong.MaxValue << (int)(64 - taken));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Find16(ushort* tags, ushort tag, ushort mask)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            // A bit of its own for each entry, and their sum.
            Vector128<ushort> masks = Vector128.Create(mask);
            Vector128<ushort> wanted = Vector128.Create(tag);
            Vector128<ushort> low = Vector128.Equals(Vector128.Load(tags) & masks, wanted) & Vector128.Create((ushort)0x1, 0x2, 0x4, 0x8, 0x10, 0x20, 0x40, 0x80);
            Vector128<ushort> high = Vector128.Equals(Vector128.Load(tags + 8) & masks, wanted) & Vector128.Create((ushort)0x100, 0x200, 0x400, 0x800, 0x1000, 0x2000, 0x4000, 0x8000);
            return AdvSimd.Arm64.AddAcross(low | high).ToScalar();
        }

        return Vector256.Equals(Vector256.Load(tags) & Vector256.Create(mask), Vector256.Create(tag)).ExtractMostSignificantBits();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Find32(ushort* tags, ushort tag, ushort mask)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            Vector128<ushort> masks128 = Vector128.Create(mask);
            Vector128<ushort> wanted128 = Vector128.Create(tag);
            Vector128<byte> bits = AdvSimd.Arm64.AddPairwise(Bits16(tags, wanted128, masks128), Bits16(tags + 16, wanted128, masks128));
            bits = AdvSimd.Arm64.AddPairwise(bits, bits);
            return AdvSimd.Arm64.AddPairwise(bits, bits).AsUInt32().ToScalar();
        }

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Find64(ushort* tags, ushort tag, ushort mask)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            Vector128<ushort> masks = Vector128.Create(mask);
            Vector128<ushort> wanted = Vector128.Create(tag);
            Vector128<byte> low = AdvSimd.Arm64.AddPairwise(Bits16(tags, wanted, masks), Bits16(tags + 16, wanted, masks));
            Vector128<byte> high = AdvSimd.Arm64.AddPairwise(Bits16(tags + 32, wanted, masks), Bits16(tags + 48, wanted, masks));
            low = AdvSimd.Arm64.AddPairwise(low, high);
            return AdvSimd.Arm64.AddPairwise(low, low).AsUInt64().ToScalar();
        }

        return Find32(tags, tag, mask) | (Find32(tags + 32, tag, mask) << 32);
    }

    /// <summary>
    /// The bit of each of sixteen entries, in a byte each, for pairwise additions to gather. Arm64 has no
    /// instruction for the most significant bits, and .NET narrows a <see cref="Vector256{T}"/> there one
    /// element at a time.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Bits16(ushort* tags, Vector128<ushort> wanted, Vector128<ushort> masks)
    {
        Vector128<ushort> low = Vector128.Equals(Vector128.Load(tags) & masks, wanted);
        Vector128<ushort> high = Vector128.Equals(Vector128.Load(tags + 8) & masks, wanted);
        return AdvSimd.Arm64.UnzipEven(low.AsByte(), high.AsByte()) & Vector128.Create(0x8040201008040201UL).AsByte();
    }
}
