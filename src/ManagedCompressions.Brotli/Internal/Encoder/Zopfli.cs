using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace ManagedCompressions.Brotli.Internal;

/// <summary>
/// brotli's <c>ZopfliNode</c>: the best way found to reach a position, and the next command's length once the
/// path is chosen. Its cost is apart, among those of the next positions, which are compared several at once.
/// </summary>
internal struct ZopfliNode
{
    /// <summary>The copy length in the low 25 bits, and 9 plus the length less the length code in the high 7.</summary>
    public uint Length;

    public uint Distance;

    /// <summary>The insert length in the low 27 bits, and the short distance code plus 1 in the high 5.</summary>
    public uint DcodeInsertLength;

    public uint Next;

    public readonly uint CopyLength => Length & 0x1FFFFFF;

    public readonly uint LengthCode => CopyLength + 9u - (Length >> 25);

    public readonly uint DistanceCode
    {
        get
        {
            uint shortCode = DcodeInsertLength >> 27;
            return shortCode == 0 ? Distance + Prefix.NumDistanceShortCodes - 1 : shortCode - 1;
        }
    }

    public readonly uint CommandLength => CopyLength + (DcodeInsertLength & 0x7FFFFFF);
}

/// <summary>
/// brotli's Zopfli (<c>c/enc/backward_references_hq.c</c>): the shortest path of commands under a cost
/// model, over every match the binary tree and the dictionary find; quality 11 runs it twice, its second
/// cost model taken from the first's commands.
/// </summary>
internal sealed unsafe class Zopfli
{
    private const float Infinity = 1.7e38f;
    private const int MaxEffectiveDistanceAlphabetSize = 544;
    private const int LongCopyQuickStep = 16384;
    private const int MaxZopfliLenQuality10 = 150;
    private const int MaxZopfliLenQuality11 = 325;

    /// <summary>The lengths whose costs are compared at once.</summary>
    private const int LengthsAtOnce = 8;

    /// <summary>The lengths whose costs are tabulated: those tried one by one up to the match's.</summary>
    private const int PricedLengths = MaxZopfliLenQuality11 + 1 + LengthsAtOnce;

    /// <summary>The lengths <see cref="CopyLengthCodes"/> holds: from 2118 on, the copy code is 23.</summary>
    private const int CopyLengthCodesSize = 2118;

    private static readonly byte[] CopyLengthCodesArray = BuildCopyLengthCodes();
    private static readonly ushort[] CommandCodesArray = BuildCommandCodes();

    /// <summary><see cref="Commands.GetCopyLengthCode"/> of the lengths 2 to 2117.</summary>
    private static readonly byte* CopyLengthCodes = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(CopyLengthCodesArray));

    /// <summary><see cref="Commands.CombineLengthCodes"/> of each insert code times 24 plus copy code, without the last distance.</summary>
    private static readonly ushort* CommandCodes = (ushort*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(CommandCodesArray));

    private static byte[] BuildCopyLengthCodes()
    {
        byte[] codes = GC.AllocateArray<byte>(CopyLengthCodesSize, pinned: true);
        for (int len = 2; len < CopyLengthCodesSize; len++)
        {
            codes[len] = (byte)Commands.GetCopyLengthCode((nuint)len);
        }

        return codes;
    }

    private static ushort[] BuildCommandCodes()
    {
        ushort[] codes = GC.AllocateArray<ushort>(24 * 24, pinned: true);
        for (uint insCode = 0; insCode < 24; insCode++)
        {
            for (uint copyCode = 0; copyCode < 24; copyCode++)
            {
                codes[(insCode * 24) + copyCode] = Commands.CombineLengthCodes(insCode, copyCode, false);
            }
        }

        return codes;
    }

    private static ReadOnlySpan<byte> DistanceCacheIndex => [0, 1, 2, 3, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 1];

    private static ReadOnlySpan<sbyte> DistanceCacheOffset => [0, 0, 0, 0, -1, 1, -2, 2, -3, 3, -1, 1, -2, 2, -3, 3];

    private readonly PinnedBuffer<ZopfliNode> _nodes = new();
    private readonly PinnedBuffer<BackwardMatch> _matches = new();
    private readonly PinnedBuffer<uint> _numMatches = new();
    private readonly PinnedBuffer<ushort> _symbols = new();
    private readonly PinnedBuffer<float> _literalCosts = new();
    private readonly PinnedBuffer<float> _costDist = new();
    private readonly PinnedBuffer<float> _costCmd = new();
    private readonly PinnedBuffer<nuint> _literalHistograms = new();
    private readonly PinnedBuffer<uint> _arena = new();
    private readonly PinnedBuffer<Start> _starts = new();
    private readonly PinnedBuffer<float> _costs = new();
    private readonly PinnedBuffer<Vector128<int>> _lastDistances = new();
    private readonly PinnedBuffer<float> _lengthCosts = new();

    /// <summary>The bytes the parser's buffers hold.</summary>
    public long RetainedBytes =>
        _nodes.Bytes + _matches.Bytes + _numMatches.Bytes + _symbols.Bytes + _literalCosts.Bytes + _costDist.Bytes + _costCmd.Bytes
        + _literalHistograms.Bytes + _arena.Bytes + _starts.Bytes + _costs.Bytes + _lastDistances.Bytes + _lengthCosts.Bytes;

    private int _quality;
    private int _lgwin;
    private DistanceParams _dist;

    // The cost model: brotli's ZopfliCostModel.
    private float* _costCmdP;
    private float* _costDistP;
    private uint _distanceHistogramSize;
    private float* _literalCostsP;
    private float _minCostCmd;
    private nuint _numBytes;

    /// <summary>The cost of each position's best way.</summary>
    private float* _costsP;

    /// <summary>The last four distances on the best way to each position a command may start from.</summary>
    private Vector128<int>* _lastDistancesP;

    /// <summary>The extra bits of the copy lengths, then for each insert code the costs of its commands by copy length.</summary>
    private float* _lengthCostsP;

    /// <summary>A position a command may start from, and brotli's <c>costdiff</c>: its cost less its literals'.</summary>
    private struct Start
    {
        public uint Pos;
        public float Costdiff;
    }

    /// <summary>
    /// brotli's <c>StartPosQueue</c>: the start positions of the smallest cost differences, the last found
    /// first among equals. brotli keeps 8 and reads the first 1 or 5; those are all there is here.
    /// </summary>
    private struct Starts
    {
        public Start* First;
        public nuint Count;
        public nuint Capacity;

        public void Push(uint pos, float costdiff)
        {
            Start* q = First;
            nuint i = Count;
            if (i == Capacity)
            {
                if (q[--i].Costdiff < costdiff)
                {
                    return;
                }
            }
            else
            {
                Count = i + 1;
            }

            for (; i > 0 && !(q[i - 1].Costdiff < costdiff); --i)
            {
                q[i] = q[i - 1];
            }

            q[i].Pos = pos;
            q[i].Costdiff = costdiff;
        }
    }

    public void Setup(int quality, int lgwin)
    {
        _quality = quality;
        _lgwin = lgwin;
    }

    /// <summary>The length above which a match is taken for its longest copy only, and covers the positions after it.</summary>
    public static nuint MaxZopfliLen(int quality) => quality <= 10 ? (nuint)MaxZopfliLenQuality10 : MaxZopfliLenQuality11;

    private nuint MaxZopfliCandidates => _quality <= 10 ? 1u : 5u;

    private nuint MaxBackwardLimit => ((nuint)1 << _lgwin) - Prefix.WindowGap;

    private static void InitZopfliNodes(ZopfliNode* array, nuint length)
    {
        ZopfliNode stub = default;
        stub.Length = 1;
        stub.Distance = 0;
        stub.DcodeInsertLength = 0;
        new Span<ZopfliNode>(array, checked((int)length)).Fill(stub);
    }

    /// <summary>The nodes and their costs, before any way is found.</summary>
    private ZopfliNode* NewNodes(nuint numBytes)
    {
        ZopfliNode* nodes = _nodes.Ensure(numBytes + 1);
        InitZopfliNodes(nodes, numBytes + 1);
        _lastDistancesP = _lastDistances.Ensure(numBytes + 1);
        _costsP = _costs.Ensure(numBytes + 1 + LengthsAtOnce);

        // SAFETY: the costs past the last position stay infinite: no comparison of several goes past them.
        new Span<float>(_costsP, checked((int)numBytes + 1 + LengthsAtOnce)).Fill(Infinity);
        return nodes;
    }

    /// <summary>The costs of the commands by insert code and copy length, from those of the commands' symbols.</summary>
    private void SetLengthCosts()
    {
        float* costs = _lengthCosts.Ensure(25 * PricedLengths);
        float* costCmd = _costCmdP;
        _lengthCostsP = costs;
        for (nuint len = 0; len < PricedLengths; len++)
        {
            costs[len] = (float)Commands.GetCopyExtra(CopyLengthCodes[len]);
        }

        for (nuint insCode = 0; insCode < 24; insCode++)
        {
            costs += PricedLengths;
            for (nuint len = 0; len < PricedLengths; len++)
            {
                costs[len] = costCmd[CommandCodes[(insCode * 24) + CopyLengthCodes[len]]];
            }
        }
    }

    /// <summary>brotli's <c>InitZopfliCostModel</c>.</summary>
    private void InitCostModel(nuint numBytes)
    {
        _numBytes = numBytes;
        _literalCostsP = _literalCosts.Ensure(numBytes + 2);
        _costDistP = _costDist.Ensure(_dist.AlphabetSizeLimit);
        _costCmdP = _costCmd.Ensure(Prefix.NumCommandSymbols);
        _distanceHistogramSize = _dist.AlphabetSizeLimit;
    }

    /// <summary>brotli's <c>SetCost</c>: the bits of each symbol of a histogram, as floats.</summary>
    private static void SetCost(uint* histogram, nuint histogramSize, bool literalHistogram, float* cost)
    {
        nuint sum = 0;
        for (nuint i = 0; i < histogramSize; i++)
        {
            sum += histogram[i];
        }

        float log2Sum = (float)FastLog.FastLog2(sum);
        nuint missingSymbolSum = sum;
        if (!literalHistogram)
        {
            for (nuint i = 0; i < histogramSize; i++)
            {
                if (histogram[i] == 0)
                {
                    missingSymbolSum++;
                }
            }
        }

        float missingSymbolCost = (float)FastLog.FastLog2(missingSymbolSum) + 2;
        for (nuint i = 0; i < histogramSize; i++)
        {
            if (histogram[i] == 0)
            {
                cost[i] = missingSymbolCost;
                continue;
            }

            cost[i] = log2Sum - (float)FastLog.FastLog2(histogram[i]);
            if (cost[i] < 1)
            {
                cost[i] = 1;
            }
        }
    }

    /// <summary>brotli's <c>ZopfliCostModelSetFromCommands</c>: the costs of the histograms of the first pass's commands.</summary>
    private void SetCostModelFromCommands(nuint position, byte* ringBuffer, nuint ringBufferMask, Command* commands, nuint numCommands, nuint lastInsertLen)
    {
        uint* arena = _arena.Ensure(Prefix.NumLiteralSymbols + Prefix.NumCommandSymbols + MaxEffectiveDistanceAlphabetSize + Prefix.NumLiteralSymbols);
        uint* histogramLiteral = arena;
        uint* histogramCmd = histogramLiteral + Prefix.NumLiteralSymbols;
        uint* histogramDist = histogramCmd + Prefix.NumCommandSymbols;
        float* costLiteral = (float*)(histogramDist + MaxEffectiveDistanceAlphabetSize);
        nuint pos = position - lastInsertLen;
        float minCostCmd = Infinity;
        float* costCmd = _costCmdP;
        new Span<uint>(arena, Prefix.NumLiteralSymbols + Prefix.NumCommandSymbols + MaxEffectiveDistanceAlphabetSize).Clear();
        for (nuint i = 0; i < numCommands; i++)
        {
            nuint insLength = commands[i].InsertLen;
            nuint copyLength = Commands.CopyLen(commands + i);
            nuint distCode = (nuint)(commands[i].DistPrefix & 0x3FF);
            nuint cmdCode = commands[i].CmdPrefix;
            histogramCmd[cmdCode]++;
            if (cmdCode >= 128)
            {
                histogramDist[distCode]++;
            }

            for (nuint j = 0; j < insLength; j++)
            {
                histogramLiteral[ringBuffer[(pos + j) & ringBufferMask]]++;
            }

            pos += insLength + copyLength;
        }

        SetCost(histogramLiteral, Prefix.NumLiteralSymbols, true, costLiteral);
        SetCost(histogramCmd, Prefix.NumCommandSymbols, false, costCmd);
        SetCost(histogramDist, _distanceHistogramSize, false, _costDistP);
        for (nuint i = 0; i < Prefix.NumCommandSymbols; ++i)
        {
            minCostCmd = Math.Min(minCostCmd, costCmd[i]);
        }

        _minCostCmd = minCostCmd;
        {
            float* literalCosts = _literalCostsP;
            float literalCarry = 0.0f;
            nuint numBytes = _numBytes;
            literalCosts[0] = 0.0f;
            for (nuint i = 0; i < numBytes; ++i)
            {
                literalCarry += costLiteral[ringBuffer[(position + i) & ringBufferMask]];
                literalCosts[i + 1] = literalCosts[i] + literalCarry;
                literalCarry -= literalCosts[i + 1] - literalCosts[i];
            }
        }
    }

    /// <summary>brotli's <c>ZopfliCostModelSetFromLiteralCosts</c>: the literals' estimated costs, and fixed command and distance costs.</summary>
    private void SetCostModelFromLiteralCosts(nuint position, byte* ringBuffer, nuint ringBufferMask)
    {
        float* literalCosts = _literalCostsP;
        float literalCarry = 0.0f;
        float* costDist = _costDistP;
        float* costCmd = _costCmdP;
        nuint numBytes = _numBytes;
        LiteralCost.EstimateBitCostsForLiterals(position, numBytes, ringBufferMask, ringBuffer, _literalHistograms.Ensure(3 * 256), literalCosts + 1);
        literalCosts[0] = 0.0f;
        for (nuint i = 0; i < numBytes; ++i)
        {
            literalCarry += literalCosts[i + 1];
            literalCosts[i + 1] = literalCosts[i] + literalCarry;
            literalCarry -= literalCosts[i + 1] - literalCosts[i];
        }

        for (uint i = 0; i < Prefix.NumCommandSymbols; ++i)
        {
            costCmd[i] = (float)FastLog.FastLog2(11 + i);
        }

        for (uint i = 0; i < _distanceHistogramSize; ++i)
        {
            costDist[i] = (float)FastLog.FastLog2(20 + i);
        }

        _minCostCmd = (float)FastLog.FastLog2(11);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float GetLiteralCosts(nuint from, nuint to) => _literalCostsP[to] - _literalCostsP[from];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UpdateZopfliNode(ZopfliNode* nodes, nuint pos, nuint startPos, nuint len, nuint lenCode, nuint dist, nuint shortCode)
    {
        ZopfliNode* next = nodes + pos + len;
        next->Length = (uint)(len | ((len + 9u - lenCode) << 25));
        next->Distance = (uint)dist;
        next->DcodeInsertLength = (uint)((shortCode << 27) | (pos - startPos));
    }

    /// <summary>brotli's <c>ComputeMinimumCopyLength</c>: the shortest copy that can improve a later position.</summary>
    private static nuint ComputeMinimumCopyLength(float startCost, float* costs, nuint pos)
    {
        float minCost = startCost;
        nuint len = 2;
        nuint nextLenBucket = 4;
        nuint nextLenOffset = 10;

        // The costs past the last position are infinite.
        while (costs[pos + len] <= minCost)
        {
            ++len;
            if (len == nextLenOffset)
            {
                // One more extra bit for the next copy length code.
                minCost += 1.0f;
                nextLenOffset += nextLenBucket;
                nextLenBucket *= 2;
            }
        }

        return len;
    }

    /// <summary>
    /// brotli's <c>EvaluateNode</c>: a position into the starts when it is cheap enough, with the last four
    /// distances there: those where its command starts, after the command's own if that is a new one.
    /// brotli walks back through the commands for them at each position; here every start keeps its own.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EvaluateNode(nuint blockStart, nuint pos, nuint maxBackwardLimit, ref Starts starts, ZopfliNode* nodes)
    {
        float cost = _costsP[pos];
        float literals = GetLiteralCosts(0, pos);
        if (!(cost <= literals))
        {
            return;
        }

        if (pos != 0)
        {
            nuint clen = nodes[pos].CopyLength;
            nuint ilen = nodes[pos].DcodeInsertLength & 0x7FFFFFF;
            nuint dist = nodes[pos].Distance;
            Vector128<int> last = _lastDistancesP[pos - clen - ilen];
            if (dist + clen <= blockStart + pos && dist <= maxBackwardLimit && nodes[pos].DistanceCode > 0)
            {
                last = Vector128.Shuffle(last, Vector128.Create(0, 0, 1, 2)).WithElement(0, (int)dist);
            }

            _lastDistancesP[pos] = last;
        }

        starts.Push((uint)pos, cost - literals);
    }

    /// <summary>
    /// Which of the short distance codes, a bit each, may give a copy longer than <paramref name="bestLen"/>:
    /// those whose last two bytes of such a copy are the position's. The sixteen distances are four and the
    /// neighbours of two of them, whose bytes are read together and compared at once. A code's bit may be set
    /// for nothing: the caller checks the distance and the bytes.
    /// </summary>
    private static uint LastDistancesThatGoOn(byte* ringBuffer, nuint ringBufferMask, nuint curIx, nuint maxDistance, nuint bestLen, nuint maxLen, int* cache)
    {
        const uint All = (1u << Prefix.NumDistanceShortCodes) - 1;
        nuint distance0 = (nuint)(nint)cache[0];
        nuint distance1 = (nuint)(nint)cache[1];
        nuint at0 = (curIx - distance0) & ringBufferMask;
        nuint at1 = (curIx - distance1) & ringBufferMask;

        // SAFETY: the distances reach back to data; the eight bytes read around each place, from three before
        // the copy's last but one, lie in the ring buffer, and end before the position's data does.
        if (!Vector128.IsHardwareAccelerated || distance0 > maxDistance || distance1 > maxDistance || at0 < 3 || at1 < 3
            || Math.Max(at0, at1) + bestLen + 4 > ringBufferMask || bestLen + 4 > maxLen)
        {
            return All;
        }

        byte* last = ringBuffer + bestLen - 1;
        ushort next = Unsafe.ReadUnaligned<ushort>(last + (curIx & ringBufferMask));
        nuint distance2 = (nuint)(nint)cache[2];
        nuint distance3 = (nuint)(nint)cache[3];
        nuint at2 = (curIx - distance2) & ringBufferMask;
        nuint at3 = (curIx - distance3) & ringBufferMask;
        uint others = 0;
        if (distance2 <= maxDistance && at2 + bestLen <= ringBufferMask)
        {
            others = Unsafe.ReadUnaligned<ushort>(last + at2) == next ? 1u << 2 : 0;
        }

        if (distance3 <= maxDistance && at3 + bestLen <= ringBufferMask)
        {
            others |= Unsafe.ReadUnaligned<ushort>(last + at3) == next ? 1u << 3 : 0;
        }

        // The bytes of a distance one more are those one before: from the third more to the third less.
        Vector128<byte> around = Vector128.Create(Unsafe.ReadUnaligned<ulong>(last + at0 - 3), Unsafe.ReadUnaligned<ulong>(last + at1 - 3)).AsByte();
        Vector128<byte> first = Vector128.Shuffle(around, Vector128.Create((byte)3, 11, 255, 255, 4, 2, 5, 1, 6, 0, 12, 10, 13, 9, 14, 8));
        Vector128<byte> second = Vector128.Shuffle(around, Vector128.Create((byte)4, 12, 255, 255, 5, 3, 6, 2, 7, 1, 13, 11, 14, 10, 15, 9));
        Vector128<byte> both = Vector128.Equals(first, Vector128.Create((byte)next)) & Vector128.Equals(second, Vector128.Create((byte)(next >> 8)));
        return (both.ExtractMostSignificantBits() & ~(3u << 2)) | others;
    }

    /// <summary>The distance symbols of matches, with the number of their extra bits: once for the starts and the passes that try them.</summary>
    private void EncodeDistances(BackwardMatch* matches, nuint numMatches, ushort* symbols)
    {
        nuint numDirectCodes = _dist.NumDirectCodes;
        int postfixBits = (int)_dist.PostfixBits;
        for (nuint i = 0; i < numMatches; i++)
        {
            Commands.PrefixEncodeCopyDistance((nuint)matches[i].Distance + Prefix.NumDistanceShortCodes - 1, numDirectCodes, postfixBits, out symbols[i], out _);
        }
    }

    /// <summary>brotli's <c>UpdateNodes</c>: the positions a command from the best start positions reaches; the longest copy.</summary>
    private nuint UpdateNodes(nuint numBytes, nuint blockStart, nuint pos, byte* ringBuffer, nuint ringBufferMask, nuint maxBackwardLimit, nuint numMatches, BackwardMatch* matches, ushort* symbols, ref Starts starts, ZopfliNode* nodes)
    {
        EvaluateNode(blockStart, pos, maxBackwardLimit, ref starts, nodes);
        nuint curIx = blockStart + pos;
        nuint maxDistance = Math.Min(curIx, maxBackwardLimit);
        nuint maxLen = numBytes - pos;
        float* costs = _costsP;
        float* literalCosts = _literalCostsP;
        Start* start = starts.First;
        nuint result = 0;
        nuint minLen = ComputeMinimumCopyLength(costs[start->Pos] + _minCostCmd + (literalCosts[pos] - literalCosts[start->Pos]), costs, pos);

        // The start positions, by increasing cost difference.
        nuint count = starts.Count;
        for (nuint k = 0; k < count; ++k, ++start)
        {
            nuint startPos = start->Pos;
            uint insCode = Commands.GetInsertLengthCode(pos - startPos);
            float baseCost = start->Costdiff + (float)Commands.GetInsertExtra(insCode) + literalCosts[pos];
            result = TryLastDistances(ringBuffer, ringBufferMask, curIx, maxDistance, minLen - 1, maxLen, (int*)(_lastDistancesP + startPos), pos, startPos, insCode, baseCost, nodes, result);

            // From the third start position on, only the last distances.
            if (k < 2)
            {
                result = TryMatches(matches, symbols, numMatches, maxDistance, minLen, pos, startPos, insCode, baseCost, nodes, result);
            }
        }

        return result;
    }

    /// <summary>The copies from the last distances of a start position, each longer than the last.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private nuint TryLastDistances(byte* ringBuffer, nuint ringBufferMask, nuint curIx, nuint maxDistance, nuint bestLen, nuint maxLen, int* cache, nuint pos, nuint startPos, uint insCode, float baseCost, ZopfliNode* nodes, nuint result)
    {
        nuint curIxMasked = curIx & ringBufferMask;
        uint untried = (1u << Prefix.NumDistanceShortCodes) - 1;
        for (nuint lenTried = 0; ;)
        {
            if (lenTried != bestLen)
            {
                if (bestLen >= maxLen || curIxMasked + bestLen > ringBufferMask)
                {
                    return result;
                }

                untried &= LastDistancesThatGoOn(ringBuffer, ringBufferMask, curIx, maxDistance, bestLen, maxLen, cache);
                lenTried = bestLen;
            }

            if (untried == 0)
            {
                return result;
            }

            int j = BitOperations.TrailingZeroCount(untried);
            untried &= untried - 1;
            nuint backward = (nuint)(nint)(cache[DistanceCacheIndex[j]] + DistanceCacheOffset[j]);
            nuint prevIx = curIx - backward;

            // Past the window there may be a dictionary word: not here.
            if (backward > maxDistance || prevIx >= curIx)
            {
                continue;
            }

            prevIx &= ringBufferMask;
            if (prevIx + bestLen > ringBufferMask || ringBuffer[curIxMasked + bestLen] != ringBuffer[prevIx + bestLen])
            {
                continue;
            }

            nuint len = FindMatchLength.WithLimit(ringBuffer + prevIx, ringBuffer + curIxMasked, maxLen);
            if (len > bestLen)
            {
                result = TryLastDistance(bestLen + 1, len, backward, j, pos, startPos, insCode, baseCost, nodes, result);
                bestLen = len;
            }
        }
    }

    /// <summary>The copies of several lengths from one of the last distances.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private nuint TryLastDistance(nuint firstLen, nuint lastLen, nuint backward, int j, nuint pos, nuint startPos, uint insCode, float baseCost, ZopfliNode* nodes, nuint result)
    {
        float* costs = _costsP + pos;
        float* costCmd = _costCmdP;
        float distCost = baseCost + _costDistP[j];
        for (nuint l = firstLen; l <= lastLen; ++l)
        {
            uint copyCode = l < CopyLengthCodesSize ? CopyLengthCodes[l] : 23u;
            ushort cmdCode = Commands.CombineLengthCodes(insCode, copyCode, j == 0);
            float cost = (cmdCode < 128 ? baseCost : distCost) + (float)Commands.GetCopyExtra(copyCode) + costCmd[cmdCode];
            if (cost < costs[l])
            {
                costs[l] = cost;
                UpdateZopfliNode(nodes, pos, startPos, l, l, backward, (nuint)j + 1);
                result = Math.Max(result, l);
            }
        }

        return result;
    }

    /// <summary>The copies from the matches found, from a start position: every length up to a match's, from the nearest match that has it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private nuint TryMatches(BackwardMatch* matches, ushort* symbols, nuint numMatches, nuint maxDistance, nuint len, nuint pos, nuint startPos, uint insCode, float baseCost, ZopfliNode* nodes, nuint result)
    {
        nuint maxZopfliLen = MaxZopfliLen(_quality);
        float* costs = _costsP + pos;
        float* costDist = _costDistP;
        float* extraCosts = _lengthCostsP;
        float* cmdCosts = extraCosts + ((insCode + 1) * PricedLengths);
        BackwardMatch* end = matches + numMatches;
        for (; matches != end; ++matches, ++symbols)
        {
            nuint maxMatchLen = matches->Length;
            if (len > maxMatchLen)
            {
                continue;
            }

            nuint dist = matches->Distance;
            uint symbol = *symbols;
            float distCost = baseCost + (float)(int)(symbol >> 10) + costDist[symbol & 0x3FF];

            // Only the longest for a dictionary word or a long match.
            if (dist > maxDistance || maxMatchLen > maxZopfliLen)
            {
                len = maxMatchLen + 1;
                nuint lenCode = dist > maxDistance ? matches->LengthCode : maxMatchLen;
                uint copyCode = lenCode < CopyLengthCodesSize ? CopyLengthCodes[lenCode] : 23u;
                float cost = distCost + (float)Commands.GetCopyExtra(copyCode) + _costCmdP[CommandCodes[(insCode * 24) + copyCode]];
                if (cost < costs[maxMatchLen])
                {
                    costs[maxMatchLen] = cost;
                    UpdateZopfliNode(nodes, pos, startPos, maxMatchLen, lenCode, dist, 0);
                    result = Math.Max(result, maxMatchLen);
                }

                continue;
            }

            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<float> distCosts = Vector256.Create(distCost);
                do
                {
                    // SAFETY: the tables and the costs hold that many more than the longest length.
                    Vector256<float> cost = distCosts + Vector256.Load(extraCosts + len) + Vector256.Load(cmdCosts + len);
                    uint better = Vector256.LessThan(cost, Vector256.Load(costs + len)).ExtractMostSignificantBits();
                    nuint left = maxMatchLen - len;
                    if (left < LengthsAtOnce - 1)
                    {
                        better &= (2u << (int)left) - 1;
                    }

                    for (; better != 0; better &= better - 1)
                    {
                        int i = BitOperations.TrailingZeroCount(better);
                        nuint l = len + (nuint)(uint)i;
                        costs[l] = cost.GetElement(i);
                        UpdateZopfliNode(nodes, pos, startPos, l, l, dist, 0);
                        result = Math.Max(result, l);
                    }

                    len += LengthsAtOnce;
                }
                while (len <= maxMatchLen);
                len = maxMatchLen + 1;
                continue;
            }

            for (; len <= maxMatchLen; ++len)
            {
                float cost = distCost + extraCosts[len] + cmdCosts[len];
                if (cost < costs[len])
                {
                    costs[len] = cost;
                    UpdateZopfliNode(nodes, pos, startPos, len, len, dist, 0);
                    result = Math.Max(result, len);
                }
            }
        }

        return result;
    }

    /// <summary>brotli's <c>ComputeShortestPathFromNodes</c>: the chosen path, each node's next command length; the number of commands.</summary>
    private static nuint ComputeShortestPathFromNodes(nuint numBytes, ZopfliNode* nodes)
    {
        nuint index = numBytes;
        nuint numCommands = 0;
        while ((nodes[index].DcodeInsertLength & 0x7FFFFFF) == 0 && nodes[index].Length == 1)
        {
            --index;
        }

        nodes[index].Next = uint.MaxValue;
        while (index != 0)
        {
            nuint len = nodes[index].CommandLength;
            index -= len;
            nodes[index].Next = (uint)len;
            numCommands++;
        }

        return numCommands;
    }

    /// <summary>brotli's <c>BrotliZopfliCreateCommands</c>.</summary>
    private void CreateCommands(nuint numBytes, nuint blockStart, ZopfliNode* nodes, int* distCache, ref nuint lastInsertLen, Command* commands, ref nuint numLiterals)
    {
        nuint maxBackwardLimit = MaxBackwardLimit;
        nuint pos = 0;
        uint offset = nodes[0].Next;
        const nuint gap = 0;
        for (nuint i = 0; offset != uint.MaxValue; i++)
        {
            ZopfliNode* next = nodes + pos + offset;
            nuint copyLength = next->CopyLength;
            nuint insertLength = next->DcodeInsertLength & 0x7FFFFFF;
            pos += insertLength;
            offset = next->Next;
            if (i == 0)
            {
                insertLength += lastInsertLen;
                lastInsertLen = 0;
            }

            {
                nuint distance = next->Distance;
                nuint lenCode = next->LengthCode;
                nuint dictionaryStart = Math.Min(blockStart + pos, maxBackwardLimit);
                bool isDictionary = distance > dictionaryStart + gap;
                nuint distCode = next->DistanceCode;
                Commands.Init(commands + i, _dist, insertLength, copyLength, (int)lenCode - (int)copyLength, distCode);
                if (!isDictionary && distCode > 0)
                {
                    distCache[3] = distCache[2];
                    distCache[2] = distCache[1];
                    distCache[1] = distCache[0];
                    distCache[0] = (int)distance;
                }
            }

            numLiterals += insertLength;
            pos += copyLength;
        }

        lastInsertLen += numBytes - pos;
    }

    /// <summary>brotli's <c>ZopfliIterate</c>: a pass over matches found before.</summary>
    private nuint ZopfliIterate(nuint numBytes, nuint position, byte* ringBuffer, nuint ringBufferMask, int* distCache, uint* numMatches, BackwardMatch* matches, ushort* symbols, ZopfliNode* nodes)
    {
        nuint maxBackwardLimit = MaxBackwardLimit;
        nuint maxZopfliLen = MaxZopfliLen(_quality);
        Starts starts = default;
        starts.Capacity = MaxZopfliCandidates;
        starts.First = _starts.Ensure(starts.Capacity);
        nuint curMatchPos = 0;
        nodes[0].Length = 0;
        _costsP[0] = 0;
        _lastDistancesP[0] = Vector128.Load(distCache);
        SetLengthCosts();
        for (nuint i = 0; i + 3 < numBytes; i++)
        {
            nuint skip = UpdateNodes(numBytes, position, i, ringBuffer, ringBufferMask, maxBackwardLimit, numMatches[i], matches + curMatchPos, symbols + curMatchPos, ref starts, nodes);
            if (skip < LongCopyQuickStep)
            {
                skip = 0;
            }

            curMatchPos += numMatches[i];
            if (numMatches[i] == 1 && matches[curMatchPos - 1].Length > maxZopfliLen)
            {
                skip = Math.Max(matches[curMatchPos - 1].Length, skip);
            }

            if (skip > 1)
            {
                skip--;
                while (skip != 0)
                {
                    i++;
                    if (i + 3 >= numBytes)
                    {
                        break;
                    }

                    EvaluateNode(position, i, maxBackwardLimit, ref starts, nodes);
                    curMatchPos += numMatches[i];
                    skip--;
                }
            }
        }

        return ComputeShortestPathFromNodes(numBytes, nodes);
    }

    /// <summary>brotli's <c>BrotliZopfliComputeShortestPath</c>: one pass, the matches found as it goes.</summary>
    private nuint ComputeShortestPath(nuint numBytes, nuint position, byte* ringBuffer, nuint ringBufferMask, int* distCache, ref HashToBinaryTree hasher, ZopfliNode* nodes)
    {
        nuint maxBackwardLimit = MaxBackwardLimit;
        nuint maxZopfliLen = MaxZopfliLen(_quality);
        Starts starts = default;
        starts.Capacity = MaxZopfliCandidates;
        starts.First = _starts.Ensure(starts.Capacity);
        BackwardMatch* matches = _matches.Ensure(2 * (HashToBinaryTree.MaxNumMatches + 64));
        ushort* symbols = _symbols.Ensure(2 * (HashToBinaryTree.MaxNumMatches + 64));
        nuint storeEnd = numBytes >= HashToBinaryTree.StoreLookahead ? position + numBytes - HashToBinaryTree.StoreLookahead + 1 : position;
        const nuint gap = 0;
        nodes[0].Length = 0;
        _costsP[0] = 0;
        _lastDistancesP[0] = Vector128.Load(distCache);
        InitCostModel(numBytes);
        SetCostModelFromLiteralCosts(position, ringBuffer, ringBufferMask);
        SetLengthCosts();
        for (nuint i = 0; i + HashToBinaryTree.HashTypeLength - 1 < numBytes; i++)
        {
            nuint pos = position + i;
            nuint maxDistance = Math.Min(pos, maxBackwardLimit);
            nuint dictionaryStart = Math.Min(pos, maxBackwardLimit);
            nuint numFound = hasher.FindAllMatches(ringBuffer, ringBufferMask, pos, numBytes - i, maxDistance, dictionaryStart + gap, _quality, _dist.MaxDistance, matches);
            if (numFound > 0 && matches[numFound - 1].Length > maxZopfliLen)
            {
                matches[0] = matches[numFound - 1];
                numFound = 1;
            }

            EncodeDistances(matches, numFound, symbols);
            nuint skip = UpdateNodes(numBytes, position, i, ringBuffer, ringBufferMask, maxBackwardLimit, numFound, matches, symbols, ref starts, nodes);
            if (skip < LongCopyQuickStep)
            {
                skip = 0;
            }

            if (numFound == 1 && matches[0].Length > maxZopfliLen)
            {
                skip = Math.Max(matches[0].Length, skip);
            }

            if (skip > 1)
            {
                // The copy's tail into the hasher.
                hasher.StoreRange(ringBuffer, ringBufferMask, pos + 1, Math.Min(pos + skip, storeEnd));
                skip--;
                while (skip != 0)
                {
                    i++;
                    if (i + HashToBinaryTree.HashTypeLength - 1 >= numBytes)
                    {
                        break;
                    }

                    EvaluateNode(position, i, maxBackwardLimit, ref starts, nodes);
                    skip--;
                }
            }
        }

        return ComputeShortestPathFromNodes(numBytes, nodes);
    }

    /// <summary>brotli's <c>BrotliCreateZopfliBackwardReferences</c>, quality 10.</summary>
    public void CreateBackwardReferences(nuint numBytes, nuint position, byte* ringBuffer, nuint ringBufferMask, in DistanceParams dist, ref HashToBinaryTree hasher, int* distCache, ref nuint lastInsertLen, Command* commands, ref nuint numCommands, ref nuint numLiterals)
    {
        _dist = dist;
        ZopfliNode* nodes = NewNodes(numBytes);
        numCommands += ComputeShortestPath(numBytes, position, ringBuffer, ringBufferMask, distCache, ref hasher, nodes);
        CreateCommands(numBytes, position, nodes, distCache, ref lastInsertLen, commands, ref numLiterals);
    }

    /// <summary>brotli's <c>BrotliCreateHqZopfliBackwardReferences</c>, quality 11: every match first, then two passes.</summary>
    public void CreateHqBackwardReferences(nuint numBytes, nuint position, byte* ringBuffer, nuint ringBufferMask, in DistanceParams dist, ref HashToBinaryTree hasher, int* distCache, ref nuint lastInsertLen, Command* commands, ref nuint numCommands, ref nuint numLiterals)
    {
        _dist = dist;
        nuint maxBackwardLimit = MaxBackwardLimit;
        uint* numMatches = _numMatches.Ensure(numBytes);
        nuint matchesSize = 4 * numBytes;
        nuint storeEnd = numBytes >= HashToBinaryTree.StoreLookahead ? position + numBytes - HashToBinaryTree.StoreLookahead + 1 : position;
        nuint curMatchPos = 0;
        const nuint gap = 0;
        BackwardMatch* matches = _matches.Ensure(matchesSize);
        int* origDistCache = stackalloc int[4];
        for (nuint i = 0; i + HashToBinaryTree.HashTypeLength - 1 < numBytes; ++i)
        {
            nuint pos = position + i;
            nuint maxDistance = Math.Min(pos, maxBackwardLimit);
            nuint dictionaryStart = Math.Min(pos, maxBackwardLimit);
            nuint maxLength = numBytes - i;
            if (matchesSize < curMatchPos + HashToBinaryTree.MaxNumMatches)
            {
                // brotli's BROTLI_ENSURE_CAPACITY, which keeps the matches found.
                nuint newSize = matchesSize == 0 ? curMatchPos + HashToBinaryTree.MaxNumMatches : matchesSize;
                while (newSize < curMatchPos + HashToBinaryTree.MaxNumMatches)
                {
                    newSize *= 2;
                }

                BackwardMatch[] kept = new ReadOnlySpan<BackwardMatch>(matches, (int)curMatchPos).ToArray();
                matches = _matches.Ensure(newSize);
                kept.CopyTo(new Span<BackwardMatch>(matches, (int)curMatchPos));
                matchesSize = newSize;
            }

            nuint numFoundMatches = hasher.FindAllMatches(ringBuffer, ringBufferMask, pos, maxLength, maxDistance, dictionaryStart + gap, _quality, _dist.MaxDistance, matches + curMatchPos);
            nuint curMatchEnd = curMatchPos + numFoundMatches;
            numMatches[i] = (uint)numFoundMatches;
            if (numFoundMatches > 0)
            {
                nuint matchLen = matches[curMatchEnd - 1].Length;
                if (matchLen > MaxZopfliLenQuality11)
                {
                    nuint skip = matchLen - 1;
                    matches[curMatchPos++] = matches[curMatchEnd - 1];
                    numMatches[i] = 1;

                    // The copy's tail into the hasher.
                    hasher.StoreRange(ringBuffer, ringBufferMask, pos + 1, Math.Min(pos + matchLen, storeEnd));
                    new Span<uint>(numMatches + i + 1, (int)skip).Clear();
                    i += skip;
                }
                else
                {
                    curMatchPos = curMatchEnd;
                }
            }
        }

        nuint origNumLiterals = numLiterals;
        nuint origLastInsertLen = lastInsertLen;
        new Span<int>(distCache, 4).CopyTo(new Span<int>(origDistCache, 4));
        nuint origNumCommands = numCommands;
        InitCostModel(numBytes);
        ushort* symbols = _symbols.Ensure(curMatchPos);
        EncodeDistances(matches, curMatchPos, symbols);
        for (int i = 0; i < 2; i++)
        {
            ZopfliNode* nodes = NewNodes(numBytes);
            if (i == 0)
            {
                SetCostModelFromLiteralCosts(position, ringBuffer, ringBufferMask);
            }
            else
            {
                SetCostModelFromCommands(position, ringBuffer, ringBufferMask, commands, numCommands - origNumCommands, origLastInsertLen);
            }

            numCommands = origNumCommands;
            numLiterals = origNumLiterals;
            lastInsertLen = origLastInsertLen;
            new Span<int>(origDistCache, 4).CopyTo(new Span<int>(distCache, 4));
            numCommands += ZopfliIterate(numBytes, position, ringBuffer, ringBufferMask, distCache, numMatches, matches, symbols, nodes);
            CreateCommands(numBytes, position, nodes, distCache, ref lastInsertLen, commands, ref numLiterals);
        }
    }
}
