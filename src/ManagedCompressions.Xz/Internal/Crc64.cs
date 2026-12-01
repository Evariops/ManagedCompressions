using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Aes = System.Runtime.Intrinsics.Arm.Aes;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Xz.Internal;

/// <summary>
/// The CRC-64 of the <c>.xz</c> format: ECMA-182's polynomial, reflected (<c>0xC96C5795D7870F42</c>),
/// with all bits set at the start and flipped at the end, which is not
/// <c>System.IO.Hashing.Crc64</c>'s (ECMA-182 unreflected). Eight bytes a step through eight
/// tables.
/// </summary>
internal static unsafe class Crc64
{
    private const ulong Polynomial = 0xC96C5795D7870F42;

    /// <summary>The eight tables, one after the other: table k maps a byte to its CRC followed by k zero bytes.</summary>
    private static readonly ulong[] Tables = BuildTables();

    /// <summary>
    /// The CRC-64 of what <paramref name="crc"/> is the CRC of, followed by <paramref name="data"/>:
    /// <c>lzma_crc64</c>. Start from 0.
    /// </summary>
    public static ulong Append(ulong crc, ReadOnlySpan<byte> data)
    {
        ulong state = ~crc;
        if (data.Length >= FoldMin && (Pclmulqdq.IsSupported || Aes.IsSupported))
        {
            // Carry-less multiplications fold the data 64 bytes a step; the tables take the last 16 of
            // them, folded, and what is left after.
            int folded = Fold(state, data, out Vector128<ulong> rest);
            Span<byte> last = stackalloc byte[16];
            rest.AsByte().CopyTo(last);
            state = Tables8(0, last);
            data = data[folded..];
        }

        return ~Tables8(state, data);
    }

    /// <summary>The state after <paramref name="data"/>, eight bytes a step through the tables.</summary>
    private static ulong Tables8(ulong state, ReadOnlySpan<byte> data)
    {
        ref ulong table = ref MemoryMarshal.GetArrayDataReference(Tables);
        ref byte p = ref MemoryMarshal.GetReference(data);
        nint length = data.Length;
        nint i = 0;

        // SAFETY: each index into the tables is a byte plus k * 256, k < 8: within the 2048 entries.
        for (; length - i >= 8; i += 8)
        {
            state ^= Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, i));
            Bounds.Range(i, 8, data.Length);
            state = Unsafe.Add(ref table, (nint)(7 * 256 + (state & 0xFF)))
                ^ Unsafe.Add(ref table, (nint)(6 * 256 + ((state >> 8) & 0xFF)))
                ^ Unsafe.Add(ref table, (nint)(5 * 256 + ((state >> 16) & 0xFF)))
                ^ Unsafe.Add(ref table, (nint)(4 * 256 + ((state >> 24) & 0xFF)))
                ^ Unsafe.Add(ref table, (nint)(3 * 256 + ((state >> 32) & 0xFF)))
                ^ Unsafe.Add(ref table, (nint)(2 * 256 + ((state >> 40) & 0xFF)))
                ^ Unsafe.Add(ref table, (nint)(256 + ((state >> 48) & 0xFF)))
                ^ Unsafe.Add(ref table, (nint)(state >> 56));
        }

        for (; i < length; i++)
        {
            Bounds.Index(i, data.Length);
            state = Unsafe.Add(ref table, (nint)((state ^ Unsafe.Add(ref p, i)) & 0xFF)) ^ (state >> 8);
        }

        return state;
    }


    /// <summary>The least data folded by carry-less multiplications: below, the tables are as fast.</summary>
    private const int FoldMin = 128;

    /// <summary>
    /// The constants that fold 128 bits of data forward by 512, 384, 256 and 128 bits: for each, the
    /// remainders of x^(d + 63) and x^(d - 1) by the polynomial, reflected, which multiply the block's
    /// first and second 64 bits (a carry-less product of reflected operands carries one factor x).
    /// </summary>
    private static readonly Vector128<ulong> Fold512 = FoldConstants(512);
    private static readonly Vector128<ulong> Fold384 = FoldConstants(384);
    private static readonly Vector128<ulong> Fold256 = FoldConstants(256);
    private static readonly Vector128<ulong> Fold128 = FoldConstants(128);

    /// <summary>
    /// Folds <paramref name="data"/>, the state XORed into its first eight bytes, 64 bytes a step in four
    /// lanes, then 16: what it folded, and the 16 bytes congruent to it, whose CRC from a zero state is
    /// the state after it.
    /// </summary>
    private static int Fold(ulong state, ReadOnlySpan<byte> data, out Vector128<ulong> rest)
    {
        ref byte p = ref MemoryMarshal.GetReference(data);
        Vector128<ulong> x0 = Load(ref p, 0, data.Length) ^ Vector128.CreateScalar(state);
        Vector128<ulong> x1 = Load(ref p, 16, data.Length);
        Vector128<ulong> x2 = Load(ref p, 32, data.Length);
        Vector128<ulong> x3 = Load(ref p, 48, data.Length);
        int i = 64;
        for (; data.Length - i >= 64; i += 64)
        {
            x0 = Multiply(x0, Fold512) ^ Load(ref p, i, data.Length);
            x1 = Multiply(x1, Fold512) ^ Load(ref p, i + 16, data.Length);
            x2 = Multiply(x2, Fold512) ^ Load(ref p, i + 32, data.Length);
            x3 = Multiply(x3, Fold512) ^ Load(ref p, i + 48, data.Length);
        }

        Vector128<ulong> x = Multiply(x0, Fold384) ^ Multiply(x1, Fold256) ^ Multiply(x2, Fold128) ^ x3;
        for (; data.Length - i >= 16; i += 16)
        {
            x = Multiply(x, Fold128) ^ Load(ref p, i, data.Length);
        }

        rest = x;
        return i;
    }

    /// <summary>The block's first 64 bits times the constant's first, XORed with its second 64 bits times the constant's second.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Multiply(Vector128<ulong> block, Vector128<ulong> constants)
    {
        if (Pclmulqdq.IsSupported)
        {
            return Pclmulqdq.CarrylessMultiply(block, constants, 0x00) ^ Pclmulqdq.CarrylessMultiply(block, constants, 0x11);
        }

        return Aes.PolynomialMultiplyWideningLower(block.GetLower(), constants.GetLower())
            ^ Aes.PolynomialMultiplyWideningUpper(block, constants);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Load(ref byte p, int offset, int length)
    {
        Bounds.Range(offset, 16, length);
        return Vector128.LoadUnsafe(ref Unsafe.Add(ref p, offset)).AsUInt64();
    }

    private static Vector128<ulong> FoldConstants(int distance) =>
        Vector128.Create(ReflectedRemainder(distance + 63), ReflectedRemainder(distance - 1));

    /// <summary>x^<paramref name="power"/> modulo ECMA-182's polynomial, its bits reversed.</summary>
    private static ulong ReflectedRemainder(int power)
    {
        // The polynomial's terms under x^64, most significant first: the reflected one's bits reversed.
        const ulong Normal = 0x42F0E1EBA9EA3693;
        ulong remainder = 1;
        for (int i = 0; i < power; i++)
        {
            bool carry = (remainder >> 63) != 0;
            remainder <<= 1;
            if (carry)
            {
                remainder ^= Normal;
            }
        }

        ulong reflected = 0;
        for (int bit = 0; bit < 64; bit++)
        {
            reflected |= ((remainder >> bit) & 1) << (63 - bit);
        }

        return reflected;
    }
    private static ulong[] BuildTables()
    {
        ulong[] tables = new ulong[8 * 256];
        for (int b = 0; b < 256; b++)
        {
            ulong c = (ulong)b;
            for (int bit = 0; bit < 8; bit++)
            {
                c = (c & 1) != 0 ? (c >> 1) ^ Polynomial : c >> 1;
            }

            tables[b] = c;
        }

        for (int k = 1; k < 8; k++)
        {
            for (int b = 0; b < 256; b++)
            {
                ulong previous = tables[((k - 1) * 256) + b];
                tables[(k * 256) + b] = (previous >> 8) ^ tables[(int)(previous & 0xFF)];
            }
        }

        return tables;
    }
}
