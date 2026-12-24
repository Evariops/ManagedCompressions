using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace ManagedCompressions.Brotli.Internal;

/// <summary>A node of a Huffman tree, brotli's <c>HuffmanTree</c>.</summary>
internal struct HuffmanTree
{
    public uint TotalCount;
    public short IndexLeft;
    public short IndexRightOrValue;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public HuffmanTree(uint count, short left, short right)
    {
        TotalCount = count;
        IndexLeft = left;
        IndexRightOrValue = right;
    }
}

/// <summary>
/// brotli's Huffman code construction (<c>c/enc/entropy_encode.c</c>), step for step: the same depths
/// from the same counts, and the same RLE of the depths, hence the same bytes.
/// </summary>
internal static unsafe class EntropyEncode
{
    private static ReadOnlySpan<byte> ShellGaps => [132, 57, 23, 10, 4, 1];

    /// <summary>
    /// brotli's <c>SortHuffmanTreeItems</c> in <c>brotli_bit_stream.c</c>'s order, by count alone: an insertion
    /// sort below 13 items, a Shell sort over its gaps above. Ties end where this very algorithm puts them, so it
    /// is kept as is.
    /// </summary>
    public static void Sort(HuffmanTree* items, int n)
    {
        if (n < 13)
        {
            for (int i = 1; i < n; ++i)
            {
                HuffmanTree tmp = items[i];
                int k = i;
                int j = i - 1;
                while (tmp.TotalCount < items[j].TotalCount)
                {
                    items[k] = items[j];
                    k = j;
                    if (j-- == 0)
                    {
                        break;
                    }
                }

                items[k] = tmp;
            }

            return;
        }

        for (int g = n < 57 ? 2 : 0; g < 6; ++g)
        {
            int gap = ShellGaps[g];
            for (int i = gap; i < n; ++i)
            {
                int j = i;
                HuffmanTree tmp = items[i];
                for (; j >= gap && tmp.TotalCount < items[j - gap].TotalCount; j -= gap)
                {
                    items[j] = items[j - gap];
                }

                items[j] = tmp;
            }
        }
    }

    /// <summary>
    /// The depth of each of the <paramref name="n"/> leaves that <paramref name="tree"/> starts with, sorted by
    /// count, in their Huffman tree, built after them: 2 * <paramref name="n"/> + 1 nodes in all. False when one
    /// exceeds <paramref name="maxDepth"/>.
    /// </summary>
    public static bool Depths(HuffmanTree* tree, int n, byte* depth, int maxDepth)
    {
        // The sorted leaves, a sentinel, the parents in increasing order, a sentinel. Which of the two queues has
        // the smallest count is a coin toss: the choice is arithmetic, not a branch.
        var sentinel = new HuffmanTree(uint.MaxValue, -1, -1);
        tree[n] = sentinel;
        tree[n + 1] = sentinel;
        int leaf = 0;
        int parent = n + 1;
        int root = (2 * n) - 1;
        for (int end = n + 1; end <= root; ++end)
        {
            int isLeaf = tree[leaf].TotalCount <= tree[parent].TotalCount ? 1 : 0;
            int left = parent + ((leaf - parent) & -isLeaf);
            leaf += isLeaf;
            parent += 1 - isLeaf;
            isLeaf = tree[leaf].TotalCount <= tree[parent].TotalCount ? 1 : 0;
            int right = parent + ((leaf - parent) & -isLeaf);
            leaf += isLeaf;
            parent += 1 - isLeaf;
            tree[end].TotalCount = tree[left].TotalCount + tree[right].TotalCount;
            tree[left].IndexLeft = (short)end;
            tree[right].IndexLeft = (short)end;
            tree[end + 1] = sentinel;
        }

        // A node comes before its parent: from the root down, each parent's index gives way to the level.
        tree[root].IndexLeft = 0;
        for (int i = root - 1; i > n; --i)
        {
            tree[i].IndexLeft = (short)(tree[tree[i].IndexLeft].IndexLeft + 1);
        }

        int deepest = 0;
        for (int i = 0; i < n; ++i)
        {
            int level = tree[tree[i].IndexLeft].IndexLeft + 1;
            depth[tree[i].IndexRightOrValue] = (byte)level;
            deepest = Math.Max(deepest, level);
        }

        return deepest <= maxDepth;
    }

    /// <summary>
    /// brotli's <c>BrotliCreateHuffmanTree</c>: the depths of a Huffman code of at most
    /// <paramref name="treeLimit"/> bits over <paramref name="data"/>'s counts, the smallest counts raised
    /// until it fits. <paramref name="tree"/> holds 2 * <paramref name="length"/> + 1 nodes.
    /// </summary>
    public static void CreateHuffmanTree(uint* data, int length, int treeLimit, HuffmanTree* tree, byte* depth)
    {
        for (uint countLimit = 1; ; countLimit *= 2)
        {
            // The symbols that occur, the last ones first: found eight at a time, as most do not.
            int n = 0;
            int symbol = length;
            for (; symbol >= Vector256<uint>.Count; symbol -= Vector256<uint>.Count)
            {
                uint present = Present(data + symbol - Vector256<uint>.Count);
                while (present != 0)
                {
                    int highest = BitOperations.Log2(present);
                    present ^= 1u << highest;
                    int i = symbol - Vector256<uint>.Count + highest;
                    tree[n++] = new HuffmanTree(Math.Max(data[i], countLimit), -1, (short)i);
                }
            }

            while (--symbol >= 0)
            {
                if (data[symbol] != 0)
                {
                    tree[n++] = new HuffmanTree(Math.Max(data[symbol], countLimit), -1, (short)symbol);
                }
            }

            // As in brotli, an empty histogram would run the merges below from k = -1, out of the tree:
            // every caller returns before, on a count of one symbol or none.
            Debug.Assert(n >= 1, "a symbol to build the tree of");
            if (n == 1)
            {
                // A single symbol.
                depth[tree[0].IndexRightOrValue] = 1;
                break;
            }

            SortByCount(tree, n);

            if (Depths(tree, n, depth, treeLimit))
            {
                break;
            }
        }
    }

    /// <summary>
    /// The items, given with the largest symbols first, by increasing count, and in the order given for the
    /// same count: <c>entropy_encode.c</c>'s order, which leaves no ties, so that any stable sort does.
    /// </summary>
    private static void SortByCount(HuffmanTree* items, int n)
    {
        if (n < 13)
        {
            InsertionSort(items, n);
            return;
        }

        // A slot for each count below 64, then one for each power of two: only those are left to sort, and
        // hold few items. The items are placed from a copy past the ones the tree is built in.
        const int Slots = Exact + 32;
        ushort* ends = stackalloc ushort[Slots];
        new Span<ushort>(ends, Slots).Clear();
        HuffmanTree* copy = items + n;
        for (int i = 0; i < n; ++i)
        {
            copy[i] = items[i];
            ends[Slot(items[i].TotalCount)]++;
        }

        int end = 0;
        for (int i = 0; i < Slots; ++i)
        {
            end += ends[i];
            ends[i] = (ushort)end;
        }

        for (int i = n - 1; i >= 0; --i)
        {
            items[--ends[Slot(copy[i].TotalCount)]] = copy[i];
        }

        int large = ends[Exact];
        InsertionSort(items + large, n - large);
    }

    private const int Exact = 64;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Slot(uint count) => count < Exact ? (int)count : Exact + BitOperations.Log2(count);

    private static void InsertionSort(HuffmanTree* items, int n)
    {
        for (int i = 1; i < n; ++i)
        {
            HuffmanTree item = items[i];
            int j = i;
            for (; j > 0 && item.TotalCount < items[j - 1].TotalCount; --j)
            {
                items[j] = items[j - 1];
            }

            items[j] = item;
        }
    }

    /// <summary>A bit for each of the eight counts at <paramref name="counts"/> that is not zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Present(uint* counts) =>
        ~Vector256.Equals(Vector256.Load(counts), Vector256<uint>.Zero).ExtractMostSignificantBits() & 0xFF;

    /// <summary>A bit for each of 32 symbols that either of two histograms' counts are not zero for.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Present32(uint* counts, uint* others) =>
        ~(Absent(counts, others) | (Absent(counts + 8, others + 8) << 8) | (Absent(counts + 16, others + 16) << 16) | (Absent(counts + 24, others + 24) << 24));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Absent(uint* counts, uint* others) =>
        Vector256.Equals(Vector256.Load(counts) | Vector256.Load(others), Vector256<uint>.Zero).ExtractMostSignificantBits();

    private static void Reverse(byte* v, int start, int end)
    {
        --end;
        while (start < end)
        {
            (v[start], v[end]) = (v[end], v[start]);
            ++start;
            --end;
        }
    }

    private static void WriteHuffmanTreeRepetitions(byte previousValue, byte value, int repetitions, ref int treeSize, byte* tree, byte* extraBitsData)
    {
        if (previousValue != value)
        {
            tree[treeSize] = value;
            extraBitsData[treeSize] = 0;
            ++treeSize;
            --repetitions;
        }

        if (repetitions == 7)
        {
            tree[treeSize] = value;
            extraBitsData[treeSize] = 0;
            ++treeSize;
            --repetitions;
        }

        if (repetitions < 3)
        {
            for (int i = 0; i < repetitions; ++i)
            {
                tree[treeSize] = value;
                extraBitsData[treeSize] = 0;
                ++treeSize;
            }

            return;
        }

        int start = treeSize;
        repetitions -= 3;
        while (true)
        {
            tree[treeSize] = Prefix.RepeatPreviousCodeLength;
            extraBitsData[treeSize] = (byte)(repetitions & 0x3);
            ++treeSize;
            repetitions >>= 2;
            if (repetitions == 0)
            {
                break;
            }

            --repetitions;
        }

        Reverse(tree, start, treeSize);
        Reverse(extraBitsData, start, treeSize);
    }

    private static void WriteHuffmanTreeRepetitionsZeros(int repetitions, ref int treeSize, byte* tree, byte* extraBitsData)
    {
        if (repetitions == 11)
        {
            tree[treeSize] = 0;
            extraBitsData[treeSize] = 0;
            ++treeSize;
            --repetitions;
        }

        if (repetitions < 3)
        {
            for (int i = 0; i < repetitions; ++i)
            {
                tree[treeSize] = 0;
                extraBitsData[treeSize] = 0;
                ++treeSize;
            }

            return;
        }

        int start = treeSize;
        repetitions -= 3;
        while (true)
        {
            tree[treeSize] = Prefix.RepeatZeroCodeLength;
            extraBitsData[treeSize] = (byte)(repetitions & 0x7);
            ++treeSize;
            repetitions >>= 3;
            if (repetitions == 0)
            {
                break;
            }

            --repetitions;
        }

        Reverse(tree, start, treeSize);
        Reverse(extraBitsData, start, treeSize);
    }

    /// <summary>
    /// brotli's <c>BrotliOptimizeHuffmanCountsForRle</c>: counts adjusted so that the code's depths
    /// compress better with the RLE of the code length code. In one pass, where brotli first marks the runs
    /// that RLE codes already cover: a run is measured when its first count is reached, before any count of
    /// it changes, and a covered one is passed over at once.
    /// </summary>
    public static void OptimizeHuffmanCountsForRle(int length, uint* counts)
    {
        var all = new ReadOnlySpan<uint>(counts, length);
        int nonzeros = length - all.Count(0u);
        if (nonzeros < 16)
        {
            return;
        }

        length = all.LastIndexOfAnyExcept(0u) + 1;
        if (length - nonzeros < 6 && all[..length].ContainsAnyInRange(1u, 3u))
        {
            for (int i = 1; i < length - 1; ++i)
            {
                if (counts[i - 1] != 0 && counts[i] == 0 && counts[i + 1] != 0)
                {
                    counts[i] = 1;
                }
            }
        }

        if (nonzeros < 28)
        {
            return;
        }

        // The counts replaced where that makes more RLE codes, in 24.8 fixed point: brotli's arithmetic
        // with its widths: 32 bits for the products of counts, size_t for the rest, all unsigned.
        const int StreakLimit = 1240;
        nuint stride = 0;
        nuint limit = (256u * (counts[0] + counts[1] + counts[2]) / 3) + 420;
        nuint sum = 0;
        int runEnd = 0;
        bool afterCovered = false;
        for (int i = 0; i <= length; ++i)
        {
            bool covered = false;
            if (i == runEnd && i < length)
            {
                // The runs RLE codes: of 5 zeros or more, of 7 other values or more.
                runEnd = RunEnd(counts, i, length);
                covered = runEnd - i >= (counts[i] == 0 ? 5 : 7);
            }

            if (i == length || covered || afterCovered ||
                ((nuint)(256u * counts[i]) - limit + StreakLimit) >= 2 * StreakLimit)
            {
                if (stride >= 4 || (stride >= 3 && sum == 0))
                {
                    // The stride ends: what it has, if it has 4 or more, collapsed to their average. An
                    // all-zero stride stays zeros.
                    uint count = sum == 0 ? 0 : Math.Max((uint)((sum + (stride / 2)) / stride), 1);
                    new Span<uint>(counts + i - (int)stride, (int)stride).Fill(count);
                }

                stride = 0;
                sum = 0;
                if (i < length - 2)
                {
                    limit = (256u * (counts[i] + counts[i + 1] + counts[i + 2]) / 3) + 420;
                }
                else if (i < length)
                {
                    limit = 256u * counts[i];
                }
            }

            afterCovered = covered;
            if (covered)
            {
                // Each count of the run would start a stride over, and so does the one after it.
                i = runEnd - 1;
                continue;
            }

            ++stride;
            if (i != length)
            {
                sum += counts[i];
                if (stride >= 4)
                {
                    limit = ((256 * sum) + (stride / 2)) / stride;
                }

                if (stride == 4)
                {
                    limit += 120;
                }
            }
        }
    }

    /// <summary>The end of the run of equal counts that starts at <paramref name="start"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int RunEnd(uint* counts, int start, int length)
    {
        uint value = counts[start];
        int end = start + 1;
        while (end < length && counts[end] == value)
        {
            if (++end - start == 8)
            {
                int more = new ReadOnlySpan<uint>(counts + end, length - end).IndexOfAnyExcept(value);
                return more < 0 ? length : end + more;
            }
        }

        return end;
    }

    /// <summary>The end of the run of equal depths that starts at <paramref name="start"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int RunEnd(byte* depth, int start, int length)
    {
        byte value = depth[start];
        int end = start + 1;
        while (end < length && depth[end] == value)
        {
            if (++end - start == 8)
            {
                int more = new ReadOnlySpan<byte>(depth + end, length - end).IndexOfAnyExcept(value);
                return more < 0 ? length : end + more;
            }
        }

        return end;
    }

    private static void DecideOverRleUse(byte* depth, int length, out bool useRleForNonZero, out bool useRleForZero)
    {
        int totalRepsZero = 0;
        int totalRepsNonZero = 0;
        int countRepsZero = 1;
        int countRepsNonZero = 1;
        for (int i = 0; i < length;)
        {
            byte value = depth[i];
            int end = RunEnd(depth, i, length);
            int reps = end - i;
            if (reps >= 3 && value == 0)
            {
                totalRepsZero += reps;
                ++countRepsZero;
            }

            if (reps >= 4 && value != 0)
            {
                totalRepsNonZero += reps;
                ++countRepsNonZero;
            }

            i = end;
        }

        useRleForNonZero = totalRepsNonZero > countRepsNonZero * 2;
        useRleForZero = totalRepsZero > countRepsZero * 2;
    }

    /// <summary>
    /// brotli's <c>BrotliWriteHuffmanTree</c>: the depths as code length code symbols, with the repeat
    /// codes 16 and 17 and their extra bits.
    /// </summary>
    public static void WriteHuffmanTree(byte* depth, int length, ref int treeSize, byte* tree, byte* extraBitsData)
    {
        byte previousValue = Prefix.InitialRepeatedCodeLength;
        bool useRleForNonZero = false;
        bool useRleForZero = false;

        // Without the trailing zeros.
        int newLength = new ReadOnlySpan<byte>(depth, length).LastIndexOfAnyExcept((byte)0) + 1;

        // RLE only pays for the longer codes.
        if (length > 50)
        {
            DecideOverRleUse(depth, newLength, out useRleForNonZero, out useRleForZero);
        }

        for (int i = 0; i < newLength;)
        {
            byte value = depth[i];
            int reps = 1;
            if ((value != 0 && useRleForNonZero) || (value == 0 && useRleForZero))
            {
                reps = RunEnd(depth, i, newLength) - i;
            }

            if (value == 0)
            {
                WriteHuffmanTreeRepetitionsZeros(reps, ref treeSize, tree, extraBitsData);
            }
            else
            {
                WriteHuffmanTreeRepetitions(previousValue, value, reps, ref treeSize, tree, extraBitsData);
                previousValue = value;
            }

            i += reps;
        }
    }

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

    /// <summary>
    /// The <paramref name="numBits"/> low bits of <paramref name="bits"/>, reversed: brotli reverses them a
    /// nibble at a time, this does all 16 bits a byte at a time and drops the low ones.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort ReverseBits(int numBits, ushort bits)
    {
        ReadOnlySpan<byte> lut = ReversedBytes;
        uint reversed = ((uint)lut[bits & 0xFF] << 8) | lut[bits >> 8];
        return (ushort)(reversed >> (16 - numBits));
    }

    /// <summary>brotli's <c>BrotliConvertBitDepthsToSymbols</c>: the canonical codes of the depths, bit-reversed.</summary>
    public static void ConvertBitDepthsToSymbols(byte* depth, int length, ushort* bits)
    {
        const int MaxHuffmanBits = 16;
        ushort* blCount = stackalloc ushort[MaxHuffmanBits];
        ushort* nextCode = stackalloc ushort[MaxHuffmanBits];

        // Four counts interleaved: most depths are equal, zeros mostly, and one count would make each
        // increment wait for the one before.
        ushort* counts = stackalloc ushort[4 * MaxHuffmanBits];
        new Span<ushort>(counts, 4 * MaxHuffmanBits).Clear();
        int at = 0;
        for (; at + 4 <= length; at += 4)
        {
            if (Unsafe.ReadUnaligned<uint>(depth + at) == 0)
            {
                continue;
            }

            ++counts[depth[at]];
            ++counts[MaxHuffmanBits + depth[at + 1]];
            ++counts[(2 * MaxHuffmanBits) + depth[at + 2]];
            ++counts[(3 * MaxHuffmanBits) + depth[at + 3]];
        }

        for (; at < length; ++at)
        {
            ++counts[depth[at]];
        }

        for (int i = 0; i < MaxHuffmanBits; ++i)
        {
            blCount[i] = (ushort)(counts[i] + counts[MaxHuffmanBits + i] + counts[(2 * MaxHuffmanBits) + i] + counts[(3 * MaxHuffmanBits) + i]);
        }

        blCount[0] = 0;
        nextCode[0] = 0;
        int code = 0;
        for (int i = 1; i < MaxHuffmanBits; ++i)
        {
            code = (code + blCount[i - 1]) << 1;
            nextCode[i] = (ushort)code;
        }

        // A symbol of no depth gets an empty code, without a branch on it.
        for (at = 0; at + 4 <= length; at += 4)
        {
            if (Unsafe.ReadUnaligned<uint>(depth + at) == 0)
            {
                continue;
            }

            for (int i = at; i < at + 4; ++i)
            {
                bits[i] = ReverseBits(depth[i], nextCode[depth[i]]++);
            }
        }

        for (; at < length; ++at)
        {
            bits[at] = ReverseBits(depth[at], nextCode[depth[at]]++);
        }
    }
}
