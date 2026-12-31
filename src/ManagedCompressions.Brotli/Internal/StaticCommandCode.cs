using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ManagedCompressions.Brotli.Internal;

/// <summary>
/// The insert-and-copy code of brotli's <c>StoreStaticCommandHuffmanTree</c>, the same in every meta-block of
/// at most 128 commands of quality 2: each of the 704 symbols has a code, whose table takes longer to build
/// than a small message to decode. It is built once, for all the decoders, which know the code by its bits.
/// </summary>
internal static unsafe class StaticCommandCode
{
    /// <summary>The first 56 of the bits that describe the code; three more follow, 0.</summary>
    private const ulong FirstBits = 0x0092624416307003;
    private const int FirstCount = 56;
    private const int ZerosCount = 3;

    /// <summary>The width of the table's root.</summary>
    public const int RootBits = 8;

    private static readonly uint[] TableArray = Build();

    /// <summary>The table, only ever read, as <see cref="Huffman.BuildTable"/> makes it.</summary>
    public static readonly uint* Table = (uint*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(TableArray));

    /// <summary>
    /// Whether the code that starts at <paramref name="reader"/>'s position is this one, which is then read.
    /// Otherwise nothing is.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryRead(ref BitReader reader)
    {
        if (reader.Count < FirstCount)
        {
            reader.Refill();
        }

        if ((reader.Bits & ((1UL << FirstCount) - 1)) != FirstBits)
        {
            return false;
        }

        BitReader start = reader;
        reader.Bits >>= FirstCount;
        reader.Count -= FirstCount;
        if (reader.Read(ZerosCount) == 0)
        {
            return true;
        }

        reader = start;
        return false;
    }

    private static uint[] Build()
    {
        const int Symbols = Prefix.NumCommandSymbols;
        byte* lengths = stackalloc byte[Symbols + 32];
        ushort* count = stackalloc ushort[Huffman.MaxCodeLength + 1];
        ushort* sorted = stackalloc ushort[Symbols];
        new Span<ushort>(count, Huffman.MaxCodeLength + 1).Clear();
        EncoderTables.StaticCommandCodeDepth.CopyTo(new Span<byte>(lengths, Symbols));
        for (int symbol = 0; symbol < Symbols; symbol++)
        {
            count[lengths[symbol]]++;
        }

        Huffman.SortSymbols(lengths, Symbols, count, sorted);
        uint[] table = GC.AllocateArray<uint>(Huffman.MaxTableSize(Symbols), pinned: true);
        int size = Huffman.BuildTable((uint*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(table)), RootBits, sorted, count);
        Debug.Assert(size <= table.Length, "a table within its bound");
        return table;
    }
}
