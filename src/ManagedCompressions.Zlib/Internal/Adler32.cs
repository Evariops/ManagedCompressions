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
/// within it, as zlib's cannot.
/// </remarks>
internal static unsafe class Adler32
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

    /// <summary>Returns the checksum <paramref name="adler"/> continued over <paramref name="length"/> bytes.</summary>
    public static uint Update(uint adler, byte* data, nint length)
    {
        uint s1 = adler & 0xFFFF;
        uint s2 = adler >> 16;
        if (length >= 64)
        {
            if (Avx512BW.IsSupported)
            {
                Blocks512(ref s1, ref s2, ref data, ref length);
            }
            else if (Avx2.IsSupported)
            {
                Blocks256(ref s1, ref s2, ref data, ref length);
            }
            else if (Vector128.IsHardwareAccelerated)
            {
                Blocks128(ref s1, ref s2, ref data, ref length);
            }
        }

        Scalar(ref s1, ref s2, data, length);
        return s1 | (s2 << 16);
    }

    /// <summary>The bytes one at a time, reduced every <see cref="NMax"/> bytes.</summary>
    private static void Scalar(ref uint s1, ref uint s2, byte* data, nint length)
    {
        uint a = s1;
        uint b = s2;
        while (length > 0)
        {
            nint n = length < NMax ? length : NMax;
            length -= n;
            while (n >= 8)
            {
                a += data[0]; b += a;
                a += data[1]; b += a;
                a += data[2]; b += a;
                a += data[3]; b += a;
                a += data[4]; b += a;
                a += data[5]; b += a;
                a += data[6]; b += a;
                a += data[7]; b += a;
                data += 8;
                n -= 8;
            }

            while (n > 0)
            {
                a += *data++;
                b += a;
                n--;
            }

            a %= Base;
            b %= Base;
        }

        s1 = a;
        s2 = b;
    }

    /// <summary>Chunks of 64 bytes with AVX-512BW, as many as the length holds; the rest is left.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Blocks512(ref uint s1, ref uint s2, ref byte* data, ref nint length)
    {
        // Weights 64 down to 1, for vpmaddubsw: unsigned bytes times signed bytes, summed in pairs.
        Vector512<sbyte> weights = Vector512.Create(
            (sbyte)64, 63, 62, 61, 60, 59, 58, 57, 56, 55, 54, 53, 52, 51, 50, 49,
            48, 47, 46, 45, 44, 43, 42, 41, 40, 39, 38, 37, 36, 35, 34, 33,
            32, 31, 30, 29, 28, 27, 26, 25, 24, 23, 22, 21, 20, 19, 18, 17,
            16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1);
        Vector512<short> ones = Vector512.Create((short)1);
        const int Block = NMax / 64 * 64;
        while (length >= 64)
        {
            nint n = length < Block ? length & ~(nint)63 : Block;
            length -= n;
            s2 += s1 * (uint)n;
            Vector512<uint> vs1 = Vector512<uint>.Zero;
            Vector512<uint> vs2 = Vector512<uint>.Zero;
            Vector512<uint> vps = Vector512<uint>.Zero;
            byte* end = data + n;
            do
            {
                Vector512<byte> bytes = Vector512.Load(data);
                vps += vs1;
                vs1 += Avx512BW.SumAbsoluteDifferences(bytes, Vector512<byte>.Zero).AsUInt32();
                vs2 += Avx512BW.MultiplyAddAdjacent(Avx512BW.MultiplyAddAdjacent(bytes, weights), ones).AsUInt32();
                data += 64;
            }
            while (data < end);

            s1 += Vector512.Sum(vs1);
            s2 += Vector512.Sum(vs2) + (Vector512.Sum(vps) << 6);
            s1 %= Base;
            s2 %= Base;
        }
    }

    /// <summary>Chunks of 32 bytes with AVX2, as many as the length holds; the rest is left.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Blocks256(ref uint s1, ref uint s2, ref byte* data, ref nint length)
    {
        Vector256<sbyte> weights = Vector256.Create(
            (sbyte)32, 31, 30, 29, 28, 27, 26, 25, 24, 23, 22, 21, 20, 19, 18, 17,
            16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1);
        Vector256<short> ones = Vector256.Create((short)1);
        const int Block = NMax / 32 * 32;
        while (length >= 32)
        {
            nint n = length < Block ? length & ~(nint)31 : Block;
            length -= n;
            s2 += s1 * (uint)n;
            Vector256<uint> vs1 = Vector256<uint>.Zero;
            Vector256<uint> vs2 = Vector256<uint>.Zero;
            Vector256<uint> vps = Vector256<uint>.Zero;
            byte* end = data + n;
            do
            {
                Vector256<byte> bytes = Vector256.Load(data);
                vps += vs1;
                vs1 += Avx2.SumAbsoluteDifferences(bytes, Vector256<byte>.Zero).AsUInt32();
                vs2 += Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(bytes, weights), ones).AsUInt32();
                data += 32;
            }
            while (data < end);

            s1 += Vector256.Sum(vs1);
            s2 += Vector256.Sum(vs2) + (Vector256.Sum(vps) << 5);
            s1 %= Base;
            s2 %= Base;
        }
    }

    /// <summary>
    /// Chunks of 16 bytes with the portable 128-bit operations (NEON, SSE2): the bytes widened to 16 bits,
    /// weighted (at most 255 × 16 + 255 × 8, which 16 bits hold), then widened to 32.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Blocks128(ref uint s1, ref uint s2, ref byte* data, ref nint length)
    {
        Vector128<ushort> weightsLow = Vector128.Create((ushort)16, 15, 14, 13, 12, 11, 10, 9);
        Vector128<ushort> weightsHigh = Vector128.Create((ushort)8, 7, 6, 5, 4, 3, 2, 1);
        const int Block = NMax / 16 * 16;
        while (length >= 16)
        {
            nint n = length < Block ? length & ~(nint)15 : Block;
            length -= n;
            s2 += s1 * (uint)n;
            Vector128<uint> vs1 = Vector128<uint>.Zero;
            Vector128<uint> vs2 = Vector128<uint>.Zero;
            Vector128<uint> vps = Vector128<uint>.Zero;
            byte* end = data + n;
            do
            {
                (Vector128<ushort> low, Vector128<ushort> high) = Vector128.Widen(Vector128.Load(data));
                vps += vs1;
                (Vector128<uint> sumLow, Vector128<uint> sumHigh) = Vector128.Widen(low + high);
                vs1 += sumLow + sumHigh;
                (Vector128<uint> weightedLow, Vector128<uint> weightedHigh) = Vector128.Widen((low * weightsLow) + (high * weightsHigh));
                vs2 += weightedLow + weightedHigh;
                data += 16;
            }
            while (data < end);

            s1 += Vector128.Sum(vs1);
            s2 += Vector128.Sum(vs2) + (Vector128.Sum(vps) << 4);
            s1 %= Base;
            s2 %= Base;
        }
    }
}
