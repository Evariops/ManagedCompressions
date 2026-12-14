using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// Adler-32 (RFC 1950), the checksum of the zlib format: two sums modulo 65521, <c>s1</c> of the bytes
/// and <c>s2</c> of the successive values of <c>s1</c>.
/// </summary>
/// <remarks>
/// The vector paths take a block of <c>n</c> bytes in chunks of <c>W</c>, and add the chunks' bytes to
/// <c>s1</c> and their bytes times <c>W - t</c> (<c>t</c> the byte's place in its chunk) to <c>s2</c>;
/// a third accumulator sums <c>s1</c> before each chunk, which <c>s2</c> takes times <c>W</c> at the end
/// of the block. A byte at <c>j W + t</c> of a block of <c>k</c> chunks is then counted
/// <c>W (k - 1 - j) + W - t = n - j W - t</c> times, as the definition counts it. A block is at most
/// <see cref="NMax"/> bytes, after which both sums are reduced: the lanes' 32-bit sums cannot overflow
/// within it. Every access goes through a span, bounds checked: the work of a chunk hides the check.
/// </remarks>
internal static class Adler32
{
    /// <summary>The modulus, the largest prime below 2^16.</summary>
    private const uint Base = 65521;

    /// <summary>
    /// The most bytes that can be added before a reduction without overflowing 32 bits: the largest n
    /// with 255 n (n + 1) / 2 + (n + 1) (Base - 1) &lt;= 2^32 - 1.
    /// </summary>
    private const int NMax = 5552;

    /// <summary>The checksum of no data: <c>s1 = 1</c>, <c>s2 = 0</c>.</summary>
    public const uint Initial = 1;

    /// <summary>
    /// Whether the checksum goes 512 bits at a time: where the runtime has them accelerated, not on the
    /// processors it keeps at 256 bits, which slow down for them, though they support them.
    /// </summary>
    internal static bool Takes512Bits => Vector512.IsHardwareAccelerated && Avx512BW.IsSupported;

    /// <summary>Returns the checksum <paramref name="adler"/> continued over <paramref name="data"/>.</summary>
    public static uint Update(uint adler, ReadOnlySpan<byte> data)
    {
        uint s1 = adler & 0xFFFF;
        uint s2 = adler >> 16;
        if (data.Length >= 64)
        {
            if (Takes512Bits)
            {
                data = data[Blocks512(ref s1, ref s2, data)..];
            }
            else if (Avx2.IsSupported)
            {
                data = data[Blocks256(ref s1, ref s2, data)..];
            }
            else if (Vector128.IsHardwareAccelerated)
            {
                data = data[Blocks128(ref s1, ref s2, data)..];
            }
        }

        Scalar(ref s1, ref s2, data);
        return s1 | (s2 << 16);
    }

    /// <summary>The bytes one at a time, reduced every <see cref="NMax"/> bytes.</summary>
    private static void Scalar(ref uint s1, ref uint s2, ReadOnlySpan<byte> data)
    {
        uint a = s1;
        uint b = s2;
        while (!data.IsEmpty)
        {
            ReadOnlySpan<byte> block = data.Length < NMax ? data : data[..NMax];
            data = data[block.Length..];
            while (block.Length >= 8)
            {
                a += block[0]; b += a;
                a += block[1]; b += a;
                a += block[2]; b += a;
                a += block[3]; b += a;
                a += block[4]; b += a;
                a += block[5]; b += a;
                a += block[6]; b += a;
                a += block[7]; b += a;
                block = block[8..];
            }

            foreach (byte value in block)
            {
                a += value;
                b += a;
            }

            a %= Base;
            b %= Base;
        }

        s1 = a;
        s2 = b;
    }

    /// <summary>Chunks of 64 bytes with AVX-512BW, as many as the data holds; returns how many bytes they took.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int Blocks512(ref uint s1, ref uint s2, ReadOnlySpan<byte> data)
    {
        int taken = 0;
        // Weights 64 down to 1, for vpmaddubsw: unsigned bytes times signed bytes, summed in pairs.
        Vector512<sbyte> weights = Vector512.Create(
            (sbyte)64, 63, 62, 61, 60, 59, 58, 57, 56, 55, 54, 53, 52, 51, 50, 49,
            48, 47, 46, 45, 44, 43, 42, 41, 40, 39, 38, 37, 36, 35, 34, 33,
            32, 31, 30, 29, 28, 27, 26, 25, 24, 23, 22, 21, 20, 19, 18, 17,
            16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1);
        Vector512<short> ones = Vector512.Create((short)1);
        const int Block = NMax / 64 * 64;
        while (data.Length >= 64)
        {
            int n = data.Length < Block ? data.Length & ~63 : Block;
            ReadOnlySpan<byte> block = data[..n];
            data = data[n..];
            taken += n;
            s2 += s1 * (uint)n;
            Vector512<uint> vs1 = Vector512<uint>.Zero;
            Vector512<uint> vs2 = Vector512<uint>.Zero;
            Vector512<uint> vps = Vector512<uint>.Zero;
            for (int i = 0; i < block.Length; i += 64)
            {
                Vector512<byte> bytes = Vector512.Create(block[i..]);
                vps += vs1;
                vs1 += Avx512BW.SumAbsoluteDifferences(bytes, Vector512<byte>.Zero).AsUInt32();
                vs2 += Avx512BW.MultiplyAddAdjacent(Avx512BW.MultiplyAddAdjacent(bytes, weights), ones).AsUInt32();
            }

            s1 += Vector512.Sum(vs1);
            s2 += Vector512.Sum(vs2) + (Vector512.Sum(vps) << 6);
            s1 %= Base;
            s2 %= Base;
        }

        return taken;
    }

    /// <summary>Chunks of 32 bytes with AVX2, as many as the data holds; returns how many bytes they took.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int Blocks256(ref uint s1, ref uint s2, ReadOnlySpan<byte> data)
    {
        int taken = 0;
        Vector256<sbyte> weights = Vector256.Create(
            (sbyte)32, 31, 30, 29, 28, 27, 26, 25, 24, 23, 22, 21, 20, 19, 18, 17,
            16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1);
        Vector256<short> ones = Vector256.Create((short)1);
        const int Block = NMax / 32 * 32;
        while (data.Length >= 32)
        {
            int n = data.Length < Block ? data.Length & ~31 : Block;
            ReadOnlySpan<byte> block = data[..n];
            data = data[n..];
            taken += n;
            s2 += s1 * (uint)n;
            Vector256<uint> vs1 = Vector256<uint>.Zero;
            Vector256<uint> vs2 = Vector256<uint>.Zero;
            Vector256<uint> vps = Vector256<uint>.Zero;
            for (int i = 0; i < block.Length; i += 32)
            {
                Vector256<byte> bytes = Vector256.Create(block[i..]);
                vps += vs1;
                vs1 += Avx2.SumAbsoluteDifferences(bytes, Vector256<byte>.Zero).AsUInt32();
                vs2 += Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(bytes, weights), ones).AsUInt32();
            }

            s1 += Vector256.Sum(vs1);
            s2 += Vector256.Sum(vs2) + (Vector256.Sum(vps) << 5);
            s1 %= Base;
            s2 %= Base;
        }

        return taken;
    }

    /// <summary>
    /// Chunks of 16 bytes with the portable 128-bit operations (NEON, SSE2): the bytes widened to 16 bits,
    /// weighted (at most 255 × 16 + 255 × 8, which 16 bits hold), then widened to 32; returns how many bytes they took.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int Blocks128(ref uint s1, ref uint s2, ReadOnlySpan<byte> data)
    {
        int taken = 0;
        Vector128<ushort> weightsLow = Vector128.Create((ushort)16, 15, 14, 13, 12, 11, 10, 9);
        Vector128<ushort> weightsHigh = Vector128.Create((ushort)8, 7, 6, 5, 4, 3, 2, 1);
        const int Block = NMax / 16 * 16;
        while (data.Length >= 16)
        {
            int n = data.Length < Block ? data.Length & ~15 : Block;
            ReadOnlySpan<byte> block = data[..n];
            data = data[n..];
            taken += n;
            s2 += s1 * (uint)n;
            Vector128<uint> vs1 = Vector128<uint>.Zero;
            Vector128<uint> vs2 = Vector128<uint>.Zero;
            Vector128<uint> vps = Vector128<uint>.Zero;
            for (int i = 0; i < block.Length; i += 16)
            {
                (Vector128<ushort> low, Vector128<ushort> high) = Vector128.Widen(Vector128.Create(block[i..]));
                vps += vs1;
                (Vector128<uint> sumLow, Vector128<uint> sumHigh) = Vector128.Widen(low + high);
                vs1 += sumLow + sumHigh;
                (Vector128<uint> weightedLow, Vector128<uint> weightedHigh) = Vector128.Widen((low * weightsLow) + (high * weightsHigh));
                vs2 += weightedLow + weightedHigh;
            }

            s1 += Vector128.Sum(vs1);
            s2 += Vector128.Sum(vs2) + (Vector128.Sum(vps) << 4);
            s1 %= Base;
            s2 %= Base;
        }

        return taken;
    }
}
