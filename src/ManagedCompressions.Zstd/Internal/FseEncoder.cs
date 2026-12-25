using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ManagedCompressions.Zstd.Internal;

/// <summary>libzstd's <c>FSE_symbolCompressionTransform</c>: how a symbol moves an encoding state.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FseSymbolTransform
{
    public int DeltaFindState;
    public uint DeltaNbBits;
}

/// <summary>
/// libzstd's <c>FSE_CTable</c>: an encoding table, the next state of each state and symbol
/// (<see cref="StateTable"/>, by symbol) and each symbol's transform.
/// </summary>
/// <remarks>
/// Its storage is pinned for the compressor's lifetime, so that the encoders hold plain pointers: in the
/// compressor's slab, or a slab of its own.
/// </remarks>
internal sealed unsafe class FseCTable
{
    /// <summary>The slab the tables are in, kept alive with them.</summary>
    private readonly PinnedSlab _slab;

    public FseCTable(int maxTableLog, int maxSymbolValue, PinnedSlab? slab = null)
    {
        _slab = slab ?? new PinnedSlab(SlabSize(maxTableLog, maxSymbolValue));
        StateTable = _slab.Take<ushort>(1 << maxTableLog);
        Symbols = _slab.Take<FseSymbolTransform>(maxSymbolValue + 1);
    }

    /// <summary>The room the table takes in a slab.</summary>
    public static int SlabSize(int maxTableLog, int maxSymbolValue) =>
        PinnedSlab.SizeOf<ushort>(1 << maxTableLog) + PinnedSlab.SizeOf<FseSymbolTransform>(maxSymbolValue + 1);

    public int TableLog;

    public int MaxSymbolValue;

    public ushort* StateTable { get; }

    public FseSymbolTransform* Symbols { get; }
}

/// <summary>An encoding state: libzstd's <c>FSE_CState_t</c>.</summary>
internal unsafe struct FseState
{
    public nint Value;
    public ushort* StateTable;
    public FseSymbolTransform* Symbols;
    public int StateLog;

    /// <summary>
    /// libzstd's <c>FSE_initCState2</c>: the state the first symbol encoded (the last decoded) leaves,
    /// from the smallest state that encodes it, which writes no bit.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public FseState(FseCTable table, uint symbol)
    {
        StateTable = table.StateTable;
        Symbols = table.Symbols;
        StateLog = table.TableLog;
        FseSymbolTransform transform = Symbols[symbol];
        uint nbBitsOut = (transform.DeltaNbBits + (1u << 15)) >> 16;
        uint value = (nbBitsOut << 16) - transform.DeltaNbBits;
        Value = StateTable[(int)(value >> (int)nbBitsOut) + transform.DeltaFindState];
    }

    /// <summary>libzstd's <c>FSE_encodeSymbol</c>: the state's low bits out, then its next state.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Encode(ref BitWriter bits, uint symbol)
    {
        FseSymbolTransform transform = Symbols[symbol];
        int nbBitsOut = (int)((uint)(Value + transform.DeltaNbBits) >> 16);
        bits.AddBits((ulong)Value, nbBitsOut);
        Value = StateTable[(int)(Value >> nbBitsOut) + transform.DeltaFindState];
    }

    /// <summary>libzstd's <c>FSE_flushCState</c>: the final state, which the decoder starts from.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void Flush(ref BitWriter bits)
    {
        bits.AddBits((ulong)Value, StateLog);
        bits.Flush();
    }
}

/// <summary>
/// libzstd's <c>fse_compress.c</c>: normalized distributions, their descriptions, the encoding tables
/// built from them, and the byte encoder the Huffman weights are compressed with.
/// </summary>
internal static unsafe class FseEncoder
{
    /// <summary>libzstd's <c>FSE_MAX_TABLELOG</c>.</summary>
    public const int MaxTableLog = 12;

    /// <summary>libzstd's <c>FSE_DEFAULT_TABLELOG</c>.</summary>
    public const int DefaultTableLog = 11;

    /// <summary>libzstd's <c>FSE_NCOUNTBOUND</c>: the largest table description.</summary>
    public const int NCountBound = 512;

    /// <summary>libzstd's <c>FSE_minTableLog</c>: the least accuracy that represents every symbol.</summary>
    private static uint MinTableLog(nuint sourceSize, uint maxSymbolValue)
    {
        uint minBitsSource = (uint)BitOperations.Log2((uint)sourceSize) + 1;
        uint minBitsSymbols = (uint)BitOperations.Log2(maxSymbolValue) + 2;
        return Math.Min(minBitsSource, minBitsSymbols);
    }

    /// <summary>libzstd's <c>FSE_optimalTableLog_internal</c>.</summary>
    public static uint OptimalTableLog(uint maxTableLog, nuint sourceSize, uint maxSymbolValue, uint minus)
    {
        Debug.Assert(sourceSize > 1);
        // Unsigned, as libzstd's: a source of a few symbols underflows, and keeps the maximum.
        uint maxBitsSource = (uint)BitOperations.Log2((uint)(sourceSize - 1)) - minus;
        uint tableLog = maxTableLog == 0 ? DefaultTableLog : maxTableLog;
        uint minBits = MinTableLog(sourceSize, maxSymbolValue);
        if (maxBitsSource < tableLog)
        {
            tableLog = maxBitsSource;
        }

        if (minBits > tableLog)
        {
            tableLog = minBits;
        }

        return Math.Clamp(tableLog, Fse.MinTableLog, MaxTableLog);
    }

    /// <summary>libzstd's <c>FSE_optimalTableLog</c>.</summary>
    public static uint OptimalTableLog(uint maxTableLog, nuint sourceSize, uint maxSymbolValue) =>
        OptimalTableLog(maxTableLog, sourceSize, maxSymbolValue, 2);

    /// <summary>
    /// libzstd's <c>FSE_normalizeCount</c>: scales <paramref name="count"/> (which sums to
    /// <paramref name="total"/>) to a distribution over 2^<paramref name="tableLog"/> states, a symbol
    /// below one state taking -1 when <paramref name="useLowProbCount"/>, 1 otherwise.
    /// </summary>
    /// <returns>The table log, or 0 when one symbol has every count.</returns>
    public static uint NormalizeCount(short* normalized, uint tableLog, uint* count, nuint total, uint maxSymbolValue, bool useLowProbCount)
    {
        if (tableLog == 0)
        {
            tableLog = DefaultTableLog;
        }

        if (tableLog < Fse.MinTableLog || tableLog > MaxTableLog || tableLog < MinTableLog(total, maxSymbolValue))
        {
            throw new UnreachableException("FSE_normalizeCount: unsupported table log");
        }

        // libzstd rounds below a probability of 8 only: past it, a rest that nothing beats.
        ReadOnlySpan<uint> restToBeatTable = [0, 473195, 504333, 520860, 550000, 700000, 750000, 830000, 1 << 20];
        short lowProbCount = useLowProbCount ? (short)-1 : (short)1;
        int scale = 62 - (int)tableLog;
        ulong step = (1UL << 62) / (uint)total;
        ulong vStep = 1UL << (scale - 20);
        int stillToDistribute = 1 << (int)tableLog;
        uint largest = 0;
        short largestProbability = 0;
        uint lowThreshold = (uint)(total >> (int)tableLog);

        for (uint s = 0; s <= maxSymbolValue; s++)
        {
            if (count[s] == total)
            {
                return 0;
            }

            // Whether a symbol is absent, below one state or rounded up is a coin toss in a small block: no
            // branch on it. An absent one scales to 0, which is not rounded.
            ulong scaled = count[s] * step;
            int probability = (int)(scaled >> scale);
            ulong restToBeat = vStep * restToBeatTable[Math.Min(probability, 8)];
            probability += scaled - ((ulong)(uint)probability << scale) > restToBeat ? 1 : 0;
            int low = -(count[s] - 1 < lowThreshold ? 1 : 0);
            probability &= ~low;
            if (probability > largestProbability)
            {
                largestProbability = (short)probability;
                largest = s;
            }

            normalized[s] = (short)(probability | (lowProbCount & low));
            stillToDistribute -= probability - low;
        }

        if (-stillToDistribute >= (normalized[largest] >> 1))
        {
            // A corner case the other method handles.
            NormalizeSecondMethod(normalized, tableLog, count, total, maxSymbolValue, lowProbCount);
        }
        else
        {
            normalized[largest] += (short)stillToDistribute;
        }

        return tableLog;
    }

    /// <summary>libzstd's <c>FSE_normalizeM2</c>, when the first method would starve the largest symbol.</summary>
    private static void NormalizeSecondMethod(short* normalized, uint tableLog, uint* count, nuint total, uint maxSymbolValue, short lowProbCount)
    {
        const short NotYetAssigned = -2;
        uint distributed = 0;
        uint lowThreshold = (uint)(total >> (int)tableLog);
        uint lowOne = (uint)((total * 3) >> (int)(tableLog + 1));

        for (uint s = 0; s <= maxSymbolValue; s++)
        {
            if (count[s] == 0)
            {
                normalized[s] = 0;
                continue;
            }

            if (count[s] <= lowThreshold)
            {
                normalized[s] = lowProbCount;
                distributed++;
                total -= count[s];
                continue;
            }

            if (count[s] <= lowOne)
            {
                normalized[s] = 1;
                distributed++;
                total -= count[s];
                continue;
            }

            normalized[s] = NotYetAssigned;
        }

        uint toDistribute = (1u << (int)tableLog) - distributed;
        if (toDistribute == 0)
        {
            return;
        }

        if (total / toDistribute > lowOne)
        {
            // Risk of rounding to zero.
            lowOne = (uint)((total * 3) / (toDistribute * 2));
            for (uint s = 0; s <= maxSymbolValue; s++)
            {
                if (normalized[s] == NotYetAssigned && count[s] <= lowOne)
                {
                    normalized[s] = 1;
                    distributed++;
                    total -= count[s];
                }
            }

            toDistribute = (1u << (int)tableLog) - distributed;
        }

        if (distributed == maxSymbolValue + 1)
        {
            // Every symbol is poor, the data likely incompressible: the rest to the largest.
            uint maxValue = 0;
            uint maxCount = 0;
            for (uint s = 0; s <= maxSymbolValue; s++)
            {
                if (count[s] > maxCount)
                {
                    maxValue = s;
                    maxCount = count[s];
                }
            }

            normalized[maxValue] += (short)toDistribute;
            return;
        }

        if (total == 0)
        {
            // Every symbol was low enough to take one state or less: the rest one at a time.
            for (uint s = 0; toDistribute > 0; s = (s + 1) % (maxSymbolValue + 1))
            {
                if (normalized[s] > 0)
                {
                    toDistribute--;
                    normalized[s]++;
                }
            }

            return;
        }

        int vStepLog = 62 - (int)tableLog;
        ulong mid = (1UL << (vStepLog - 1)) - 1;
        ulong rStep = (((1UL << vStepLog) * toDistribute) + mid) / (uint)total;
        ulong tmpTotal = mid;
        for (uint s = 0; s <= maxSymbolValue; s++)
        {
            if (normalized[s] == NotYetAssigned)
            {
                ulong end = tmpTotal + (count[s] * rStep);
                uint start = (uint)(tmpTotal >> vStepLog);
                uint stop = (uint)(end >> vStepLog);
                uint weight = stop - start;
                if (weight < 1)
                {
                    throw new UnreachableException("FSE_normalizeM2: a symbol rounded to nothing");
                }

                normalized[s] = (short)weight;
                tmpTotal = end;
            }
        }
    }

    /// <summary>
    /// libzstd's <c>FSE_writeNCount</c>: the description <see cref="Fse.ReadNCount"/> reads, into a
    /// buffer of at least <see cref="NCountBound"/> bytes.
    /// </summary>
    /// <returns>The size of the description.</returns>
    public static nuint WriteNCount(byte* header, short* normalized, uint maxSymbolValue, uint tableLog)
    {
        Debug.Assert(tableLog is >= Fse.MinTableLog and <= MaxTableLog);
        byte* output = header;
        int tableSize = 1 << (int)tableLog;
        uint bitStream = tableLog - Fse.MinTableLog;
        int bitCount = 4;
        int remaining = tableSize + 1;
        int threshold = tableSize;
        int nbBits = (int)tableLog + 1;
        uint symbol = 0;
        uint alphabetSize = maxSymbolValue + 1;
        bool previousIsZero = false;

        while (symbol < alphabetSize && remaining > 1)
        {
            if (previousIsZero)
            {
                uint start = symbol;
                while (symbol < alphabetSize && normalized[symbol] == 0)
                {
                    symbol++;
                }

                if (symbol == alphabetSize)
                {
                    break;
                }

                while (symbol >= start + 24)
                {
                    start += 24;
                    bitStream += 0xFFFFu << bitCount;
                    output[0] = (byte)bitStream;
                    output[1] = (byte)(bitStream >> 8);
                    output += 2;
                    bitStream >>= 16;
                }

                while (symbol >= start + 3)
                {
                    start += 3;
                    bitStream += 3u << bitCount;
                    bitCount += 2;
                }

                bitStream += (symbol - start) << bitCount;
                bitCount += 2;
                if (bitCount > 16)
                {
                    output[0] = (byte)bitStream;
                    output[1] = (byte)(bitStream >> 8);
                    output += 2;
                    bitStream >>= 16;
                    bitCount -= 16;
                }
            }

            {
                int count = normalized[symbol++];
                int max = (2 * threshold) - 1 - remaining;
                remaining -= count < 0 ? -count : count;
                count++; // +1 for extra accuracy
                if (count >= threshold)
                {
                    count += max;
                }

                bitStream += (uint)count << bitCount;
                bitCount += nbBits;
                bitCount -= count < max ? 1 : 0;
                previousIsZero = count == 1;
                if (remaining < 1)
                {
                    throw new UnreachableException("FSE_writeNCount: invalid distribution");
                }

                while (remaining < threshold)
                {
                    nbBits--;
                    threshold >>= 1;
                }
            }

            if (bitCount > 16)
            {
                output[0] = (byte)bitStream;
                output[1] = (byte)(bitStream >> 8);
                output += 2;
                bitStream >>= 16;
                bitCount -= 16;
            }
        }

        if (remaining != 1)
        {
            throw new UnreachableException("FSE_writeNCount: invalid distribution");
        }

        output[0] = (byte)bitStream;
        output[1] = (byte)(bitStream >> 8);
        output += (bitCount + 7) / 8;
        return (nuint)(output - header);
    }

    /// <summary>
    /// The size of the description <see cref="WriteNCount"/> would write, without writing it: without a
    /// branch on whether a symbol is absent, a coin toss in a small block.
    /// </summary>
    public static nuint DescriptionSize(short* normalized, uint maxSymbolValue, uint tableLog)
    {
        // A symbol takes one bit more than the log2 of what remains, or as many when its count is low. The
        // first absent symbol of a run is written as any other; the run's length then takes 2 bits, and 2
        // more for every three symbols after the first. Of the run, all that counts is its place in those three.
        uint bits = 4;
        int remaining = (1 << (int)tableLog) + 1;
        int run = 0;
        for (nuint s = 0; s <= maxSymbolValue; s++)
        {
            int states = normalized[s];
            int log = BitOperations.Log2((uint)remaining);
            int width = log + (states + 1 < (2 << log) - 1 - remaining ? 0 : 1);
            int absent = states == 0 ? -1 : 0;
            int first = run == 0 ? -1 : 0;
            int fourth = run == 3 ? -1 : 0;
            bits += (uint)((width & (~absent | first)) + (2 & absent & (first | fourth)));
            run = absent & ((run & ~fourth) + 1);
            remaining -= Math.Abs(states);
        }

        nuint size = (bits + 7) >> 3;
        AssertDescriptionSize(size, normalized, maxSymbolValue, tableLog);
        return size;
    }

    /// <summary>
    /// The least a description of <paramref name="present"/> symbols up to <paramref name="maxSymbolValue"/>
    /// can take, in bits of whole bytes, whatever their counts.
    /// </summary>
    /// <remarks>
    /// The first symbol takes the table's log at least; any other the log2 of what remains, which is one
    /// more than the states left, at least one for it and one for each symbol after it: the sum of the
    /// log2 of 2 up to the number of symbols, for which rounded down there is a closed form. The absent
    /// ones take 2 bits for three.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint LeastDescriptionBits(uint present, uint maxSymbolValue, uint tableLog)
    {
        uint log = (uint)BitOperations.Log2(present);
        uint logs = ((present + 1) * log) - (2u << (int)log) + 2;
        uint absent = maxSymbolValue + 1 - present;
        return (4 + tableLog + logs + (((2 * absent) + 2) / 3) + 7) & ~7u;
    }

    /// <summary>Asserts that <see cref="DescriptionSize"/> is what <see cref="WriteNCount"/> writes, and no less than <see cref="LeastDescriptionBits"/>.</summary>
    [Conditional("DEBUG")]
    private static void AssertDescriptionSize(nuint size, short* normalized, uint maxSymbolValue, uint tableLog)
    {
        byte* header = stackalloc byte[NCountBound];
        uint present = 0;
        for (uint s = 0; s <= maxSymbolValue; s++)
        {
            present += normalized[s] != 0 ? 1u : 0u;
        }

        Debug.Assert(size == WriteNCount(header, normalized, maxSymbolValue, tableLog), "the size of the description written");
        Debug.Assert(LeastDescriptionBits(present, maxSymbolValue, tableLog) <= size << 3, "no description is smaller than the least");
    }

    /// <summary>
    /// Asserts that a distribution is one <see cref="BuildCTable"/> can spread without a check: a table of
    /// <see cref="MaxTableLog"/> bits at most, 256 symbols at most, counts that sum to the table's size.
    /// </summary>
    [Conditional("DEBUG")]
    private static void AssertDistribution(short* normalized, uint maxSymbolValue, uint tableLog)
    {
        Debug.Assert(tableLog <= MaxTableLog && maxSymbolValue <= 255, "a distribution the scratch holds");
        long cells = 0;
        for (uint s = 0; s <= maxSymbolValue; s++)
        {
            cells += normalized[s] == -1 ? 1 : normalized[s];
        }

        Debug.Assert(cells == 1L << (int)tableLog, "a distribution that fills its table");
    }

    /// <summary>
    /// libzstd's <c>FSE_buildCTable_wksp</c>: the symbols spread over the table as the decoder spreads
    /// them, then each state's successor by symbol, and each symbol's transform.
    /// </summary>
    public static void BuildCTable(FseCTable table, short* normalized, uint maxSymbolValue, uint tableLog)
    {
        Debug.Assert(tableLog < 16);

        // SAFETY: every index below follows from what the normalization guarantees: counts that sum to
        // the table's size, a count of -1 taking one cell; and from a table and symbols that fit the
        // scratch, sized for the largest.
        AssertDistribution(normalized, maxSymbolValue, tableLog);
        uint tableSize = 1u << (int)tableLog;
        uint tableMask = tableSize - 1;
        uint step = (uint)Fse.TableStep((int)tableSize);
        uint maxSV1 = maxSymbolValue + 1;
        ushort* cumul = stackalloc ushort[256 + 2];
        byte* tableSymbol = stackalloc byte[(1 << MaxTableLog) + 8];
        byte* spread = stackalloc byte[(1 << MaxTableLog) + 8];
        ushort* stateTable = table.StateTable;
        FseSymbolTransform* symbolTT = table.Symbols;
        table.TableLog = (int)tableLog;
        table.MaxSymbolValue = (int)maxSymbolValue;

        // ---- the symbols' first positions; the low-probability ones at the top of the table
        byte* lowSymbols = stackalloc byte[256 + 1];
        uint lows = 0;
        uint next = 0;
        for (uint u = 0; u < maxSV1; u++)
        {
            Debug.Assert(normalized[u] >= -1);
            uint isLow = (uint)normalized[u] >> 31;
            cumul[u] = (ushort)next;
            next += (uint)normalized[u] + (2 * isLow);
            lowSymbols[lows] = (byte)u;
            lows += isLow;
        }

        // ---- the spread: the other symbols laid down in order eight at a time, then scattered
        ulong add = 0x0101010101010101UL;
        nuint laid = 0;
        ulong value = 0;
        for (uint s = 0; s < maxSV1; s++, value += add)
        {
            int n = Math.Max((int)normalized[s], 0);
            Unsafe.WriteUnaligned(spread + laid, value);
            for (int i = 8; i < n; i += 8)
            {
                Unsafe.WriteUnaligned(spread + laid + (nuint)i, value);
            }

            laid += (nuint)n;
        }

        if (lows == 0)
        {
            uint at = 0;
            for (uint s = 0; s < tableSize; s += 2)
            {
                tableSymbol[at & tableMask] = spread[s];
                tableSymbol[(at + step) & tableMask] = spread[s + 1];
                at = (at + (2 * step)) & tableMask;
            }

            Debug.Assert(at == 0);
        }
        else
        {
            Scatter(tableSymbol, spread, step, tableSize, tableSize - lows);
            for (uint u = 0; u < lows; u++)
            {
                tableSymbol[tableSize - 1 - u] = lowSymbols[u];
            }
        }

        // ---- the state table, sorted by symbol: each state's next state
        FillStates(stateTable, tableSymbol, cumul, tableSize);

        // ---- the symbol transforms
        uint total = 0;
        for (uint s = 0; s <= maxSymbolValue; s++)
        {
            // One formula for a symbol of one state, of more, and an absent one, whose bit cost is read: as a
            // symbol of one state, but a bit more.
            uint states = (uint)Math.Abs((int)normalized[s]);
            uint absent = states == 0 ? 1u : 0u;
            uint atLeastOne = states + absent;
            uint maxBitsOut = tableLog - (uint)BitOperations.Log2(atLeastOne - 1);
            symbolTT[s].DeltaNbBits = ((maxBitsOut + absent) << 16) - (atLeastOne << (int)maxBitsOut);
            symbolTT[s].DeltaFindState = (int)(total - states);
            total += states;
        }
    }

    /// <summary>
    /// The symbols laid down in <paramref name="spread"/> to the first <paramref name="cells"/> cells of a table, a
    /// step apart. The other cells are the low-probability symbols': they get the next symbol like the others,
    /// which then stays the next, rather than be skipped by a branch on where the step falls.
    /// </summary>
    /// <remarks>Out of line, as the next one, where the JIT keeps all it needs in registers.</remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Scatter(byte* table, byte* spread, uint step, uint tableSize, uint cells)
    {
        nuint position = 0;
        for (uint left = tableSize; left != 0; left--)
        {
            table[position] = *spread;
            spread += position < cells ? 1 : 0;
            position = (position + step) & (tableSize - 1);
        }

        Debug.Assert(position == 0, "a step that reaches every cell");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FillStates(ushort* states, byte* symbols, ushort* next, uint tableSize)
    {
        for (nuint u = 0; u < tableSize; u++)
        {
            nuint symbol = symbols[u];
            nuint place = next[symbol];
            next[symbol] = (ushort)(place + 1);
            states[place] = (ushort)(tableSize + u);
        }
    }

    /// <summary>libzstd's <c>FSE_buildCTable_rle</c>: one symbol, which takes no bit.</summary>
    public static void BuildCTableRle(FseCTable table, byte symbol)
    {
        table.TableLog = 0;
        table.MaxSymbolValue = symbol;
        table.StateTable[0] = 0;
        table.StateTable[1] = 0;
        table.Symbols[symbol].DeltaNbBits = 0;
        table.Symbols[symbol].DeltaFindState = 0;
    }

    /// <summary>
    /// libzstd's <c>FSE_compress_usingCTable</c>: <paramref name="source"/> encoded backward with two
    /// interleaved states, as <see cref="Fse.DecodeHuffmanWeights"/> decodes it.
    /// </summary>
    /// <returns>The size of the stream, or 0 when it does not fit or is too short.</returns>
    public static nuint Compress(byte* destination, nuint capacity, byte* source, nuint size, FseCTable table)
    {
        if (size <= 2)
        {
            return 0;
        }

        var bits = new BitWriter(destination, capacity);
        if (!bits.IsValid)
        {
            return 0;
        }

        byte* ip = source + size;
        FseState state1;
        FseState state2;
        if ((size & 1) != 0)
        {
            state1 = new FseState(table, *--ip);
            state2 = new FseState(table, *--ip);
            state1.Encode(ref bits, *--ip);
            bits.Flush();
        }
        else
        {
            state2 = new FseState(table, *--ip);
            state1 = new FseState(table, *--ip);
        }

        size -= 2;
        if ((size & 2) != 0)
        {
            state2.Encode(ref bits, *--ip);
            state1.Encode(ref bits, *--ip);
            bits.Flush();
        }

        while (ip > source)
        {
            state2.Encode(ref bits, *--ip);
            state1.Encode(ref bits, *--ip);
            state2.Encode(ref bits, *--ip);
            state1.Encode(ref bits, *--ip);
            bits.Flush();
        }

        state2.Flush(ref bits);
        state1.Flush(ref bits);
        return bits.Close();
    }

    /// <summary>
    /// libzstd's <c>FSE_bitCost</c>: a symbol's cost in the table, in bits with
    /// <paramref name="accuracyLog"/> fractional bits; an absent symbol costs <c>tableLog + 1</c> bits.
    /// </summary>
    public static uint BitCost(FseSymbolTransform* symbols, uint tableLog, uint symbol, int accuracyLog)
    {
        uint minNbBits = symbols[symbol].DeltaNbBits >> 16;
        uint threshold = (minNbBits + 1) << 16;
        uint tableSize = 1u << (int)tableLog;
        uint deltaFromThreshold = threshold - (symbols[symbol].DeltaNbBits + tableSize);
        uint normalizedDeltaFromThreshold = (deltaFromThreshold << accuracyLog) >> (int)tableLog;
        uint bitMultiplier = 1u << accuracyLog;
        return ((minNbBits + 1) * bitMultiplier) - normalizedDeltaFromThreshold;
    }
}
