using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using ArmCrc32 = System.Runtime.Intrinsics.Arm.Crc32;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// CRC-32 (ISO 3309, ITU-T V.42), the checksum of the gzip format: the reflected polynomial 0xEDB88320,
/// a register that starts at all ones and is inverted at the end. <see cref="Update"/> takes and returns
/// the finished value.
/// </summary>
/// <remarks>
/// On x64 the data is folded with carry-less multiplications (Gopal et al., "Fast CRC Computation for
/// Generic Polynomials Using PCLMULQDQ Instruction", Intel, 2009): 128 bits of data, <c>D</c> bits before
/// the next ones, move to them as <c>lo × (x^(D+32) mod P) ⊕ hi × (x^(D-32) mod P)</c>, the constants
/// bit-reflected and shifted left by one (<see cref="FoldConstant"/>). With VPCLMULQDQ, four 512-bit
/// accumulators fold 256 bytes at a time. On arm64 the CRC32X instruction, whose polynomial is this one,
/// takes 8 bytes at a time. Elsewhere, and for the ends, a table of 8 × 256 words takes 8 bytes at a time.
/// Every access goes through a span, bounds checked.
/// </remarks>
internal static class Crc32
{
    /// <summary>The checksum of no data.</summary>
    public const uint Initial = 0;

    /// <summary>Folding 128 bits by 512 (one 64-byte stride of four 128-bit accumulators): x^544, x^480.</summary>
    private const ulong K512Low = 0x154442BD4;
    private const ulong K512High = 0x1C6E41596;

    /// <summary>Folding 128 bits by 128: x^160, x^96.</summary>
    private const ulong K128Low = 0x1751997D0;
    private const ulong K128High = 0xCCAA009E;

    /// <summary>Folding 64 bits by 32 (x^64), for the last 64 bits.</summary>
    private const ulong K64 = 0x163CD6124;

    /// <summary>P' = the polynomial with its x^32 term, and μ = floor(x^64 / P), for Barrett's reduction.</summary>
    private const ulong Polynomial = 0x1DB710641;
    private const ulong Mu = 0x1F7011641;

    /// <summary>Folding 128 bits by 2048 (one 256-byte stride of four 512-bit accumulators): x^2080, x^2016.</summary>
    private const ulong K2048Low = 0x11542778A;
    private const ulong K2048High = 0x1322D1430;

    /// <summary>Folding 128 bits by 384: x^416, x^352.</summary>
    private const ulong K384Low = 0x3DB1ECDC;
    private const ulong K384High = 0x174359406;

    /// <summary>Folding 128 bits by 256: x^288, x^224.</summary>
    private const ulong K256Low = 0xF1DA05AA;
    private const ulong K256High = 0x15A546366;

    private static readonly uint[] Table = CreateTable();

    /// <summary>
    /// Whether the CRC folds 512 bits at a time: where the runtime has them accelerated, not on the
    /// processors it keeps at 256 bits, which slow down for them, though they support them.
    /// </summary>
    internal static bool Folds512Bits => Vector512.IsHardwareAccelerated && Pclmulqdq.V512.IsSupported && Avx512F.IsSupported;

    /// <summary>Returns the CRC-32 <paramref name="crc"/> continued over <paramref name="data"/>.</summary>
    public static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        uint register = ~crc;
        if (Pclmulqdq.IsSupported && Sse41.IsSupported && data.Length >= 64)
        {
            int folded = data.Length & ~15;
            if (Folds512Bits && folded >= 512)
            {
                folded = data.Length & ~63;
                register = Fold512(register, data[..folded]);
            }
            else
            {
                register = Fold128(register, data[..folded]);
            }

            data = data[folded..];
        }
        else if (ArmCrc32.Arm64.IsSupported)
        {
            while (data.Length >= 8)
            {
                register = ArmCrc32.Arm64.ComputeCrc32(register, BinaryPrimitives.ReadUInt64LittleEndian(data));
                data = data[8..];
            }
        }

        return ~Slices(register, data);
    }

    /// <summary>Eight bytes at a time through eight tables (slicing-by-8), then the last bytes one by one.</summary>
    private static uint Slices(uint register, ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<uint> table = Table;
        while (data.Length >= 8)
        {
            ulong word = BinaryPrimitives.ReadUInt64LittleEndian(data) ^ register;
            register = table[(7 * 256) + (int)(word & 0xFF)]
                ^ table[(6 * 256) + (int)((word >> 8) & 0xFF)]
                ^ table[(5 * 256) + (int)((word >> 16) & 0xFF)]
                ^ table[(4 * 256) + (int)((word >> 24) & 0xFF)]
                ^ table[(3 * 256) + (int)((word >> 32) & 0xFF)]
                ^ table[(2 * 256) + (int)((word >> 40) & 0xFF)]
                ^ table[(1 * 256) + (int)((word >> 48) & 0xFF)]
                ^ table[(int)(word >> 56)];
            data = data[8..];
        }

        foreach (byte value in data)
        {
            register = table[(int)((register ^ value) & 0xFF)] ^ (register >> 8);
        }

        return register;
    }

    /// <summary>The 16 bytes at <paramref name="offset"/>, as two 64-bit lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Load128(ReadOnlySpan<byte> data, int offset) => Vector128.Create(data[offset..]).AsUInt64();

    /// <summary>The 64 bytes at <paramref name="offset"/>, as eight 64-bit lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ulong> Load512(ReadOnlySpan<byte> data, int offset) => Vector512.Create(data[offset..]).AsUInt64();

    /// <summary>
    /// Folds a multiple of 16 bytes, at least 64, with 128-bit carry-less multiplications, and reduces
    /// the result to the 32-bit register.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static uint Fold128(uint register, ReadOnlySpan<byte> data)
    {
        Vector128<ulong> x1 = Load128(data, 0) ^ Vector128.CreateScalar(register).AsUInt64();
        Vector128<ulong> x2 = Load128(data, 16);
        Vector128<ulong> x3 = Load128(data, 32);
        Vector128<ulong> x4 = Load128(data, 48);
        int i = 64;

        // Against the start of the last step: near 2 GiB, i and a step are more than an int holds.
        Vector128<ulong> k = Vector128.Create(K512Low, K512High);
        for (; i <= data.Length - 64; i += 64)
        {
            x1 = Fold(x1, k) ^ Load128(data, i);
            x2 = Fold(x2, k) ^ Load128(data, i + 16);
            x3 = Fold(x3, k) ^ Load128(data, i + 32);
            x4 = Fold(x4, k) ^ Load128(data, i + 48);
        }

        k = Vector128.Create(K128Low, K128High);
        x1 = Fold(x1, k) ^ x2;
        x1 = Fold(x1, k) ^ x3;
        x1 = Fold(x1, k) ^ x4;
        for (; i <= data.Length - 16; i += 16)
        {
            x1 = Fold(x1, k) ^ Load128(data, i);
        }

        return Reduce(x1);
    }

    /// <summary>
    /// Folds a multiple of 64 bytes, at least 512, with 512-bit carry-less multiplications: four
    /// accumulators 256 bytes apart, then one, then its four lanes into one, reduced as
    /// <see cref="Fold128"/> reduces.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static uint Fold512(uint register, ReadOnlySpan<byte> data)
    {
        Vector512<ulong> x1 = Load512(data, 0) ^ Vector512.CreateScalar(register).AsUInt64();
        Vector512<ulong> x2 = Load512(data, 64);
        Vector512<ulong> x3 = Load512(data, 128);
        Vector512<ulong> x4 = Load512(data, 192);
        int i = 256;

        // Against the start of the last step, as in Fold128.
        Vector512<ulong> k = Vector512.Create(Vector128.Create(K2048Low, K2048High));
        for (; i <= data.Length - 256; i += 256)
        {
            x1 = Fold(x1, k) ^ Load512(data, i);
            x2 = Fold(x2, k) ^ Load512(data, i + 64);
            x3 = Fold(x3, k) ^ Load512(data, i + 128);
            x4 = Fold(x4, k) ^ Load512(data, i + 192);
        }

        k = Vector512.Create(Vector128.Create(K512Low, K512High));
        x1 = Fold(x1, k) ^ x2;
        x1 = Fold(x1, k) ^ x3;
        x1 = Fold(x1, k) ^ x4;
        for (; i <= data.Length - 64; i += 64)
        {
            x1 = Fold(x1, k) ^ Load512(data, i);
        }

        // The four lanes of x1 are 128-bit accumulators of consecutive 16-byte columns: fold the first
        // three onto the last, by 384, 256 and 128 bits.
        Vector128<ulong> lane0 = x1.GetLower().GetLower();
        Vector128<ulong> lane1 = x1.GetLower().GetUpper();
        Vector128<ulong> lane2 = x1.GetUpper().GetLower();
        Vector128<ulong> lane3 = x1.GetUpper().GetUpper();
        Vector128<ulong> folded = Fold(lane0, Vector128.Create(K384Low, K384High))
            ^ Fold(lane1, Vector128.Create(K256Low, K256High))
            ^ Fold(lane2, Vector128.Create(K128Low, K128High))
            ^ lane3;
        return Reduce(folded);
    }

    /// <summary>The low half times the low constant, the high half times the high one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Fold(Vector128<ulong> x, Vector128<ulong> k) =>
        Pclmulqdq.CarrylessMultiply(x, k, 0x00) ^ Pclmulqdq.CarrylessMultiply(x, k, 0x11);

    /// <inheritdoc cref="Fold(Vector128{ulong}, Vector128{ulong})"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ulong> Fold(Vector512<ulong> x, Vector512<ulong> k) =>
        Pclmulqdq.V512.CarrylessMultiply(x, k, 0x00) ^ Pclmulqdq.V512.CarrylessMultiply(x, k, 0x11);

    /// <summary>Reduces a 128-bit accumulator to the 32-bit register: 128 to 64 bits, 64 to 32, then Barrett.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Reduce(Vector128<ulong> x1)
    {
        Vector128<ulong> mask32 = Vector128.Create(0xFFFFFFFFUL);
        x1 = Sse2.ShiftRightLogical128BitLane(x1, 8) ^ Pclmulqdq.CarrylessMultiply(x1, Vector128.Create(K128Low, K128High), 0x10);
        x1 = Pclmulqdq.CarrylessMultiply(x1 & mask32, Vector128.CreateScalar(K64), 0x00) ^ Sse2.ShiftRightLogical128BitLane(x1, 4);
        Vector128<ulong> constants = Vector128.Create(Polynomial, Mu);
        Vector128<ulong> x2 = Pclmulqdq.CarrylessMultiply(x1 & mask32, constants, 0x10) & mask32;
        x2 = Pclmulqdq.CarrylessMultiply(x2, constants, 0x00);
        return (x1 ^ x2).AsUInt32().GetElement(1);
    }

    /// <summary>
    /// x^<paramref name="exponent"/> modulo the polynomial, bit-reflected over 32 bits and shifted left
    /// by one: the constant that moves 64 bits of data across exponent - 32 bits.
    /// </summary>
    internal static ulong FoldConstant(int exponent)
    {
        ulong remainder = 1;
        for (int i = 0; i < exponent; i++)
        {
            remainder <<= 1;
            if ((remainder & (1UL << 32)) != 0)
            {
                remainder ^= 0x104C11DB7;
            }
        }

        ulong reflected = 0;
        for (int i = 0; i < 32; i++)
        {
            if (((remainder >> i) & 1) != 0)
            {
                reflected |= 1UL << (31 - i);
            }
        }

        return reflected << 1;
    }

    private static uint[] CreateTable()
    {
        uint[] table = new uint[8 * 256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        for (int n = 0; n < 256; n++)
        {
            uint c = table[n];
            for (int t = 1; t < 8; t++)
            {
                c = table[(int)(c & 0xFF)] ^ (c >> 8);
                table[(t * 256) + n] = c;
            }
        }

        return table;
    }
}
