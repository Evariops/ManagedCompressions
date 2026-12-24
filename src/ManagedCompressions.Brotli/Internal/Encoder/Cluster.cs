using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace ManagedCompressions.Brotli.Internal;

/// <summary>brotli's <c>HistogramPair</c>: two clusters, and what merging them saves.</summary>
internal struct HistogramPair
{
    public uint Idx1;
    public uint Idx2;
    public double CostCombo;
    public double CostDiff;
}

/// <summary>
/// brotli's histogram costs and clustering (<c>c/enc/bit_cost_inc.h</c>, <c>c/enc/cluster_inc.h</c>):
/// the cost of a histogram's prefix code, and the greedy merges of histograms that save the most bits.
/// </summary>
internal static unsafe class Cluster
{
    /// <summary>More than any cost: no limit to one.</summary>
    public const double NoLimit = double.PositiveInfinity;

    /// <summary>The least the code of five symbols or more takes, but for the symbols themselves.</summary>
    private const double LeastCodeCost = 20;

    /// <summary>The bits a symbol may take, by its share of a count below 2^32, are fewer.</summary>
    private const int MaxDepths = 40;

    /// <summary>The counts whose cost is asked: a histogram's, or the sum of two's, which is not written anywhere.</summary>
    private interface ICounts
    {
        uint this[nuint symbol] { get; }

        /// <summary>A bit for each of 32 symbols from <paramref name="symbol"/> on, set if it occurs.</summary>
        uint Present(nuint symbol);
    }

    private readonly struct One(uint* data) : ICounts
    {
        public uint this[nuint symbol]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => data[symbol];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint Present(nuint symbol) => EntropyEncode.Present32(data + symbol, data + symbol);
    }

    private readonly struct Both(uint* data, uint* other) : ICounts
    {
        public uint this[nuint symbol]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => data[symbol] + other[symbol];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint Present(nuint symbol) => EntropyEncode.Present32(data + symbol, other + symbol);
    }

    /// <summary>Where the logarithms of the counts come from.</summary>
    private interface ILog2
    {
        static abstract double Of(uint count);
    }

    /// <summary>The table, that has those of counts below 256: without a call, all a loop needs stays in registers.</summary>
    private readonly struct SmallLog2 : ILog2
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double Of(uint count) => FastLog.TableLog2(count);
    }

    private readonly struct AnyLog2 : ILog2
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double Of(uint count) => FastLog.FastLog2(count);
    }

    /// <summary>brotli's <c>BrotliPopulationCost</c>: the bits of a histogram's symbols and of its code.</summary>
    public static double PopulationCost<T>(T* histogram)
        where T : unmanaged, IHistogram =>
        PopulationCost(new One(Histogram.Data(histogram)), T.DataSize, *Histogram.TotalCount(histogram), 0, NoLimit);

    /// <summary>The cost of the sum of two histograms, or any cost whose excess over <paramref name="less"/> is not below <paramref name="limit"/>.</summary>
    private static double PopulationCost<T>(T* histogram, T* other, double less, double limit)
        where T : unmanaged, IHistogram =>
        PopulationCost(new Both(Histogram.Data(histogram), Histogram.Data(other)), T.DataSize, *Histogram.TotalCount(histogram) + *Histogram.TotalCount(other), less, limit);

    private static double PopulationCost<TCounts>(TCounts data, int dataSize, nuint totalCount, double less, double limit)
        where TCounts : struct, ICounts
    {
        const double oneSymbolHistogramCost = 12;
        if (totalCount == 0)
        {
            return oneSymbolHistogramCost;
        }

        return totalCount < FastLog.TableSize
            ? PopulationCost<TCounts, SmallLog2>(data, (nuint)dataSize, totalCount, less, limit)
            : PopulationCost<TCounts, AnyLog2>(data, (nuint)dataSize, totalCount, less, limit);
    }

    private static double PopulationCost<TCounts, TLog2>(TCounts data, nuint dataSize, nuint totalCount, double less, double limit)
        where TCounts : struct, ICounts
        where TLog2 : struct, ILog2
    {
        // The entropy, and the code length code's histogram, with the zero repeat code 17 but not 16. The
        // symbols that occur are read off a map of bits; the zeros before each are what its index skips.
        uint* depthHisto = stackalloc uint[MaxDepths];
        new Span<uint>(depthHisto, MaxDepths).Clear();
        double log2Total = FastLog.FastLog2(totalCount);
        double bits = 0.0;
        int count = 0;
        nuint next = 0;
        uint singleZeros = 0;
        uint repeatCodes = 0;
        for (nuint start = 0; start < dataSize; start += 64)
        {
            ulong present = data.Present(start);
            if (start + 32 < dataSize)
            {
                present |= (ulong)data.Present(start + 32) << 32;
            }

            count += BitOperations.PopCount(present);
            for (; present != 0; present &= present - 1)
            {
                nuint symbol = start + (nuint)BitOperations.TrailingZeroCount(present);
                uint zeros = (uint)(symbol - next);
                next = symbol + 1;

                // Up to two zeros, a code each; up to nine, a repeat code of 3 bits, and one more for each 3
                // bits more of their number. Which it is, nothing foretells: arithmetic, but for the last.
                uint repeated = (2 - zeros) >> 31;
                singleZeros += zeros & (repeated - 1);
                repeatCodes += repeated;
                bits += BitConverter.UInt64BitsToDouble(BitConverter.DoubleToUInt64Bits(3.0) & (0UL - repeated));
                if (zeros > 9)
                {
                    for (uint reps = (zeros - 2) >> 3; reps > 0; reps >>= 3)
                    {
                        ++repeatCodes;
                        bits += 3;
                    }
                }

                uint n = data[symbol];
                double log2P = log2Total - TLog2.Of(n);
                bits += (double)(long)n * log2P;
                ++depthHisto[(nuint)(uint)double.ConvertToIntegerNative<int>(log2P + 0.5)];
            }

            // The bits only grow from there on, and the code takes some more: this many symbols have no form of
            // their own.
            if (count > 4 && bits + LeastCodeCost - less >= limit)
            {
                return double.PositiveInfinity;
            }
        }

        if (count <= 4)
        {
            return FewSymbolsCost(data, dataSize, totalCount, count);
        }

        // No code is longer than 15 bits.
        for (int i = 16; i < MaxDepths; i++)
        {
            depthHisto[15] += depthHisto[i];
        }

        depthHisto[0] += singleZeros;
        depthHisto[16] = 0;
        depthHisto[Prefix.RepeatZeroCodeLength] = repeatCodes;
        int maxDepth = 15;
        while (maxDepth > 1 && depthHisto[maxDepth] == 0)
        {
            maxDepth--;
        }

        bits += (double)(18 + (2 * maxDepth));
        bits += FastLog.BitsEntropy(depthHisto, Prefix.NumCodeLengthCodes);
        return bits;
    }

    /// <summary>The cost of a histogram of four symbols or fewer: such codes have a form of their own.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double FewSymbolsCost<TCounts>(TCounts data, nuint dataSize, nuint totalCount, int count)
        where TCounts : struct, ICounts
    {
        const double oneSymbolHistogramCost = 12;
        const double twoSymbolHistogramCost = 20;
        const double threeSymbolHistogramCost = 28;
        const double fourSymbolHistogramCost = 37;
        if (count == 1)
        {
            return oneSymbolHistogramCost;
        }

        if (count == 2)
        {
            return twoSymbolHistogramCost + (double)totalCount;
        }

        // The counts, the greatest first.
        Span<uint> histo = stackalloc uint[4];
        histo.Clear();
        int found = 0;
        for (nuint start = 0; start < dataSize; start += 32)
        {
            for (uint present = data.Present(start); present != 0; present &= present - 1)
            {
                histo[found++] = data[start + (nuint)BitOperations.TrailingZeroCount(present)];
            }
        }

        histo.Sort();
        histo.Reverse();
        if (count == 3)
        {
            return threeSymbolHistogramCost + (2 * (histo[0] + histo[1] + histo[2])) - histo[0];
        }

        uint h23 = histo[2] + histo[3];
        uint histomax = Math.Max(h23, histo[0]);
        return fourSymbolHistogramCost + (3 * h23) + (2 * (histo[0] + histo[1])) - histomax;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HistogramPairIsLess(HistogramPair* p1, HistogramPair* p2)
    {
        if (p1->CostDiff != p2->CostDiff)
        {
            return p1->CostDiff > p2->CostDiff;
        }

        return p1->Idx2 - p1->Idx1 > p2->Idx2 - p2->Idx1;
    }

    /// <summary>brotli's <c>ClusterCostDiff</c>: the context map's entropy saved by merging two clusters.</summary>
    private static double ClusterCostDiff(nuint sizeA, nuint sizeB)
    {
        nuint sizeC = sizeA + sizeB;
        return ((double)sizeA * FastLog.FastLog2(sizeA)) + ((double)sizeB * FastLog.FastLog2(sizeB)) - ((double)sizeC * FastLog.FastLog2(sizeC));
    }

    /// <summary>brotli's <c>BrotliCompareAndPushToQueue</c>.</summary>
    private static void CompareAndPushToQueue<T>(T* output, uint* clusterSize, uint idx1, uint idx2, nuint maxNumPairs, HistogramPair* pairs, ref nuint numPairs)
        where T : unmanaged, IHistogram
    {
        bool isGoodPair = false;
        HistogramPair p;
        if (idx1 == idx2)
        {
            return;
        }

        if (idx2 < idx1)
        {
            (idx1, idx2) = (idx2, idx1);
        }

        p.Idx1 = idx1;
        p.Idx2 = idx2;
        p.CostCombo = 0;
        p.CostDiff = 0.5 * ClusterCostDiff(clusterSize[idx1], clusterSize[idx2]);
        p.CostDiff -= *Histogram.BitCost(output + idx1);
        p.CostDiff -= *Histogram.BitCost(output + idx2);
        if (*Histogram.TotalCount(output + idx1) == 0)
        {
            p.CostCombo = *Histogram.BitCost(output + idx2);
            isGoodPair = true;
        }
        else if (*Histogram.TotalCount(output + idx2) == 0)
        {
            p.CostCombo = *Histogram.BitCost(output + idx1);
            isGoodPair = true;
        }
        else
        {
            double threshold = numPairs == 0 ? 1e99 : Math.Max(0.0, pairs[0].CostDiff);
            double limit = threshold - p.CostDiff;
            double costCombo = PopulationCost(output + idx1, output + idx2, 0, limit);
            if (costCombo < limit)
            {
                p.CostCombo = costCombo;
                isGoodPair = true;
            }
        }

        if (isGoodPair)
        {
            p.CostDiff += p.CostCombo;
            if (numPairs > 0 && HistogramPairIsLess(pairs, &p))
            {
                // The new top of the queue.
                if (numPairs < maxNumPairs)
                {
                    pairs[numPairs] = pairs[0];
                    ++numPairs;
                }

                pairs[0] = p;
            }
            else if (numPairs < maxNumPairs)
            {
                pairs[numPairs] = p;
                ++numPairs;
            }
        }
    }

    /// <summary>brotli's <c>BrotliHistogramCombine</c>: merges the best pairs until none saves bits, or to <paramref name="maxClusters"/>.</summary>
    public static nuint HistogramCombine<T>(T* output, uint* clusterSize, uint* symbols, uint* clusters, HistogramPair* pairs, nuint numClusters, nuint symbolsSize, nuint maxClusters, nuint maxNumPairs)
        where T : unmanaged, IHistogram
    {
        double costDiffThreshold = 0.0;
        nuint minClusterSize = 1;
        nuint numPairs = 0;
        for (nuint idx1 = 0; idx1 < numClusters; ++idx1)
        {
            for (nuint idx2 = idx1 + 1; idx2 < numClusters; ++idx2)
            {
                CompareAndPushToQueue(output, clusterSize, clusters[idx1], clusters[idx2], maxNumPairs, pairs, ref numPairs);
            }
        }

        while (numClusters > minClusterSize)
        {
            if (pairs[0].CostDiff >= costDiffThreshold)
            {
                costDiffThreshold = 1e99;
                minClusterSize = maxClusters;
                continue;
            }

            // The best pair, at the top.
            uint bestIdx1 = pairs[0].Idx1;
            uint bestIdx2 = pairs[0].Idx2;
            Histogram.AddHistogram(output + bestIdx1, output + bestIdx2);
            *Histogram.BitCost(output + bestIdx1) = pairs[0].CostCombo;
            clusterSize[bestIdx1] += clusterSize[bestIdx2];
            for (nuint i = 0; i < symbolsSize; ++i)
            {
                if (symbols[i] == bestIdx2)
                {
                    symbols[i] = bestIdx1;
                }
            }

            for (nuint i = 0; i < numClusters; ++i)
            {
                if (clusters[i] == bestIdx2)
                {
                    Buffer.MemoryCopy(clusters + i + 1, clusters + i, (numClusters - i - 1) * sizeof(uint), (numClusters - i - 1) * sizeof(uint));
                    break;
                }
            }

            --numClusters;
            {
                // The pairs of either cluster go.
                nuint copyToIdx = 0;
                for (nuint i = 0; i < numPairs; ++i)
                {
                    HistogramPair* p = pairs + i;
                    if (p->Idx1 == bestIdx1 || p->Idx2 == bestIdx1 || p->Idx1 == bestIdx2 || p->Idx2 == bestIdx2)
                    {
                        continue;
                    }

                    if (HistogramPairIsLess(pairs, p))
                    {
                        HistogramPair front = pairs[0];
                        pairs[0] = *p;
                        pairs[copyToIdx] = front;
                    }
                    else
                    {
                        pairs[copyToIdx] = *p;
                    }

                    ++copyToIdx;
                }

                numPairs = copyToIdx;
            }

            // The pairs of the merged cluster.
            for (nuint i = 0; i < numClusters; ++i)
            {
                CompareAndPushToQueue(output, clusterSize, bestIdx1, clusters[i], maxNumPairs, pairs, ref numPairs);
            }
        }

        return numClusters;
    }

    /// <summary>
    /// brotli's <c>BrotliHistogramBitCostDistance</c>: the bits moving a histogram into a candidate costs, or
    /// any number not below <paramref name="limit"/> when they are not.
    /// </summary>
    public static double HistogramBitCostDistance<T>(T* histogram, T* candidate, double limit)
        where T : unmanaged, IHistogram
    {
        if (*Histogram.TotalCount(histogram) == 0)
        {
            return 0.0;
        }

        double candidateCost = *Histogram.BitCost(candidate);
        return PopulationCost(histogram, candidate, candidateCost, limit) - candidateCost;
    }

    /// <summary>brotli's <c>BrotliHistogramRemap</c>: each input to its best cluster, and the clusters rebuilt.</summary>
    private static void HistogramRemap<T>(T* input, nuint inSize, uint* clusters, nuint numClusters, T* output, uint* symbols)
        where T : unmanaged, IHistogram
    {
        for (nuint i = 0; i < inSize; ++i)
        {
            uint bestOut = i == 0 ? symbols[0] : symbols[i - 1];
            double bestBits = HistogramBitCostDistance(input + i, output + bestOut, NoLimit);
            for (nuint j = 0; j < numClusters; ++j)
            {
                double curBits = HistogramBitCostDistance(input + i, output + clusters[j], bestBits);
                if (curBits < bestBits)
                {
                    bestBits = curBits;
                    bestOut = clusters[j];
                }
            }

            symbols[i] = bestOut;
        }

        for (nuint i = 0; i < numClusters; ++i)
        {
            Histogram.Clear(output + clusters[i]);
        }

        for (nuint i = 0; i < inSize; ++i)
        {
            Histogram.AddHistogram(output + symbols[i], input + i);
        }
    }

    /// <summary>brotli's <c>BrotliHistogramReindex</c>: the clusters renumbered in their first use's order.</summary>
    private static nuint HistogramReindex<T>(ClusterArena arena, T* output, uint* symbols, nuint length)
        where T : unmanaged, IHistogram
    {
        const uint invalidIndex = uint.MaxValue;
        uint* newIndex = arena.NewIndex(length);
        for (nuint i = 0; i < length; ++i)
        {
            newIndex[i] = invalidIndex;
        }

        uint nextIndex = 0;
        for (nuint i = 0; i < length; ++i)
        {
            if (newIndex[symbols[i]] == invalidIndex)
            {
                newIndex[symbols[i]] = nextIndex;
                ++nextIndex;
            }
        }

        T* tmp = (T*)arena.Histograms((nuint)sizeof(T) * nextIndex);
        nextIndex = 0;
        for (nuint i = 0; i < length; ++i)
        {
            if (newIndex[symbols[i]] == nextIndex)
            {
                tmp[nextIndex] = output[symbols[i]];
                ++nextIndex;
            }

            symbols[i] = newIndex[symbols[i]];
        }

        for (nuint i = 0; i < nextIndex; ++i)
        {
            output[i] = tmp[i];
        }

        return nextIndex;
    }

    /// <summary>
    /// brotli's <c>BrotliClusterHistograms</c>: <paramref name="input"/>'s histograms merged into at most
    /// <paramref name="maxHistograms"/>, in <paramref name="output"/>, with the map of each to its cluster.
    /// </summary>
    public static void ClusterHistograms<T>(ClusterArena arena, T* input, nuint inSize, nuint maxHistograms, T* output, out nuint outSize, uint* histogramSymbols)
        where T : unmanaged, IHistogram
    {
        uint* clusterSize = arena.ClusterSize(inSize);
        uint* clusters = arena.Clusters(inSize);
        nuint numClusters = 0;
        const nuint maxInputHistograms = 64;
        nuint pairsCapacity = maxInputHistograms * maxInputHistograms / 2;
        HistogramPair* pairs = arena.Pairs(pairsCapacity + 1);
        for (nuint i = 0; i < inSize; ++i)
        {
            clusterSize[i] = 1;
        }

        for (nuint i = 0; i < inSize; ++i)
        {
            output[i] = input[i];
            *Histogram.BitCost(output + i) = PopulationCost(input + i);
            histogramSymbols[i] = (uint)i;
        }

        for (nuint i = 0; i < inSize; i += maxInputHistograms)
        {
            nuint numToCombine = Math.Min(inSize - i, maxInputHistograms);
            for (nuint j = 0; j < numToCombine; ++j)
            {
                clusters[numClusters + j] = (uint)(i + j);
            }

            nuint numNewClusters = HistogramCombine(output, clusterSize, histogramSymbols + i, clusters + numClusters, pairs, numToCombine, numToCombine, maxHistograms, pairsCapacity);
            numClusters += numNewClusters;
        }

        {
            // The second pass: a bounded number of pairs.
            nuint maxNumPairs = Math.Min(64 * numClusters, numClusters / 2 * numClusters);
            if (pairsCapacity < maxNumPairs + 1)
            {
                pairs = arena.GrowPairs(pairsCapacity + 1, maxNumPairs + 1);
            }

            numClusters = HistogramCombine(output, clusterSize, histogramSymbols, clusters, pairs, numClusters, inSize, maxHistograms, maxNumPairs);
        }

        HistogramRemap(input, inSize, clusters, numClusters, output, histogramSymbols);
        outSize = HistogramReindex(arena, output, histogramSymbols, inSize);
    }
}

/// <summary>The memory of the clustering: brotli's allocations, pinned and kept.</summary>
internal sealed unsafe class ClusterArena
{
    private readonly PinnedBuffer<uint> _clusterSize = new();
    private readonly PinnedBuffer<uint> _clusters = new();
    private readonly PinnedBuffer<uint> _newIndex = new();
    private readonly PinnedBuffer<HistogramPair> _pairs = new();
    private readonly PinnedBuffer<HistogramPair> _pairsGrown = new();
    private readonly PinnedBuffer<byte> _histograms = new();

    /// <summary>The bytes the arena holds.</summary>
    public long RetainedBytes =>
        _clusterSize.Bytes + _clusters.Bytes + _newIndex.Bytes + _pairs.Bytes + _pairsGrown.Bytes + _histograms.Bytes;

    public uint* ClusterSize(nuint count) => _clusterSize.Ensure(count);

    public uint* Clusters(nuint count) => _clusters.Ensure(count);

    public uint* NewIndex(nuint count) => _newIndex.Ensure(count);

    public HistogramPair* Pairs(nuint count) => _pairs.Ensure(count);

    /// <summary>brotli's <c>BROTLI_ENSURE_CAPACITY</c> of the pairs: a larger array, which keeps the first <paramref name="keep"/>.</summary>
    public HistogramPair* GrowPairs(nuint keep, nuint count)
    {
        HistogramPair* grown = _pairsGrown.Ensure(count);
        Buffer.MemoryCopy(_pairs.Ensure(keep), grown, keep * (nuint)sizeof(HistogramPair), keep * (nuint)sizeof(HistogramPair));
        return grown;
    }

    public byte* Histograms(nuint bytes) => _histograms.Ensure(bytes);
}
