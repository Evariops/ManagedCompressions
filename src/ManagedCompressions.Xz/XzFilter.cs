using System;
using ManagedCompressions.Xz.Internal;

namespace ManagedCompressions.Xz;

/// <summary>
/// A filter before LZMA2: one of the branch filters (BCJ), which make the addresses of a processor's
/// calls and jumps absolute so that they repeat, or the delta filter, which stores each byte as the
/// difference with one a distance before it. Both make some data compress better: executables of
/// their processor, and tables of fixed-size samples, such as uncompressed audio or images.
/// </summary>
public sealed class XzFilter
{
    private XzFilter(ulong id, uint value)
    {
        Id = id;
        Value = value;
    }

    /// <summary>The filter's ID in the format.</summary>
    internal ulong Id { get; }

    /// <summary>The branch filter's start offset, or the delta distance.</summary>
    internal uint Value { get; }

    /// <summary>x86 and x86-64 code: the <c>x86</c> filter (<c>--x86</c>).</summary>
    public static XzFilter X86(uint startOffset = 0) => Branch(FilterId.X86, startOffset);

    /// <summary>Big-endian PowerPC code (<c>--powerpc</c>).</summary>
    /// <exception cref="ArgumentException"><paramref name="startOffset"/> is not a multiple of 4.</exception>
    public static XzFilter PowerPC(uint startOffset = 0) => Branch(FilterId.PowerPC, startOffset);

    /// <summary>Itanium code (<c>--ia64</c>).</summary>
    /// <exception cref="ArgumentException"><paramref name="startOffset"/> is not a multiple of 16.</exception>
    public static XzFilter IA64(uint startOffset = 0) => Branch(FilterId.IA64, startOffset);

    /// <summary>32-bit ARM code (<c>--arm</c>).</summary>
    /// <exception cref="ArgumentException"><paramref name="startOffset"/> is not a multiple of 4.</exception>
    public static XzFilter Arm(uint startOffset = 0) => Branch(FilterId.Arm, startOffset);

    /// <summary>ARM Thumb code (<c>--armthumb</c>).</summary>
    /// <exception cref="ArgumentException"><paramref name="startOffset"/> is not a multiple of 2.</exception>
    public static XzFilter ArmThumb(uint startOffset = 0) => Branch(FilterId.ArmThumb, startOffset);

    /// <summary>SPARC code (<c>--sparc</c>).</summary>
    /// <exception cref="ArgumentException"><paramref name="startOffset"/> is not a multiple of 4.</exception>
    public static XzFilter Sparc(uint startOffset = 0) => Branch(FilterId.Sparc, startOffset);

    /// <summary>ARM64 code (<c>--arm64</c>).</summary>
    /// <exception cref="ArgumentException"><paramref name="startOffset"/> is not a multiple of 4.</exception>
    public static XzFilter Arm64(uint startOffset = 0) => Branch(FilterId.Arm64, startOffset);

    /// <summary>RISC-V code (<c>--riscv</c>).</summary>
    /// <exception cref="ArgumentException"><paramref name="startOffset"/> is not a multiple of 2.</exception>
    public static XzFilter RiscV(uint startOffset = 0) => Branch(FilterId.RiscV, startOffset);

    /// <summary>The delta filter, with a distance of 1 to 256 bytes (<c>--delta=dist=</c>).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="distance"/> is not 1 to 256.</exception>
    public static XzFilter Delta(int distance)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(distance, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(distance, 256);
        return new XzFilter(FilterId.Delta, (uint)distance);
    }

    /// <summary>The filter's properties in a block header: none or 4 bytes for a branch filter, 1 for delta.</summary>
    internal int PropertiesSize => Id == FilterId.Delta ? 1 : Value == 0 ? 0 : 4;

    private static XzFilter Branch(ulong id, uint startOffset) => (startOffset & (FilterId.Alignment(id) - 1)) == 0
        ? new XzFilter(id, startOffset)
        : throw new ArgumentException($"The start offset must be a multiple of {FilterId.Alignment(id)}.", nameof(startOffset));
}
