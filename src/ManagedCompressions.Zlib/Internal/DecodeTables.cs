using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// The decode tables of the inflaters: a root table indexed by the next bits of the stream, LSB first,
/// whose entries give the symbol and how many bits it takes, and subtables for the codes longer than
/// the root. Built from code lengths, with the checks of zlib-ng's <c>zng_inflate_table</c>.
/// </summary>
/// <remarks>
/// <para>
/// An entry is a 32-bit word. Bits 0–7 are the bits the entry consumes, extra bits included for a
/// length or a distance, so that one shift moves past it; bits 8–11 are the code's own length, below
/// which the extra bits start.
/// </para>
/// <list type="bullet">
/// <item><b>Literal</b> (literal/length tables): bit 31 set, the byte in bits 16–23.</item>
/// <item><b>Length</b> and <b>distance</b>: bits 31, 15 clear, the base value in bits 16–30.</item>
/// <item><b>Exceptional</b>, bit 15 set: a <b>subtable</b> pointer (bit 14; its start in bits 16–30, its
/// index bits in 8–11, the root bits in 0–7), the <b>end of block</b> (bit 13), or an <b>invalid</b>
/// code (bit 12), whose bits 0–7 are the bits zlib-ng reads before it reports the code: a decoder that
/// has fewer reports the end of its input instead, as zlib-ng does.</item>
/// </list>
/// <para>
/// zlib-ng refuses an over-subscribed code, and an incomplete one except a literal/length or distance
/// code whose longest code has one bit (a single code of one bit), or a distance code with no codes at
/// all: the codes that are missing then decode as invalid codes of one bit. A code length code with
/// no codes at all is accepted too, and every one of its codes is a length of 0 in one bit.
/// </para>
/// </remarks>
internal static unsafe class DecodeTables
{
    public const int LiteralBits = 11;
    public const int DistanceBits = 8;
    public const int CodeLengthBits = 7;

    /// <summary>The most entries a literal/length table takes: zlib's <c>enough 288 11 15</c>.</summary>
    public const int LiteralEnough = 2342;

    /// <summary>The most entries a distance table takes: <c>enough 32 8 15</c>.</summary>
    public const int DistanceEnough = 402;

    public const uint LiteralFlag = 1u << 31;
    public const uint ExceptionalFlag = 1u << 15;
    public const uint SubtableFlag = 1u << 14;
    public const uint EndOfBlockFlag = 1u << 13;
    public const uint InvalidFlag = 1u << 12;

    /// <summary>The base length of each length symbol (257 + i), and its extra bits.</summary>
    public static ReadOnlySpan<ushort> LengthBase =>
    [
        3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258,
    ];

    public static ReadOnlySpan<byte> LengthExtra =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0,
    ];

    /// <summary>The base distance of each distance symbol, and its extra bits.</summary>
    public static ReadOnlySpan<ushort> DistanceBase =>
    [
        1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073,
        4097, 6145, 8193, 12289, 16385, 24577,
    ];

    public static ReadOnlySpan<byte> DistanceExtra =>
    [
        0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13,
    ];

    /// <summary>The order in which a dynamic block lists the code length code's lengths.</summary>
    public static ReadOnlySpan<byte> CodeLengthOrder => [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];

    /// <summary>The kind of code a table decodes, as zlib-ng's <c>codetype</c>.</summary>
    public enum Kind
    {
        CodeLengths,
        LiteralLengths,
        Distances,
    }

    /// <summary>
    /// Checks the code lengths as zlib-ng does, and builds the table: false for a set zlib-ng refuses.
    /// </summary>
    /// <param name="lengths">The code length of each symbol, 0 for none.</param>
    /// <param name="count">How many symbols the code has.</param>
    /// <param name="kind">What the code decodes, for its entries and for the incomplete codes it allows.</param>
    /// <param name="table">Where the root table and the subtables go.</param>
    public static bool Build(byte* lengths, int count, Kind kind, uint* table)
    {
        int rootBits = kind switch
        {
            Kind.CodeLengths => CodeLengthBits,
            Kind.LiteralLengths => LiteralBits,
            _ => DistanceBits,
        };
        int rootSize = 1 << rootBits;

        ushort* lengthCount = stackalloc ushort[16];
        new Span<ushort>(lengthCount, 16).Clear();
        for (int symbol = 0; symbol < count; symbol++)
        {
            Bounds.Index(lengths[symbol], 16);
            lengthCount[lengths[symbol]]++;
        }

        int max = 15;
        while (max >= 1 && lengthCount[max] == 0)
        {
            max--;
        }

        if (max == 0)
        {
            // No symbols at all: zlib-ng builds a table of invalid codes of one bit, which a code length
            // code reads as lengths of 0 (it looks at the value alone) and the others report.
            uint none = kind == Kind.CodeLengths ? 1u : ExceptionalFlag | InvalidFlag | (1u << 8) | 1u;
            new Span<uint>(table, rootSize).Fill(none);
            return true;
        }

        int left = 1;
        for (int length = 1; length <= 15; length++)
        {
            left <<= 1;
            left -= lengthCount[length];
            if (left < 0)
            {
                return false;
            }
        }

        if (left > 0 && (kind == Kind.CodeLengths || max != 1))
        {
            return false;
        }

        if (left > 0)
        {
            // A single code of one bit: the other one-bit code is invalid, and zlib-ng reads its one bit.
            new Span<uint>(table, rootSize).Fill(ExceptionalFlag | InvalidFlag | (1u << 8) | 1u);
        }

        // The symbols sorted by code length, then by value: the canonical order of RFC 1951.
        ushort* offsets = stackalloc ushort[17];
        offsets[1] = 0;
        for (int length = 1; length < 16; length++)
        {
            offsets[length + 1] = (ushort)(offsets[length] + lengthCount[length]);
        }

        ushort* sorted = stackalloc ushort[288];
        for (int symbol = 0; symbol < count; symbol++)
        {
            int length = lengths[symbol];
            if (length != 0)
            {
                Bounds.Index(offsets[length], 288);
                sorted[offsets[length]++] = (ushort)symbol;
            }
        }

        // Walk the codes in canonical order, MSB-first values that increase by one and double when the
        // length grows; the stream holds them LSB first, so a table index is the value reversed.
        int index = 0;
        uint code = 0;
        int rootMask = rootSize - 1;
        int nextSubtable = rootSize;
        int subtablePrefix = -1;
        int subtableStart = 0;
        int subtableBits = 0;
        for (int length = 1; length <= max; length++)
        {
            for (int n = lengthCount[length]; n > 0; n--, index++, code++)
            {
                uint symbol = sorted[index];
                uint reversed = Reverse(code, length);
                if (length <= rootBits)
                {
                    uint entry = Entry(kind, symbol, length);
                    for (int i = (int)reversed; i < rootSize; i += 1 << length)
                    {
                        table[i] = entry;
                    }

                    continue;
                }

                int prefix = (int)(reversed & (uint)rootMask);
                if (prefix != subtablePrefix)
                {
                    // A new subtable, as large as the longest code that shares the prefix needs. The codes
                    // that share it are the next ones in canonical order: count down the remaining codes at
                    // each length, as zlib's inflate_table does, until they fill the subtable.
                    subtablePrefix = prefix;
                    subtableStart = nextSubtable;
                    subtableBits = length - rootBits;
                    int room = (1 << subtableBits) - n;
                    while (room > 0 && subtableBits + rootBits < max)
                    {
                        subtableBits++;
                        room = (room << 1) - lengthCount[subtableBits + rootBits];
                    }

                    nextSubtable += 1 << subtableBits;
                    Debug.Assert(nextSubtable <= (kind == Kind.LiteralLengths ? LiteralEnough : DistanceEnough), "a subtable within the table's size");
                    table[prefix] = ExceptionalFlag | SubtableFlag | ((uint)subtableStart << 16) | ((uint)subtableBits << 8) | (uint)rootBits;
                }

                uint subEntry = Entry(kind, symbol, length - rootBits);
                int subtableSize = 1 << subtableBits;
                for (int i = (int)(reversed >> rootBits); i < subtableSize; i += 1 << (length - rootBits))
                {
                    Bounds.Index(subtableStart + i, kind == Kind.LiteralLengths ? LiteralEnough : DistanceEnough);
                    table[subtableStart + i] = subEntry;
                }
            }

            code <<= 1;
        }

        return true;
    }

    /// <summary>The entry of a symbol whose code (or the part of it a subtable decodes) has <paramref name="length"/> bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Entry(Kind kind, uint symbol, int length)
    {
        switch (kind)
        {
            case Kind.CodeLengths:
                return (symbol << 16) | (uint)length;
            case Kind.LiteralLengths:
                if (symbol < 256)
                {
                    return LiteralFlag | (symbol << 16) | ((uint)length << 8) | (uint)length;
                }

                if (symbol == 256)
                {
                    return ExceptionalFlag | EndOfBlockFlag | ((uint)length << 8) | (uint)length;
                }

                if (symbol >= 286)
                {
                    // 286 and 287 have codes in the fixed code only; zlib-ng reports them once read.
                    return ExceptionalFlag | InvalidFlag | ((uint)length << 8) | (uint)length;
                }

                return ((uint)LengthBase[(int)symbol - 257] << 16) | ((uint)length << 8) | (uint)(length + LengthExtra[(int)symbol - 257]);
            default:
                if (symbol >= 30)
                {
                    return ExceptionalFlag | InvalidFlag | ((uint)length << 8) | (uint)length;
                }

                return ((uint)DistanceBase[(int)symbol] << 16) | ((uint)length << 8) | (uint)(length + DistanceExtra[(int)symbol]);
        }
    }

    /// <summary>The low <paramref name="length"/> bits of <paramref name="code"/>, in reverse order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Reverse(uint code, int length)
    {
        uint reversed = 0;
        for (int i = 0; i < length; i++)
        {
            reversed = (reversed << 1) | ((code >> i) & 1);
        }

        return reversed;
    }

    /// <summary>The literal/length table of the fixed code (RFC 1951, 3.2.6), built once.</summary>
    public static readonly uint[] FixedLiterals = BuildFixed(Kind.LiteralLengths);

    /// <summary>The distance table of the fixed code.</summary>
    public static readonly uint[] FixedDistances = BuildFixed(Kind.Distances);

    private static uint[] BuildFixed(Kind kind)
    {
        byte* lengths = stackalloc byte[288];
        int count;
        if (kind == Kind.LiteralLengths)
        {
            count = 288;
            for (int i = 0; i < 144; i++) lengths[i] = 8;
            for (int i = 144; i < 256; i++) lengths[i] = 9;
            for (int i = 256; i < 280; i++) lengths[i] = 7;
            for (int i = 280; i < 288; i++) lengths[i] = 8;
        }
        else
        {
            count = 32;
            for (int i = 0; i < 32; i++) lengths[i] = 5;
        }

        uint[] table = GC.AllocateArray<uint>(kind == Kind.LiteralLengths ? LiteralEnough : DistanceEnough, pinned: true);
        fixed (uint* t = table)
        {
            bool built = Build(lengths, count, kind, t);
            Debug.Assert(built, "the fixed codes are complete");
        }

        return table;
    }
}
