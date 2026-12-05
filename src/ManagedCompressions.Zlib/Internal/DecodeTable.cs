using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// The tables that decode DEFLATE's prefix codes (RFC 1951, 3.2.2): a root table indexed by the next
/// <c>root</c> bits of the stream, and for the codes longer than that, subtables indexed by the bits
/// that follow.
/// </summary>
/// <remarks>
/// <para>
/// The stream holds a code's first bit in the lowest bit of the next bits, so a code of length
/// <c>n</c> is found at the root index made of its bits reversed, and at every index that adds higher
/// bits to them: <c>2^(root - n)</c> entries, <c>2^n</c> apart.
/// </para>
/// <para>
/// A code longer than the root leaves, at the root index its first <c>root</c> bits make, a link to a
/// subtable indexed by the bits that follow, all of a table's subtables of one size,
/// <c>2^(max - root)</c> entries for the longest code's length <c>max</c>: the codes that share those
/// first bits are all in it, each <c>2^(max - n)</c> times. A subtable entry holds the code's whole
/// length, so that a link consumes nothing and the entry it leads to consumes everything, as a root
/// entry does. A subtable takes at least two codes (the code is complete, so the bits after a prefix
/// that one long code takes are taken by another too): a table holds at most
/// <c>2^root + floor(symbols / 2) × 2^(15 - root)</c> entries.
/// </para>
/// <para>
/// A root is always indexed by its full number of bits, a constant the decoders mask with: a code whose
/// codes are shorter fills the entries its codes need, then copies them onto the rest.
/// </para>
/// <para>
/// An entry is 32 bits:
/// </para>
/// <list type="bullet">
/// <item>bits 0 to 5: the bits it consumes, its code's and, for a length or a distance, the extra bits
/// that follow (<see cref="Consumed"/>), so that one shift moves past both; a link consumes none;
/// bits 6 and 7 are clear, so that a 64-bit shift by the whole entry, which takes its low six bits,
/// is that shift, and the low byte is the count;</item>
/// <item>bits 8 to 11: the code's length, the first of the extra bits (<see cref="CodeLength"/>);</item>
/// <item>bit 31: a literal, whose byte is in bits 16 to 23 (<see cref="LiteralFlag"/>);</item>
/// <item>bit 15 clear otherwise: a length or a distance, whose base is in bits 16 to 30, or, in a
/// code length table, the code length symbol, 0 to 18;</item>
/// <item>bit 15 set: an end of block (bit 13), a link (bit 14), whose subtable starts at bits 16 to 30,
/// or a code that decodes nothing (bit 12): the second half of an incomplete code, or a symbol that only
/// the fixed code has a code for (286, 287, distances 30 and 31).</item>
/// </list>
/// </remarks>
internal static class DecodeTable
{
    /// <summary>The longest code DEFLATE allows.</summary>
    public const int MaxCodeLength = 15;

    /// <summary>The root of the literal/length tables, which every code of the fixed code fits.</summary>
    public const int LiteralRootBits = 10;

    /// <summary>The root of the distance tables.</summary>
    public const int DistanceRootBits = 8;

    /// <summary>The root of the code length tables: their codes are 7 bits at most, no subtables.</summary>
    public const int CodeLengthRootBits = 7;

    /// <summary>The literal/length symbols: 256 literals, the end of block, 29 lengths, and two the fixed code alone codes.</summary>
    public const int LiteralSymbols = 288;

    /// <summary>The distance symbols: 30, and two the fixed code alone codes.</summary>
    public const int DistanceSymbols = 32;

    /// <summary>The code length symbols: lengths 0 to 15, and the three repeats.</summary>
    public const int CodeLengthSymbols = 19;

    /// <summary>The entries a literal/length table may take: see the remarks.</summary>
    public const int LiteralTableSize = (1 << LiteralRootBits) + (LiteralSymbols / 2 << (MaxCodeLength - LiteralRootBits));

    /// <summary>The entries a distance table may take.</summary>
    public const int DistanceTableSize = (1 << DistanceRootBits) + (DistanceSymbols / 2 << (MaxCodeLength - DistanceRootBits));

    /// <summary>The entries a code length table takes.</summary>
    public const int CodeLengthTableSize = 1 << CodeLengthRootBits;

    public const uint LiteralFlag = 1u << 31;
    public const uint SpecialFlag = 1u << 15;
    public const uint LinkFlag = 1u << 14;
    public const uint EndOfBlockFlag = 1u << 13;
    public const uint NothingFlag = 1u << 12;

    /// <summary>The bits an entry consumes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Consumed(uint entry) => (int)(entry & 0x3F);

    /// <summary>The length of an entry's code, below its extra bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CodeLength(uint entry) => (int)((entry >> 8) & 0xF);

    /// <summary>An entry's value: its byte, base, symbol or subtable.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Value(uint entry) => (entry >> 16) & 0x7FFF;

    /// <summary>What a table decodes: the symbols it maps to entries, and the incomplete codes it takes.</summary>
    public enum Kind
    {
        CodeLengths,
        Literals,
        Distances,
    }

    /// <summary>
    /// Why <see cref="Build"/> refused a set of code lengths: zlib-ng's rules, which take an incomplete
    /// code only when it is a literal/length or distance code of a single one-bit code, or no code at all.
    /// </summary>
    public enum Outcome
    {
        Built,
        OverSubscribed,
        Incomplete,
    }

    /// <summary>The base length of each length symbol, 257 to 285 (RFC 1951, 3.2.5).</summary>
    public static ReadOnlySpan<ushort> LengthBase =>
    [
        3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258,
    ];

    /// <summary>The extra bits of each length symbol.</summary>
    public static ReadOnlySpan<byte> LengthExtra =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0,
    ];

    /// <summary>The base distance of each distance symbol, 0 to 29.</summary>
    public static ReadOnlySpan<ushort> DistanceBase =>
    [
        1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073,
        4097, 6145, 8193, 12289, 16385, 24577,
    ];

    /// <summary>The extra bits of each distance symbol.</summary>
    public static ReadOnlySpan<byte> DistanceExtra =>
    [
        0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13,
    ];

    /// <summary>The order in which a dynamic block lists the code lengths of the code length code (RFC 1951, 3.2.7).</summary>
    public static ReadOnlySpan<byte> CodeLengthOrder => [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];

    /// <summary>For each symbol, its entry without its code: its kind, its value, its extra bits.</summary>
    private static readonly uint[] LiteralEntries = SymbolEntries(Kind.Literals);
    private static readonly uint[] DistanceEntries = SymbolEntries(Kind.Distances);
    private static readonly uint[] CodeLengthEntries = SymbolEntries(Kind.CodeLengths);

    // The fixed tables are built from the entries above: static fields initialize in this order.
    /// <summary>The literal/length table of the fixed code (RFC 1951, 3.2.6).</summary>
    public static readonly uint[] FixedLiterals = BuildFixed(Kind.Literals);

    /// <summary>The distance table of the fixed code.</summary>
    public static readonly uint[] FixedDistances = BuildFixed(Kind.Distances);

    /// <summary>The root bits of a kind of table.</summary>
    public static int RootBits(Kind kind) => kind switch
    {
        Kind.CodeLengths => CodeLengthRootBits,
        Kind.Literals => LiteralRootBits,
        _ => DistanceRootBits,
    };

    /// <summary>
    /// Checks the code lengths and builds their table. Every entry a lookup can reach is written: the
    /// table needs no clearing before.
    /// </summary>
    /// <remarks>
    /// The symbols of each length are found 16 at a time by vector compares, and their codes filled in
    /// RFC 1951's order, by length then by symbol: the codes of a length follow each other, the loops
    /// that write their entries run the same number of times, and the codes longer than the root that
    /// share their first bits come one after the other, so that each subtable is started once. The root
    /// is filled as large as the longest code needs, then copied onto itself up to its full size, which
    /// repeats it: a small code fills few entries one at a time.
    /// </remarks>
    /// <param name="lengths">The code length of each symbol, 0 for a symbol without a code, 15 at most; 288 symbols at most.</param>
    /// <param name="kind">What the code decodes.</param>
    /// <param name="table">The table, as large as <see cref="LiteralTableSize"/>, <see cref="DistanceTableSize"/> or <see cref="CodeLengthTableSize"/>.</param>
    /// <param name="subtableMask">The mask of the bits past the root that index a subtable, 0 without subtables.</param>
    public static Outcome Build(ReadOnlySpan<byte> lengths, Kind kind, Span<uint> table, out uint subtableMask)
    {
        Debug.Assert(lengths.Length <= LiteralSymbols, "no more symbols than a code has");
        subtableMask = 0;
        int fullRoot = 1 << RootBits(kind);

        // The lengths, padded with zeros to whole vectors.
        int chunks = (lengths.Length + 15) >> 4;
        Span<byte> padded = stackalloc byte[LiteralSymbols + 16];
        padded[lengths.Length..(chunks << 4)].Clear();
        lengths.CopyTo(padded);

        // For each length, a mask of its symbols per chunk of 16, and how many there are: the lengths
        // from 1 up, until every symbol with a code is counted.
        Span<ushort> masks = stackalloc ushort[(MaxCodeLength + 1) * MaxChunks];
        Span<int> count = stackalloc int[MaxCodeLength + 1];
        count.Clear();
        int coded = 0;
        for (int c = 0; c < chunks; c++)
        {
            Vector128<byte> v = Vector128.Create(padded.Slice(c << 4, 16));
            coded += BitOperations.PopCount(~Vector128.ExtractMostSignificantBits(Vector128.Equals(v, Vector128<byte>.Zero)) & 0xFFFF);
        }

        int max = 0;
        for (int length = 1; length <= MaxCodeLength && coded > 0; length++)
        {
            Vector128<byte> wanted = Vector128.Create((byte)length);
            int n = 0;
            for (int c = 0; c < chunks; c++)
            {
                uint mask = Vector128.ExtractMostSignificantBits(Vector128.Equals(Vector128.Create(padded.Slice(c << 4, 16)), wanted));
                masks[(length * MaxChunks) + c] = (ushort)mask;
                n += BitOperations.PopCount(mask);
            }

            count[length] = n;
            coded -= n;
            if (n != 0)
            {
                max = length;
            }
        }

        // Kraft's sum, in units of the longest length: the slots a length leaves to the longer ones.
        int left = 1;
        for (int length = 1; length <= MaxCodeLength; length++)
        {
            left = (left << 1) - count[length];
            if (left < 0)
            {
                return Outcome.OverSubscribed;
            }
        }

        if (max == 0)
        {
            // No code at all. zlib-ng takes it, and decodes every one-bit code: as nothing for a
            // literal/length or distance code, as a code length of 0 for a code length code.
            uint none = kind == Kind.CodeLengths ? 1u | (1u << 8) : SpecialFlag | NothingFlag | (1u << 8) | 1u;
            table[..fullRoot].Fill(none);
            return Outcome.Built;
        }

        if (left != 0 && (kind == Kind.CodeLengths || max != 1))
        {
            return Outcome.Incomplete;
        }

        ReadOnlySpan<uint> entries = kind switch
        {
            Kind.CodeLengths => CodeLengthEntries,
            Kind.Literals => LiteralEntries,
            _ => DistanceEntries,
        };

        if (left != 0)
        {
            // A single code of one bit, 0: the other one-bit code decodes nothing, once its bit is read.
            table[0] = entries[lengths.IndexOfAnyExcept((byte)0)] + (1u << 8) + 1u;
            table[1] = SpecialFlag | NothingFlag | (1u << 8) | 1u;
            Repeat(table, 2, fullRoot);
            return Outcome.Built;
        }

        int rootBits = Math.Min(max, RootBits(kind));
        int subtableBits = max - rootBits;
        int rootSize = 1 << rootBits;
        subtableMask = (1u << subtableBits) - 1;

        ref uint start = ref MemoryMarshal.GetReference(table);
        int end = rootSize;
        int prefix = -1;
        int subtable = 0;
        int code = 0;
        for (int length = 1; length <= max; length++)
        {
            // The first code of a length follows the last of the length before, doubled (RFC 1951, 3.2.2).
            code = (code + count[length - 1]) << 1;
            if (count[length] == 0)
            {
                continue;
            }

            int next = code;
            for (int c = 0; c < chunks; c++)
            {
                uint mask = masks[(length * MaxChunks) + c];
                while (mask != 0)
                {
                    int symbol = (c << 4) + BitOperations.TrailingZeroCount(mask);
                    mask &= mask - 1;
                    int reversed = Reverse(next, length);
                    uint entry = entries[symbol] + ((uint)length << 8) + (uint)length;
                    if (length <= rootBits)
                    {
                        // SAFETY: the reversed code is below 2^length, and the steps stop at the root's size.
                        for (int i = reversed; i < rootSize; i += 1 << length)
                        {
                            Bounds.Index(i, table.Length);
                            Unsafe.Add(ref start, i) = entry;
                        }
                    }
                    else
                    {
                        // The codes that share their first root bits are consecutive: a new prefix starts a subtable.
                        int first = next >> (length - rootBits);
                        if (first != prefix)
                        {
                            prefix = first;
                            subtable = end;
                            end += 1 << subtableBits;
                            Debug.Assert(end <= table.Length, "the subtables within the table's size");
                            table[reversed & (rootSize - 1)] = SpecialFlag | LinkFlag | ((uint)subtable << 16);
                        }

                        // SAFETY: the subtable lies within the table, and the steps stop at its size.
                        for (int i = reversed >> rootBits; i < 1 << subtableBits; i += 1 << (length - rootBits))
                        {
                            Bounds.Index(subtable + i, table.Length);
                            Unsafe.Add(ref start, subtable + i) = entry;
                        }
                    }

                    next++;
                }
            }

            code = next - count[length];
        }

        Repeat(table, rootSize, fullRoot);
        return Outcome.Built;
    }

    /// <summary>Copies the first <paramref name="size"/> entries onto those that follow until <paramref name="fullSize"/>: a root indexed by more bits than its codes have.</summary>
    private static void Repeat(Span<uint> table, int size, int fullSize)
    {
        for (; size < fullSize; size <<= 1)
        {
            table[..size].CopyTo(table[size..]);
        }
    }

    /// <summary>The chunks of 16 symbols a code may span: 288 symbols.</summary>
    private const int MaxChunks = LiteralSymbols / 16;

    /// <summary>The <paramref name="length"/> low bits of <paramref name="code"/>, in the reverse order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Reverse(int code, int length)
    {
        if (ArmBase.IsSupported)
        {
            return (int)(ArmBase.ReverseElementBits((uint)code) >> (32 - length));
        }

        ReadOnlySpan<byte> reversedBytes = ReversedBytes;
        int reversed = (reversedBytes[code & 0xFF] << 8) | reversedBytes[(code >> 8) & 0xFF];
        return reversed >> (16 - length);
    }

    /// <summary>Each byte with its bits in the reverse order.</summary>
    private static ReadOnlySpan<byte> ReversedBytes =>
    [
        0x00, 0x80, 0x40, 0xC0, 0x20, 0xA0, 0x60, 0xE0, 0x10, 0x90, 0x50, 0xD0, 0x30, 0xB0, 0x70, 0xF0,
        0x08, 0x88, 0x48, 0xC8, 0x28, 0xA8, 0x68, 0xE8, 0x18, 0x98, 0x58, 0xD8, 0x38, 0xB8, 0x78, 0xF8,
        0x04, 0x84, 0x44, 0xC4, 0x24, 0xA4, 0x64, 0xE4, 0x14, 0x94, 0x54, 0xD4, 0x34, 0xB4, 0x74, 0xF4,
        0x0C, 0x8C, 0x4C, 0xCC, 0x2C, 0xAC, 0x6C, 0xEC, 0x1C, 0x9C, 0x5C, 0xDC, 0x3C, 0xBC, 0x7C, 0xFC,
        0x02, 0x82, 0x42, 0xC2, 0x22, 0xA2, 0x62, 0xE2, 0x12, 0x92, 0x52, 0xD2, 0x32, 0xB2, 0x72, 0xF2,
        0x0A, 0x8A, 0x4A, 0xCA, 0x2A, 0xAA, 0x6A, 0xEA, 0x1A, 0x9A, 0x5A, 0xDA, 0x3A, 0xBA, 0x7A, 0xFA,
        0x06, 0x86, 0x46, 0xC6, 0x26, 0xA6, 0x66, 0xE6, 0x16, 0x96, 0x56, 0xD6, 0x36, 0xB6, 0x76, 0xF6,
        0x0E, 0x8E, 0x4E, 0xCE, 0x2E, 0xAE, 0x6E, 0xEE, 0x1E, 0x9E, 0x5E, 0xDE, 0x3E, 0xBE, 0x7E, 0xFE,
        0x01, 0x81, 0x41, 0xC1, 0x21, 0xA1, 0x61, 0xE1, 0x11, 0x91, 0x51, 0xD1, 0x31, 0xB1, 0x71, 0xF1,
        0x09, 0x89, 0x49, 0xC9, 0x29, 0xA9, 0x69, 0xE9, 0x19, 0x99, 0x59, 0xD9, 0x39, 0xB9, 0x79, 0xF9,
        0x05, 0x85, 0x45, 0xC5, 0x25, 0xA5, 0x65, 0xE5, 0x15, 0x95, 0x55, 0xD5, 0x35, 0xB5, 0x75, 0xF5,
        0x0D, 0x8D, 0x4D, 0xCD, 0x2D, 0xAD, 0x6D, 0xED, 0x1D, 0x9D, 0x5D, 0xDD, 0x3D, 0xBD, 0x7D, 0xFD,
        0x03, 0x83, 0x43, 0xC3, 0x23, 0xA3, 0x63, 0xE3, 0x13, 0x93, 0x53, 0xD3, 0x33, 0xB3, 0x73, 0xF3,
        0x0B, 0x8B, 0x4B, 0xCB, 0x2B, 0xAB, 0x6B, 0xEB, 0x1B, 0x9B, 0x5B, 0xDB, 0x3B, 0xBB, 0x7B, 0xFB,
        0x07, 0x87, 0x47, 0xC7, 0x27, 0xA7, 0x67, 0xE7, 0x17, 0x97, 0x57, 0xD7, 0x37, 0xB7, 0x77, 0xF7,
        0x0F, 0x8F, 0x4F, 0xCF, 0x2F, 0xAF, 0x6F, 0xEF, 0x1F, 0x9F, 0x5F, 0xDF, 0x3F, 0xBF, 0x7F, 0xFF,
    ];

    private static uint[] SymbolEntries(Kind kind)
    {
        int symbols = kind switch
        {
            Kind.CodeLengths => CodeLengthSymbols,
            Kind.Literals => LiteralSymbols,
            _ => DistanceSymbols,
        };

        uint[] entries = new uint[symbols];
        for (int symbol = 0; symbol < symbols; symbol++)
        {
            entries[symbol] = kind switch
            {
                Kind.CodeLengths => (uint)symbol << 16,
                Kind.Literals when symbol < 256 => LiteralFlag | ((uint)symbol << 16),
                Kind.Literals when symbol == 256 => SpecialFlag | EndOfBlockFlag,
                Kind.Literals when symbol >= 286 => SpecialFlag | NothingFlag,
                Kind.Literals => ((uint)LengthBase[symbol - 257] << 16) | LengthExtra[symbol - 257],
                _ when symbol >= 30 => SpecialFlag | NothingFlag,
                _ => ((uint)DistanceBase[symbol] << 16) | DistanceExtra[symbol],
            };
        }

        return entries;
    }

    private static uint[] BuildFixed(Kind kind)
    {
        Span<byte> lengths = stackalloc byte[kind == Kind.Literals ? LiteralSymbols : DistanceSymbols];
        if (kind == Kind.Literals)
        {
            lengths[..144].Fill(8);
            lengths[144..256].Fill(9);
            lengths[256..280].Fill(7);
            lengths[280..].Fill(8);
        }
        else
        {
            lengths.Fill(5);
        }

        uint[] table = GC.AllocateArray<uint>(kind == Kind.Literals ? LiteralTableSize : DistanceTableSize, pinned: true);
        Outcome outcome = Build(lengths, kind, table, out uint subtableMask);
        Debug.Assert(outcome == Outcome.Built && subtableMask == 0, "the fixed codes, complete, within the root");
        return table;
    }
}
