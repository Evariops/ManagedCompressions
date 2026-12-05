using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// A node of a Huffman tree, zlib's <c>ct_data</c>: a frequency that becomes the code once the tree is
/// built, and a parent that becomes the code's length. The two pairs share their storage, as in zlib,
/// whose code relies on it (the guard <c>scan_tree</c> writes, the frequencies <c>build_tree</c> forces).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CtData
{
    /// <summary>The frequency, then the code.</summary>
    public ushort FreqCode;

    /// <summary>The parent node, then the code's length.</summary>
    public ushort DadLen;
}

/// <summary>
/// The fixed tables of zlib's trees.c (trees_tbl.h, which zlib generates with <c>tr_static_init</c>):
/// the fixed codes of RFC 1951, and the maps from match lengths and distances to their codes.
/// </summary>
internal static unsafe class DeflateTables
{
    public const int LengthCodes = 29;
    public const int Literals = 256;
    public const int LCodes = Literals + 1 + LengthCodes;
    public const int DCodes = 30;
    public const int BlCodes = 19;
    public const int HeapSize = (2 * LCodes) + 1;
    public const int MaxBits = 15;
    public const int MaxBlBits = 7;
    public const int EndBlock = 256;
    public const int Rep3To6 = 16;
    public const int RepZ3To10 = 17;
    public const int RepZ11To138 = 18;
    public const int DistCodeLength = 512;

    /// <summary>Extra bits of each length code.</summary>
    public static ReadOnlySpan<byte> ExtraLBits => [0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0];

    /// <summary>Extra bits of each distance code.</summary>
    public static ReadOnlySpan<byte> ExtraDBits => [0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13];

    /// <summary>Extra bits of each code-length code.</summary>
    public static ReadOnlySpan<byte> ExtraBlBits => [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 3, 7];

    /// <summary>The order in which the code-length code's lengths are sent.</summary>
    public static ReadOnlySpan<byte> BlOrder => [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];

    /// <summary>The fixed literal/length code, 288 codes (286 and 287 complete it).</summary>
    public static readonly CtData* StaticLTree;

    /// <summary>The fixed distance code: five bits each.</summary>
    public static readonly CtData* StaticDTree;

    /// <summary>The distance code of a distance less one: the first 256 directly, then by 128.</summary>
    public static readonly byte* DistCode;

    /// <summary>The length code of a match length less 3.</summary>
    public static readonly byte* LengthCode;

    /// <summary>The first length less 3 of each length code.</summary>
    public static readonly int* BaseLength;

    /// <summary>The first distance less 1 of each distance code.</summary>
    public static readonly int* BaseDist;

    /// <summary>The extra bits of the length codes and the distance codes, as ints.</summary>
    public static readonly int* ExtraLBitsInt;
    public static readonly int* ExtraDBitsInt;
    public static readonly int* ExtraBlBitsInt;

    static DeflateTables()
    {
        // One pinned block for them all, alive as long as the type.
        int bytes = ((LCodes + 2) * 4) + (DCodes * 4) + DistCodeLength + 256 + (LengthCodes * 4) + (DCodes * 4) + ((LengthCodes + DCodes + BlCodes) * 4);
        byte* block = (byte*)NativeMemory.AlignedAlloc((nuint)bytes, 64);
        new Span<byte>(block, bytes).Clear();
        StaticLTree = (CtData*)block;
        StaticDTree = StaticLTree + LCodes + 2;
        DistCode = (byte*)(StaticDTree + DCodes);
        LengthCode = DistCode + DistCodeLength;
        BaseLength = (int*)(LengthCode + 256);
        BaseDist = BaseLength + LengthCodes;
        ExtraLBitsInt = BaseDist + DCodes;
        ExtraDBitsInt = ExtraLBitsInt + LengthCodes;
        ExtraBlBitsInt = ExtraDBitsInt + DCodes;
        for (int i = 0; i < LengthCodes; i++)
        {
            ExtraLBitsInt[i] = ExtraLBits[i];
        }

        for (int i = 0; i < DCodes; i++)
        {
            ExtraDBitsInt[i] = ExtraDBits[i];
        }

        for (int i = 0; i < BlCodes; i++)
        {
            ExtraBlBitsInt[i] = ExtraBlBits[i];
        }

        // zlib's tr_static_init.
        int length = 0;
        int code;
        for (code = 0; code < LengthCodes - 1; code++)
        {
            BaseLength[code] = length;
            for (int n = 0; n < (1 << ExtraLBits[code]); n++)
            {
                LengthCode[length++] = (byte)code;
            }
        }

        // Length 258 has a code of its own, 285, which overwrites the last of 284's.
        LengthCode[length - 1] = (byte)code;
        BaseLength[LengthCodes - 1] = 0;

        int dist = 0;
        for (code = 0; code < 16; code++)
        {
            BaseDist[code] = dist;
            for (int n = 0; n < (1 << ExtraDBits[code]); n++)
            {
                DistCode[dist++] = (byte)code;
            }
        }

        dist >>= 7;
        for (; code < DCodes; code++)
        {
            BaseDist[code] = dist << 7;
            for (int n = 0; n < (1 << (ExtraDBits[code] - 7)); n++)
            {
                DistCode[256 + dist++] = (byte)code;
            }
        }

        ushort* blCount = stackalloc ushort[MaxBits + 1];
        new Span<ushort>(blCount, MaxBits + 1).Clear();
        int i2 = 0;
        while (i2 <= 143)
        {
            StaticLTree[i2++].DadLen = 8;
            blCount[8]++;
        }

        while (i2 <= 255)
        {
            StaticLTree[i2++].DadLen = 9;
            blCount[9]++;
        }

        while (i2 <= 279)
        {
            StaticLTree[i2++].DadLen = 7;
            blCount[7]++;
        }

        while (i2 <= 287)
        {
            StaticLTree[i2++].DadLen = 8;
            blCount[8]++;
        }

        GenCodes(StaticLTree, LCodes + 1, blCount);
        for (int n = 0; n < DCodes; n++)
        {
            StaticDTree[n].DadLen = 5;
            StaticDTree[n].FreqCode = BitReverse((uint)n, 5);
        }
    }

    /// <summary>The distance code of <paramref name="dist"/>, a distance less one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint DCode(uint dist) => dist < 256 ? DistCode[dist] : DistCode[256 + (dist >> 7)];

    /// <summary>The <paramref name="len"/> low bits of <paramref name="code"/>, reversed.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort BitReverse(uint code, int len) =>
        (ushort)((((uint)ReverseByte((byte)(code >> 8))) | ((uint)ReverseByte((byte)code) << 8)) >> (16 - len));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ReverseByte(byte b) => (byte)((((b * 0x80200802UL) & 0x0884422110UL) * 0x0101010101UL) >> 32);

    /// <summary>
    /// zlib's <c>gen_codes</c>: the codes of a tree whose lengths are set, from the count of codes of
    /// each length, reversed to be sent LSB first.
    /// </summary>
    public static void GenCodes(CtData* tree, int maxCode, ushort* blCount)
    {
        ushort* nextCode = stackalloc ushort[MaxBits + 1];
        uint code = 0;
        for (int bits = 1; bits <= MaxBits; bits++)
        {
            code = (code + blCount[bits - 1]) << 1;
            nextCode[bits] = (ushort)code;
        }

        for (int n = 0; n <= maxCode; n++)
        {
            int len = tree[n].DadLen;
            if (len == 0)
            {
                continue;
            }

            tree[n].FreqCode = BitReverse(nextCode[len]++, len);
        }
    }
}
