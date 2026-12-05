using System;
using System.Diagnostics;
using System.Numerics;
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
    /// <remarks>
    /// As libdeflate's <c>build_decode_table</c>: the codes are walked in canonical order with their
    /// values kept bit-reversed, the order the stream holds them in, and incremented as such; the root
    /// table starts as large as the shortest code needs, takes one entry per code, and doubles, a copy
    /// of itself, each time the length grows, so that a short code's entry is repeated by copies rather
    /// than written once for each index it covers.
    /// </remarks>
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

        ReadOnlySpan<uint> results = kind switch
        {
            Kind.CodeLengths => CodeLengthResults,
            Kind.LiteralLengths => LiteralResults,
            _ => DistanceResults,
        };

        if (left > 0)
        {
            // A single code of one bit, 0: the other one-bit code is invalid, and zlib-ng reads its one bit.
            int single = 0;
            while (lengths[single] == 0)
            {
                single++;
            }

            uint entry = results[single] + (1u << 8) + 1u;
            for (int i = 0; i < rootSize; i += 2)
            {
                table[i] = entry;
                table[i + 1] = ExceptionalFlag | InvalidFlag | (1u << 8) | 1u;
            }

            return true;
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

        // The codes no longer than the root. The code is complete: its last code is all ones, at the
        // longest length, and every index of the root table is that of a code or of a subtable.
        ushort* next = sorted;
        uint codeword = 0;
        int len = 1;
        while (lengthCount[len] == 0)
        {
            len++;
        }

        int remaining = lengthCount[len];
        uint tableEnd = 1u << len;
        while (len <= rootBits)
        {
            uint lengthBits = ((uint)len << 8) | (uint)len;
            do
            {
                Bounds.Index((int)codeword, rootSize);
                table[codeword] = results[*next++] + lengthBits;
                if (codeword == tableEnd - 1)
                {
                    for (; len < rootBits; len++)
                    {
                        new Span<uint>(table, (int)tableEnd).CopyTo(new Span<uint>(table + tableEnd, (int)tableEnd));
                        tableEnd <<= 1;
                    }

                    return true;
                }

                codeword = NextCodeword(codeword, tableEnd);
            }
            while (--remaining != 0);

            do
            {
                if (++len <= rootBits)
                {
                    new Span<uint>(table, (int)tableEnd).CopyTo(new Span<uint>(table + tableEnd, (int)tableEnd));
                    tableEnd <<= 1;
                }
            }
            while ((remaining = lengthCount[len]) == 0);
        }

        // The longer codes, in subtables. A subtable is as large as the longest code that shares its
        // prefix needs: the codes that share it are the next ones in canonical order, counted at each
        // length, as zlib's inflate_table does, until they fill it.
        uint rootMask = (uint)rootSize - 1;
        uint subtablePrefix = uint.MaxValue;
        uint subtableStart = 0;
        tableEnd = (uint)rootSize;
        for (;;)
        {
            if ((codeword & rootMask) != subtablePrefix)
            {
                subtablePrefix = codeword & rootMask;
                subtableStart = tableEnd;
                int subtableBits = len - rootBits;
                int used = remaining;
                while (used < 1 << subtableBits)
                {
                    subtableBits++;
                    used = (used << 1) + lengthCount[rootBits + subtableBits];
                }

                tableEnd = subtableStart + (1u << subtableBits);
                Debug.Assert(tableEnd <= (kind == Kind.LiteralLengths ? LiteralEnough : DistanceEnough), "a subtable within the table's size");
                table[subtablePrefix] = ExceptionalFlag | SubtableFlag | (subtableStart << 16) | ((uint)subtableBits << 8) | (uint)rootBits;
            }

            int subLength = len - rootBits;
            uint entry = results[*next++] + ((uint)subLength << 8) + (uint)subLength;
            uint i = subtableStart + (codeword >> rootBits);
            do
            {
                Bounds.Index((int)i, kind == Kind.LiteralLengths ? LiteralEnough : DistanceEnough);
                table[i] = entry;
                i += 1u << subLength;
            }
            while (i < tableEnd);

            uint all = (1u << len) - 1;
            if (codeword == all)
            {
                return true;
            }

            codeword = NextCodeword(codeword, all + 1);
            remaining--;
            while (remaining == 0)
            {
                remaining = lengthCount[++len];
            }
        }
    }

    /// <summary>
    /// The next code in canonical order, as the stream holds it (bit-reversed), the code's length
    /// <c>log2(size)</c>: the highest 0 bit is set and the ones above it cleared. A longer next code
    /// takes zeros at its end, its high bits reversed: nothing changes.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint NextCodeword(uint codeword, uint size)
    {
        uint bit = 1u << BitOperations.Log2(codeword ^ (size - 1));
        return (codeword & (bit - 1)) | bit;
    }

    /// <summary>
    /// The entry of each symbol without its lengths, which <see cref="Build"/> adds: bits 0–7 the code's
    /// length (and for a length or a distance its extra bits, which this holds), bits 8–11 the code's.
    /// </summary>
    private static readonly uint[] LiteralResults = Results(Kind.LiteralLengths, 288);

    private static readonly uint[] DistanceResults = Results(Kind.Distances, 32);

    private static readonly uint[] CodeLengthResults = Results(Kind.CodeLengths, 19);

    private static uint[] Results(Kind kind, int count)
    {
        uint[] results = new uint[count];
        for (uint symbol = 0; symbol < count; symbol++)
        {
            results[symbol] = kind switch
            {
                Kind.CodeLengths => symbol << 16,
                Kind.LiteralLengths when symbol < 256 => LiteralFlag | (symbol << 16),
                Kind.LiteralLengths when symbol == 256 => ExceptionalFlag | EndOfBlockFlag,

                // 286 and 287 have codes in the fixed code only, and distances 30 and 31: zlib-ng reports
                // them once read.
                Kind.LiteralLengths when symbol >= 286 => ExceptionalFlag | InvalidFlag,
                Kind.LiteralLengths => ((uint)LengthBase[(int)symbol - 257] << 16) | LengthExtra[(int)symbol - 257],
                _ when symbol >= 30 => ExceptionalFlag | InvalidFlag,
                _ => ((uint)DistanceBase[(int)symbol] << 16) | DistanceExtra[(int)symbol],
            };
        }

        return results;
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
