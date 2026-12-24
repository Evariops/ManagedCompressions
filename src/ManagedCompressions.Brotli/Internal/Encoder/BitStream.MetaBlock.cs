using System;
using System.Runtime.CompilerServices;

namespace ManagedCompressions.Brotli.Internal;

/// <summary>
/// The compressed meta-blocks of qualities 2 to 9 (<c>c/enc/brotli_bit_stream.c</c>): with static codes
/// and fast codes at quality 2, a code a category at quality 3, and block splits and context maps from
/// quality 4.
/// </summary>
internal static unsafe partial class BitStream
{
    /// <summary>brotli's <c>MAX_HUFFMAN_TREE_SIZE</c>: the nodes of a tree over the commands.</summary>
    public const int MaxHuffmanTreeSize = (2 * Prefix.NumCommandSymbols) + 1;

    /// <summary>brotli's <c>MAX_SIMPLE_DISTANCE_ALPHABET_SIZE</c>, the distances of NPOSTFIX 0 and NDIRECT 0 in the large window.</summary>
    public const int MaxSimpleDistanceAlphabetSize = 140;

    /// <summary>brotli's <c>BROTLI_MAX_BLOCK_TYPE_SYMBOLS</c>.</summary>
    private const int MaxBlockTypeSymbols = Prefix.MaxBlockTypes + 2;

    /// <summary>brotli's <c>BROTLI_MAX_CONTEXT_MAP_SYMBOLS</c>.</summary>
    private const int MaxContextMapSymbols = Prefix.MaxBlockTypes + 16;

    private const int SymbolBits = 9;

    /// <summary>brotli's <c>StoreVarLenUint8</c>: 0 to 255.</summary>
    private static void StoreVarLenUint8(nuint n, ref int storageIx, byte* storage)
    {
        if (n == 0)
        {
            BitWriter.Write(1, 0, ref storageIx, storage);
        }
        else
        {
            int nbits = FastLog.Log2FloorNonZero(n);
            BitWriter.Write(1, 1, ref storageIx, storage);
            BitWriter.Write(3, (ulong)nbits, ref storageIx, storage);
            BitWriter.Write(nbits, n - ((nuint)1 << nbits), ref storageIx, storage);
        }
    }

    /// <summary>brotli's <c>StoreCompressedMetaBlockHeader</c>.</summary>
    public static void StoreCompressedMetaBlockHeader(bool isFinalBlock, int length, ref int storageIx, byte* storage)
    {
        BitWriter.Write(1, isFinalBlock ? 1u : 0u, ref storageIx, storage);
        if (isFinalBlock)
        {
            BitWriter.Write(1, 0, ref storageIx, storage);
        }

        EncodeMlen(length, out ulong lenBits, out int numLenBits, out ulong nibblesBits);
        BitWriter.Write(2, nibblesBits, ref storageIx, storage);
        BitWriter.Write(numLenBits, lenBits, ref storageIx, storage);
        if (!isFinalBlock)
        {
            BitWriter.Write(1, 0, ref storageIx, storage);
        }
    }

    /// <summary>brotli's <c>BlockLengthPrefixCode</c>.</summary>
    private static int BlockLengthPrefixCode(uint len)
    {
        int code = len >= 177 ? (len >= 753 ? 20 : 14) : (len >= 41 ? 7 : 0);
        ReadOnlySpan<int> offsets = Prefix.BlockLengthOffset;
        while (code < Prefix.NumBlockLengthSymbols - 1 && len >= (uint)offsets[code + 1])
        {
            ++code;
        }

        return code;
    }

    /// <summary>
    /// A command's symbol, whose code and its depth, from bit 16, are <paramref name="code"/>, and brotli's
    /// <c>StoreCommandExtra</c>: the extra bits of the insert and copy lengths.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreCommand(Command* cmd, uint code, ref BitSink sink)
    {
        ulong lengths = Commands.Lengths(cmd->CmdPrefix);
        ulong bits = Commands.ExtraBits(cmd, lengths, out int count);
        int depth = (int)(code >> 16);
        if (count <= 56 - 15)
        {
            sink.Write(depth + count, (code & 0xFFFF) | (bits << depth));
        }
        else
        {
            sink.Write(depth, code & 0xFFFF);
            sink.Write(count, bits);
        }
    }

    /// <summary>A command's distance: the symbol, as in <see cref="StoreCommand"/>, and its extra bits, 24 at most.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreDistance(Command* cmd, uint code, ref BitSink sink)
    {
        int depth = (int)(code >> 16);
        sink.Write(depth + (cmd->DistPrefix >> 10), (code & 0xFFFF) | ((ulong)cmd->DistExtra << depth));
    }

    /// <summary>
    /// brotli's <c>BuildAndStoreHuffmanTree</c>: a code of at most 15 bits, stored as a simple code for
    /// up to four symbols. <paramref name="tree"/> holds <see cref="MaxHuffmanTreeSize"/> nodes.
    /// </summary>
    public static void BuildAndStoreHuffmanTree(uint* histogram, int histogramLength, int alphabetSize, HuffmanTree* tree, byte* depth, ushort* bits, ref int storageIx, byte* storage)
    {
        int count = 0;
        nuint* s4 = stackalloc nuint[4];
        s4[0] = s4[1] = s4[2] = s4[3] = 0;
        for (int i = 0; i < histogramLength; i++)
        {
            if (histogram[i] != 0)
            {
                if (count < 4)
                {
                    s4[count] = (nuint)i;
                }
                else if (count > 4)
                {
                    break;
                }

                count++;
            }
        }

        int maxBits = 0;
        for (int counter = alphabetSize - 1; counter != 0; counter >>= 1)
        {
            ++maxBits;
        }

        if (count <= 1)
        {
            BitWriter.Write(4, 1, ref storageIx, storage);
            BitWriter.Write(maxBits, s4[0], ref storageIx, storage);
            depth[s4[0]] = 0;
            bits[s4[0]] = 0;
            return;
        }

        new Span<byte>(depth, histogramLength).Clear();
        EntropyEncode.CreateHuffmanTree(histogram, histogramLength, 15, tree, depth);
        EntropyEncode.ConvertBitDepthsToSymbols(depth, histogramLength, bits);
        if (count <= 4)
        {
            StoreSimpleHuffmanTree(depth, s4, count, maxBits, ref storageIx, storage);
        }
        else
        {
            StoreHuffmanTree(depth, histogramLength, tree, ref storageIx, storage);
        }
    }

    /// <summary>brotli's <c>MoveToFrontTransform</c>.</summary>
    private static void MoveToFrontTransform(uint* vIn, nuint vSize, uint* vOut)
    {
        if (vSize == 0)
        {
            return;
        }

        uint maxValue = vIn[0];
        for (nuint i = 1; i < vSize; ++i)
        {
            if (vIn[i] > maxValue)
            {
                maxValue = vIn[i];
            }
        }

        byte* mtf = stackalloc byte[256];
        for (uint i = 0; i <= maxValue; ++i)
        {
            mtf[i] = (byte)i;
        }

        nuint mtfSize = maxValue + 1;
        for (nuint i = 0; i < vSize; ++i)
        {
            byte value = (byte)vIn[i];
            nuint index = 0;
            while (index < mtfSize && mtf[index] != value)
            {
                ++index;
            }

            vOut[i] = (uint)index;
            for (nuint k = index; k != 0; --k)
            {
                mtf[k] = mtf[k - 1];
            }

            mtf[0] = value;
        }
    }

    /// <summary>
    /// brotli's <c>RunLengthCodeZeros</c>: the runs of zeros of <paramref name="v"/> as a prefix code of
    /// their length, its extra bits above bit 9, and the other values shifted past the run codes.
    /// </summary>
    private static void RunLengthCodeZeros(nuint inSize, uint* v, out nuint outSize, ref uint maxRunLengthPrefix)
    {
        uint maxReps = 0;
        for (nuint i = 0; i < inSize;)
        {
            uint reps = 0;
            for (; i < inSize && v[i] != 0; ++i)
            {
            }

            for (; i < inSize && v[i] == 0; ++i)
            {
                ++reps;
            }

            maxReps = Math.Max(reps, maxReps);
        }

        uint maxPrefix = maxReps > 0 ? (uint)FastLog.Log2FloorNonZero(maxReps) : 0;
        maxPrefix = Math.Min(maxPrefix, maxRunLengthPrefix);
        maxRunLengthPrefix = maxPrefix;
        outSize = 0;
        for (nuint i = 0; i < inSize;)
        {
            if (v[i] != 0)
            {
                v[outSize] = v[i] + maxRunLengthPrefix;
                ++i;
                ++outSize;
            }
            else
            {
                uint reps = 1;
                for (nuint k = i + 1; k < inSize && v[k] == 0; ++k)
                {
                    ++reps;
                }

                i += reps;
                while (reps != 0)
                {
                    if (reps < (2u << (int)maxPrefix))
                    {
                        uint runLengthPrefix = (uint)FastLog.Log2FloorNonZero(reps);
                        uint extraBits = reps - (1u << (int)runLengthPrefix);
                        v[outSize] = runLengthPrefix + (extraBits << 9);
                        ++outSize;
                        break;
                    }
                    else
                    {
                        uint extraBits = (1u << (int)maxPrefix) - 1u;
                        v[outSize] = maxPrefix + (extraBits << 9);
                        reps -= (2u << (int)maxPrefix) - 1u;
                        ++outSize;
                    }
                }
            }
        }
    }

    /// <summary>brotli's <c>EncodeContextMap</c>: move-to-front, runs of zeros, and a prefix code.</summary>
    private static void EncodeContextMap(MetaBlockStorage arena, uint* contextMap, nuint contextMapSize, nuint numClusters, HuffmanTree* tree, ref int storageIx, byte* storage)
    {
        uint maxRunLengthPrefix = 6;
        uint* histogram = arena.ContextMapHistogram;
        byte* depths = arena.ContextMapDepths;
        ushort* bits = arena.ContextMapBits;
        const uint symbolMask = (1u << SymbolBits) - 1u;
        StoreVarLenUint8(numClusters - 1, ref storageIx, storage);
        if (numClusters == 1)
        {
            return;
        }

        uint* rleSymbols = arena.RleSymbols(contextMapSize);
        MoveToFrontTransform(contextMap, contextMapSize, rleSymbols);
        RunLengthCodeZeros(contextMapSize, rleSymbols, out nuint numRleSymbols, ref maxRunLengthPrefix);
        new Span<uint>(histogram, MaxContextMapSymbols).Clear();
        for (nuint i = 0; i < numRleSymbols; ++i)
        {
            ++histogram[rleSymbols[i] & symbolMask];
        }

        bool useRle = maxRunLengthPrefix > 0;
        BitWriter.Write(1, useRle ? 1u : 0u, ref storageIx, storage);
        if (useRle)
        {
            BitWriter.Write(4, maxRunLengthPrefix - 1, ref storageIx, storage);
        }

        int alphabet = (int)(numClusters + maxRunLengthPrefix);
        BuildAndStoreHuffmanTree(histogram, alphabet, alphabet, tree, depths, bits, ref storageIx, storage);
        for (nuint i = 0; i < numRleSymbols; ++i)
        {
            uint rleSymbol = rleSymbols[i] & symbolMask;
            uint extraBitsVal = rleSymbols[i] >> SymbolBits;
            BitWriter.Write(depths[rleSymbol], bits[rleSymbol], ref storageIx, storage);
            if (rleSymbol > 0 && rleSymbol <= maxRunLengthPrefix)
            {
                BitWriter.Write((int)rleSymbol, extraBitsVal, ref storageIx, storage);
            }
        }

        // Inverse move-to-front.
        BitWriter.Write(1, 1, ref storageIx, storage);
    }

    /// <summary>brotli's <c>StoreTrivialContextMap</c>: the histogram of each context is its block type's.</summary>
    private static void StoreTrivialContextMap(MetaBlockStorage arena, nuint numTypes, int contextBits, HuffmanTree* tree, ref int storageIx, byte* storage)
    {
        StoreVarLenUint8(numTypes - 1, ref storageIx, storage);
        if (numTypes > 1)
        {
            int repeatCode = contextBits - 1;
            uint repeatBits = (1u << repeatCode) - 1u;
            int alphabetSize = (int)numTypes + repeatCode;
            uint* histogram = arena.ContextMapHistogram;
            byte* depths = arena.ContextMapDepths;
            ushort* bits = arena.ContextMapBits;
            new Span<uint>(histogram, alphabetSize).Clear();

            // RLEMAX.
            BitWriter.Write(1, 1, ref storageIx, storage);
            BitWriter.Write(4, (ulong)(repeatCode - 1), ref storageIx, storage);
            histogram[repeatCode] = (uint)numTypes;
            histogram[0] = 1;
            for (int i = contextBits; i < alphabetSize; ++i)
            {
                histogram[i] = 1;
            }

            BuildAndStoreHuffmanTree(histogram, alphabetSize, alphabetSize, tree, depths, bits, ref storageIx, storage);
            for (nuint i = 0; i < numTypes; ++i)
            {
                nuint code = i == 0 ? 0 : i + (nuint)contextBits - 1;
                BitWriter.Write(depths[code], bits[code], ref storageIx, storage);
                BitWriter.Write(depths[repeatCode], bits[repeatCode], ref storageIx, storage);
                BitWriter.Write(repeatCode, repeatBits, ref storageIx, storage);
            }

            // Inverse move-to-front.
            BitWriter.Write(1, 1, ref storageIx, storage);
        }
    }

    /// <summary>
    /// brotli's <c>BlockSplitCode</c> and <c>BlockEncoder</c>: the codes of a category's block switches,
    /// and of its symbols, a code a block type, or a context of one.
    /// </summary>
    private struct BlockEncoder
    {
        public nuint HistogramLength;
        public nuint NumBlockTypes;
        public byte* BlockTypes;
        public uint* BlockLengths;
        public nuint NumBlocks;
        public nuint LastType;
        public nuint SecondLastType;
        public byte* TypeDepths;
        public ushort* TypeBits;
        public byte* LengthDepths;
        public ushort* LengthBits;
        public nuint BlockIx;

        // The codes, each with its depth from bit 16, HistogramLength of them a histogram, and the map of the
        // contexts, 1 << ContextBits of them a type, to the histograms: null when a type is a histogram.
        public uint* Codes;
        public uint* ContextMap;
        public int ContextBits;

        // The current block's: its symbols left, its codes or its contexts.
        public nuint BlockLen;
        public uint* BlockCodes;
        public uint* BlockContexts;

        /// <summary>brotli's <c>InitBlockEncoder</c>; the codes live in <paramref name="codes"/>.</summary>
        public void Init(nuint histogramLength, BlockSplit split, byte* codes)
        {
            HistogramLength = histogramLength;
            NumBlockTypes = split.NumTypes;
            BlockTypes = split.Types;
            BlockLengths = split.Lengths;
            NumBlocks = split.NumBlocks;
            LastType = 1;
            SecondLastType = 0;
            TypeBits = (ushort*)codes;
            LengthBits = TypeBits + MaxBlockTypeSymbols;
            TypeDepths = (byte*)(LengthBits + Prefix.NumBlockLengthSymbols);
            LengthDepths = TypeDepths + MaxBlockTypeSymbols;
            BlockIx = 0;
            BlockLen = split.NumBlocks == 0 ? 0 : split.Lengths[0];
        }

        /// <summary>The first block's codes, from all the codes and the context map, if any.</summary>
        public void Start(uint* codes, uint* contextMap, int contextBits)
        {
            Codes = BlockCodes = codes;
            ContextMap = BlockContexts = contextMap;
            ContextBits = contextBits;
        }

        /// <summary>The bytes of the block switch codes an encoder keeps.</summary>
        public const int CodesSize = (MaxBlockTypeSymbols + Prefix.NumBlockLengthSymbols) * 3;

        /// <summary>brotli's <c>NextBlockTypeCode</c>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nuint NextBlockTypeCode(byte type)
        {
            nuint typeCode = type == LastType + 1 ? 1u : type == SecondLastType ? 0u : type + 2u;
            SecondLastType = LastType;
            LastType = type;
            return typeCode;
        }
    }

    /// <summary>brotli's <c>StoreBlockSwitch</c>.</summary>
    private static void StoreBlockSwitch(ref BlockEncoder code, uint blockLen, byte blockType, bool isFirstBlock, ref BitSink sink)
    {
        nuint typeCode = code.NextBlockTypeCode(blockType);
        if (!isFirstBlock)
        {
            sink.Write(code.TypeDepths[typeCode], code.TypeBits[typeCode]);
        }

        int lenCode = BlockLengthPrefixCode(blockLen);
        int lenNumExtra = Prefix.BlockLengthBits[lenCode];
        uint lenExtra = blockLen - (uint)Prefix.BlockLengthOffset[lenCode];
        sink.Write(code.LengthDepths[lenCode], code.LengthBits[lenCode]);
        sink.Write(lenNumExtra, lenExtra);
    }

    /// <summary>brotli's <c>BuildAndStoreBlockSplitCode</c>: the codes of the block types and lengths, and the first block's length.</summary>
    private static void BuildAndStoreBlockSwitchEntropyCodes(ref BlockEncoder self, HuffmanTree* tree, ref int storageIx, byte* storage)
    {
        uint* typeHisto = stackalloc uint[MaxBlockTypeSymbols];
        uint* lengthHisto = stackalloc uint[Prefix.NumBlockLengthSymbols];
        nuint numTypes = self.NumBlockTypes;
        new Span<uint>(typeHisto, (int)numTypes + 2).Clear();
        new Span<uint>(lengthHisto, Prefix.NumBlockLengthSymbols).Clear();
        nuint lastType = 1;
        nuint secondLastType = 0;
        for (nuint i = 0; i < self.NumBlocks; ++i)
        {
            byte type = self.BlockTypes[i];
            nuint typeCode = type == lastType + 1 ? 1u : type == secondLastType ? 0u : type + 2u;
            secondLastType = lastType;
            lastType = type;
            if (i != 0)
            {
                ++typeHisto[typeCode];
            }

            ++lengthHisto[BlockLengthPrefixCode(self.BlockLengths[i])];
        }

        StoreVarLenUint8(numTypes - 1, ref storageIx, storage);
        if (numTypes > 1)
        {
            BuildAndStoreHuffmanTree(typeHisto, (int)numTypes + 2, (int)numTypes + 2, tree, self.TypeDepths, self.TypeBits, ref storageIx, storage);
            BuildAndStoreHuffmanTree(lengthHisto, Prefix.NumBlockLengthSymbols, Prefix.NumBlockLengthSymbols, tree, self.LengthDepths, self.LengthBits, ref storageIx, storage);
            var sink = new BitSink(storageIx, storage);
            StoreBlockSwitch(ref self, self.BlockLengths[0], self.BlockTypes[0], true, ref sink);
            storageIx = sink.Finish(storage);
        }
    }

    /// <summary>brotli's <c>BuildAndStoreEntropyCodes</c>: a code for each histogram.</summary>
    private static void BuildAndStoreEntropyCodes<THistogram>(ref BlockEncoder self, MetaBlockStorage arena, int category, THistogram* histograms, nuint histogramsSize, uint* contextMap, nuint contextMapSize, int contextBits, int alphabetSize, HuffmanTree* tree, ref int storageIx, byte* storage)
        where THistogram : unmanaged, IHistogram
    {
        uint* codes = arena.SymbolCodes(category, histogramsSize * self.HistogramLength);
        byte* depths = arena.SymbolDepths;
        ushort* bits = arena.SymbolBits;
        self.Start(codes, contextMapSize == 0 ? null : contextMap, contextBits);
        for (nuint i = 0; i < histogramsSize; ++i, codes += self.HistogramLength)
        {
            BuildAndStoreHuffmanTree(Histogram.Data(histograms + i), (int)self.HistogramLength, alphabetSize, tree, depths, bits, ref storageIx, storage);
            BitWriter.CombineCodes(depths, bits, codes, (int)self.HistogramLength);
        }
    }

    /// <summary>
    /// The block switch of brotli's <c>StoreSymbol</c> and <c>StoreSymbolWithContext</c>, into the sink returned:
    /// by value, as a reference to the caller's would keep it in memory.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static BitSink NextBlock(ref BlockEncoder self, BitSink sink)
    {
        nuint blockIx = ++self.BlockIx;
        uint blockLen = self.BlockLengths[blockIx];
        byte blockType = self.BlockTypes[blockIx];
        self.BlockLen = blockLen;
        self.BlockCodes = self.Codes + (blockType * self.HistogramLength);
        self.BlockContexts = self.ContextMap + ((nuint)blockType << self.ContextBits);
        StoreBlockSwitch(ref self, blockLen, blockType, false, ref sink);
        return sink;
    }

    /// <summary>brotli's <c>BrotliStoreMetaBlock</c>: a meta-block with its block splits and context maps.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void StoreMetaBlock(MetaBlockStorage arena, byte* input, nuint startPos, int length, nuint mask, byte prevByte, byte prevByte2, bool isLast, in DistanceParams dist, int literalContextMode, Command* commands, nuint numCommands, MetaBlockSplit mb, ref int storageIx, byte* storage)
    {
        nuint pos = startPos;
        int numDistanceSymbols = (int)dist.AlphabetSizeMax;
        nuint numEffectiveDistanceSymbols = dist.AlphabetSizeLimit;
        StoreCompressedMetaBlockHeader(isLast, length, ref storageIx, storage);
        HuffmanTree* tree = arena.Tree;
        BlockEncoder literalEnc = default;
        BlockEncoder commandEnc = default;
        BlockEncoder distanceEnc = default;
        literalEnc.Init(Prefix.NumLiteralSymbols, mb.LiteralSplit, arena.Codes(0));
        commandEnc.Init(Prefix.NumCommandSymbols, mb.CommandSplit, arena.Codes(1));
        distanceEnc.Init(numEffectiveDistanceSymbols, mb.DistanceSplit, arena.Codes(2));
        BuildAndStoreBlockSwitchEntropyCodes(ref literalEnc, tree, ref storageIx, storage);
        BuildAndStoreBlockSwitchEntropyCodes(ref commandEnc, tree, ref storageIx, storage);
        BuildAndStoreBlockSwitchEntropyCodes(ref distanceEnc, tree, ref storageIx, storage);
        BitWriter.Write(2, dist.PostfixBits, ref storageIx, storage);
        BitWriter.Write(4, dist.NumDirectCodes >> (int)dist.PostfixBits, ref storageIx, storage);
        for (nuint i = 0; i < mb.LiteralSplit.NumTypes; ++i)
        {
            BitWriter.Write(2, (ulong)literalContextMode, ref storageIx, storage);
        }

        if (mb.LiteralContextMapSize == 0)
        {
            StoreTrivialContextMap(arena, mb.LiteralHistogramsSize, Prefix.LiteralContextBits, tree, ref storageIx, storage);
        }
        else
        {
            EncodeContextMap(arena, mb.LiteralContextMap, mb.LiteralContextMapSize, mb.LiteralHistogramsSize, tree, ref storageIx, storage);
        }

        if (mb.DistanceContextMapSize == 0)
        {
            StoreTrivialContextMap(arena, mb.DistanceHistogramsSize, Prefix.DistanceContextBits, tree, ref storageIx, storage);
        }
        else
        {
            EncodeContextMap(arena, mb.DistanceContextMap, mb.DistanceContextMapSize, mb.DistanceHistogramsSize, tree, ref storageIx, storage);
        }

        BuildAndStoreEntropyCodes(ref literalEnc, arena, 0, mb.LiteralHistograms, mb.LiteralHistogramsSize, mb.LiteralContextMap, mb.LiteralContextMapSize, Prefix.LiteralContextBits, Prefix.NumLiteralSymbols, tree, ref storageIx, storage);
        BuildAndStoreEntropyCodes(ref commandEnc, arena, 1, mb.CommandHistograms, mb.CommandHistogramsSize, null, 0, 0, Prefix.NumCommandSymbols, tree, ref storageIx, storage);
        BuildAndStoreEntropyCodes(ref distanceEnc, arena, 2, mb.DistanceHistograms, mb.DistanceHistogramsSize, mb.DistanceContextMap, mb.DistanceContextMapSize, Prefix.DistanceContextBits, numDistanceSymbols, tree, ref storageIx, storage);

        storageIx = StoreSymbols(ref literalEnc, ref commandEnc, ref distanceEnc, input, startPos, mask, prevByte, prevByte2, ContextLut(literalContextMode), commands, numCommands, storageIx, storage);
        if (isLast)
        {
            BitWriter.JumpToByteBoundary(ref storageIx, storage);
        }
    }

    /// <summary>
    /// The commands, literals and distances of <see cref="StoreMetaBlock"/>: the bit position past them. In a
    /// method of its own, with what each symbol uses in locals and the encoders for the block switches only, so
    /// that the JIT keeps the loops in registers.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StoreSymbols(ref BlockEncoder literalEnc, ref BlockEncoder commandEnc, ref BlockEncoder distanceEnc, byte* input, nuint pos, nuint mask, byte prevByte, byte prevByte2, byte* contextLut, Command* commands, nuint numCommands, int storageIx, byte* storage)
    {
        nuint literalsLeft = literalEnc.BlockLen;
        nuint commandsLeft = commandEnc.BlockLen;
        nuint distancesLeft = distanceEnc.BlockLen;
        uint* commandCodes = commandEnc.BlockCodes;
        var sink = new BitSink(storageIx, storage);
        for (Command* cmd = commands; cmd < commands + numCommands; ++cmd)
        {
            if (commandsLeft == 0)
            {
                sink = NextBlock(ref commandEnc, sink);
                commandsLeft = commandEnc.BlockLen;
                commandCodes = commandEnc.BlockCodes;
            }

            --commandsLeft;
            StoreCommand(cmd, commandCodes[cmd->CmdPrefix], ref sink);
            for (nuint left = cmd->InsertLen; left != 0;)
            {
                if (literalsLeft == 0)
                {
                    sink = NextBlock(ref literalEnc, sink);
                    literalsLeft = literalEnc.BlockLen;
                }

                nuint run = Math.Min(left, literalsLeft);
                literalsLeft -= run;
                left -= run;
                nuint end = pos + run;
                uint* contexts = literalEnc.BlockContexts;
                if (literalEnc.ContextMap == null)
                {
                    uint* codes = literalEnc.BlockCodes;
                    for (; pos < end; ++pos)
                    {
                        uint code = codes[input[pos & mask]];
                        sink.Write((int)(code >> 16), code & 0xFFFF);
                    }
                }
                else
                {
                    uint* codes = literalEnc.Codes;
                    nuint prev = prevByte;
                    nuint prev2 = prevByte2;
                    for (; pos < end; ++pos)
                    {
                        nuint context = (nuint)(contextLut[prev] | contextLut[256 + prev2]);
                        prev2 = prev;
                        prev = input[pos & mask];
                        uint code = codes[((nuint)contexts[context] << 8) + prev];
                        sink.Write((int)(code >> 16), code & 0xFFFF);
                    }

                    prevByte = (byte)prev;
                    prevByte2 = (byte)prev2;
                }
            }

            uint copyLen = Commands.CopyLen(cmd);
            pos += copyLen;
            if (copyLen != 0)
            {
                prevByte2 = input[(pos - 2) & mask];
                prevByte = input[(pos - 1) & mask];
                if (cmd->CmdPrefix >= 128)
                {
                    if (distancesLeft == 0)
                    {
                        sink = NextBlock(ref distanceEnc, sink);
                        distancesLeft = distanceEnc.BlockLen;
                    }

                    --distancesLeft;
                    uint* codes = distanceEnc.ContextMap == null
                        ? distanceEnc.BlockCodes
                        : distanceEnc.Codes + (distanceEnc.BlockContexts[Commands.DistanceContext(cmd)] * distanceEnc.HistogramLength);
                    StoreDistance(cmd, codes[cmd->DistPrefix & 0x3FF], ref sink);
                }
            }
        }

        return sink.Finish(storage);
    }

    /// <summary>brotli's <c>BuildHistograms</c>.</summary>
    private static void BuildHistograms(MetaBlockStorage arena, byte* input, nuint startPos, nuint mask, Command* commands, nuint numCommands, HistogramLiteral* litHisto, HistogramCommand* cmdHisto, HistogramDistance* distHisto)
    {
        byte* literals = arena.Literals;
        uint* commandCounts = Histogram.Data(cmdHisto);
        uint* distanceCounts = Histogram.Data(distHisto);
        nuint pos = startPos;
        nuint count = 0;
        nuint numDistances = 0;
        for (Command* cmd = commands; cmd < commands + numCommands; ++cmd)
        {
            ++commandCounts[cmd->CmdPrefix];
            nuint left = cmd->InsertLen;
            do
            {
                // SAFETY: the literals, fewer than the ring buffer's tail, are contiguous in it.
                nuint part = Math.Min(left, Histogram.LiteralsAtOnce - count);
                Histogram.LineUp(literals + count, input + (pos & mask), part);
                count += part;
                pos += part;
                left -= part;
                if (count == Histogram.LiteralsAtOnce)
                {
                    Histogram.AddLiterals(litHisto, literals, count);
                    count = 0;
                }
            }
            while (left != 0);

            uint copyLen = Commands.CopyLen(cmd);
            pos += copyLen;
            if (copyLen != 0 && cmd->CmdPrefix >= 128)
            {
                ++distanceCounts[cmd->DistPrefix & 0x3FF];
                ++numDistances;
            }
        }

        Histogram.AddLiterals(litHisto, literals, count);
        cmdHisto->TotalCount += numCommands;
        distHisto->TotalCount += numDistances;
    }

    /// <summary>brotli's <c>StoreDataWithHuffmanCodes</c>: the commands, literals and distances, a code each.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreDataWithHuffmanCodes(byte* input, nuint startPos, nuint mask, Command* commands, nuint numCommands, byte* litDepth, ushort* litBits, byte* cmdDepth, ushort* cmdBits, byte* distDepth, ushort* distBits, ref int storageIx, byte* storage)
    {
        nuint pos = startPos;

        // The literal codes combined, bits and depth from bit 16: one load a literal, and three literals, of 15
        // bits at most each, one write.
        uint* litCodes = stackalloc uint[256];
        BitWriter.CombineCodes(litDepth, litBits, litCodes, 256);

        var sink = new BitSink(storageIx, storage);
        for (nuint i = 0; i < numCommands; ++i)
        {
            Command* cmd = commands + i;
            nuint cmdCode = cmd->CmdPrefix;
            StoreCommand(cmd, cmdBits[cmdCode] | ((uint)cmdDepth[cmdCode] << 16), ref sink);
            nuint j = cmd->InsertLen;
            for (; j >= 3; j -= 3)
            {
                uint code = litCodes[input[pos & mask]];
                ulong bits = code & 0xFFFF;
                int count = (int)(code >> 16);
                code = litCodes[input[(pos + 1) & mask]];
                bits |= (ulong)(code & 0xFFFF) << count;
                count += (int)(code >> 16);
                code = litCodes[input[(pos + 2) & mask]];
                bits |= (ulong)(code & 0xFFFF) << count;
                count += (int)(code >> 16);
                sink.Write(count, bits);
                pos += 3;
            }

            for (; j != 0; --j)
            {
                uint code = litCodes[input[pos & mask]];
                sink.Write((int)(code >> 16), code & 0xFFFF);
                ++pos;
            }

            uint copyLen = Commands.CopyLen(cmd);
            pos += copyLen;
            if (copyLen != 0 && cmd->CmdPrefix >= 128)
            {
                nuint distCode = (nuint)(cmd->DistPrefix & 0x3FF);
                StoreDistance(cmd, distBits[distCode] | ((uint)distDepth[distCode] << 16), ref sink);
            }
        }

        storageIx = sink.Finish(storage);
    }

    /// <summary>brotli's <c>BrotliStoreMetaBlockTrivial</c>: quality 3, a code a category.</summary>
    public static void StoreMetaBlockTrivial(MetaBlockStorage arena, byte* input, nuint startPos, int length, nuint mask, bool isLast, in DistanceParams dist, Command* commands, nuint numCommands, ref int storageIx, byte* storage)
    {
        int numDistanceSymbols = (int)dist.AlphabetSizeMax;
        StoreCompressedMetaBlockHeader(isLast, length, ref storageIx, storage);
        HistogramLiteral* litHisto = arena.LiteralHistogram;
        HistogramCommand* cmdHisto = arena.CommandHistogram;
        HistogramDistance* distHisto = arena.DistanceHistogram;
        Histogram.Clear(litHisto);
        Histogram.Clear(cmdHisto);
        Histogram.Clear(distHisto);
        BuildHistograms(arena, input, startPos, mask, commands, numCommands, litHisto, cmdHisto, distHisto);
        BitWriter.Write(13, 0, ref storageIx, storage);
        HuffmanTree* tree = arena.Tree;
        BuildAndStoreHuffmanTree(Histogram.Data(litHisto), Prefix.NumLiteralSymbols, Prefix.NumLiteralSymbols, tree, arena.LiteralDepth, arena.LiteralBits, ref storageIx, storage);
        BuildAndStoreHuffmanTree(Histogram.Data(cmdHisto), Prefix.NumCommandSymbols, Prefix.NumCommandSymbols, tree, arena.CommandDepth, arena.CommandBits, ref storageIx, storage);
        BuildAndStoreHuffmanTree(Histogram.Data(distHisto), MaxSimpleDistanceAlphabetSize, numDistanceSymbols, tree, arena.DistanceDepth, arena.DistanceBits, ref storageIx, storage);
        StoreDataWithHuffmanCodes(input, startPos, mask, commands, numCommands, arena.LiteralDepth, arena.LiteralBits, arena.CommandDepth, arena.CommandBits, arena.DistanceDepth, arena.DistanceBits, ref storageIx, storage);
        if (isLast)
        {
            BitWriter.JumpToByteBoundary(ref storageIx, storage);
        }
    }

    /// <summary>
    /// brotli's <c>BrotliStoreMetaBlockFast</c>: quality 2, fast codes, and the static codes of commands
    /// and distances for 128 commands or fewer.
    /// </summary>
    public static void StoreMetaBlockFast(MetaBlockStorage arena, byte* input, nuint startPos, int length, nuint mask, bool isLast, in DistanceParams dist, Command* commands, nuint numCommands, ref int storageIx, byte* storage)
    {
        uint numDistanceSymbols = dist.AlphabetSizeMax;
        int distanceAlphabetBits = FastLog.Log2FloorNonZero(numDistanceSymbols - 1) + 1;
        StoreCompressedMetaBlockHeader(isLast, length, ref storageIx, storage);
        BitWriter.Write(13, 0, ref storageIx, storage);
        HuffmanTree* tree = arena.Tree;
        if (numCommands <= 128)
        {
            uint* histogram = (uint*)Histogram.Data(arena.LiteralHistogram);
            new Span<uint>(histogram, Prefix.NumLiteralSymbols).Clear();
            nuint pos = startPos;
            nuint numLiterals = 0;
            for (nuint i = 0; i < numCommands; ++i)
            {
                Command* cmd = commands + i;
                for (nuint j = cmd->InsertLen; j != 0; --j)
                {
                    ++histogram[input[pos & mask]];
                    ++pos;
                }

                numLiterals += cmd->InsertLen;
                pos += Commands.CopyLen(cmd);
            }

            BuildAndStoreHuffmanTreeFast(tree, histogram, numLiterals, 8, arena.LiteralDepth, arena.LiteralBits, ref storageIx, storage);

            // brotli's StoreStaticCommandHuffmanTree and StoreStaticDistanceHuffmanTree.
            BitWriter.Write(56, 0x0092624416307003, ref storageIx, storage);
            BitWriter.Write(3, 0, ref storageIx, storage);
            BitWriter.Write(28, 0x0369DC03, ref storageIx, storage);
            fixed (byte* cmdDepth = EncoderTables.StaticCommandCodeDepth)
            fixed (ushort* cmdBits = EncoderTables.StaticCommandCodeBits)
            fixed (byte* distDepth = EncoderTables.StaticDistanceCodeDepth)
            fixed (ushort* distBits = EncoderTables.StaticDistanceCodeBits)
            {
                StoreDataWithHuffmanCodes(input, startPos, mask, commands, numCommands, arena.LiteralDepth, arena.LiteralBits, cmdDepth, cmdBits, distDepth, distBits, ref storageIx, storage);
            }
        }
        else
        {
            HistogramLiteral* litHisto = arena.LiteralHistogram;
            HistogramCommand* cmdHisto = arena.CommandHistogram;
            HistogramDistance* distHisto = arena.DistanceHistogram;
            Histogram.Clear(litHisto);
            Histogram.Clear(cmdHisto);
            Histogram.Clear(distHisto);
            BuildHistograms(arena, input, startPos, mask, commands, numCommands, litHisto, cmdHisto, distHisto);
            BuildAndStoreHuffmanTreeFast(tree, Histogram.Data(litHisto), *Histogram.TotalCount(litHisto), 8, arena.LiteralDepth, arena.LiteralBits, ref storageIx, storage);
            BuildAndStoreHuffmanTreeFast(tree, Histogram.Data(cmdHisto), *Histogram.TotalCount(cmdHisto), 10, arena.CommandDepth, arena.CommandBits, ref storageIx, storage);
            BuildAndStoreHuffmanTreeFast(tree, Histogram.Data(distHisto), *Histogram.TotalCount(distHisto), distanceAlphabetBits, arena.DistanceDepth, arena.DistanceBits, ref storageIx, storage);
            StoreDataWithHuffmanCodes(input, startPos, mask, commands, numCommands, arena.LiteralDepth, arena.LiteralBits, arena.CommandDepth, arena.CommandBits, arena.DistanceDepth, arena.DistanceBits, ref storageIx, storage);
        }

        if (isLast)
        {
            BitWriter.JumpToByteBoundary(ref storageIx, storage);
        }
    }

    /// <summary>brotli's <c>BROTLI_CONTEXT_LUT</c>: the context lookup table of a literal context mode.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte* ContextLut(int mode) =>
        (byte*)Unsafe.AsPointer(ref Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(Context.Lookup), mode << 9));
}

/// <summary>The memory of the meta-block storage functions: brotli's arenas, pinned and kept.</summary>
internal sealed unsafe class MetaBlockStorage
{
    private readonly PinnedBuffer<HuffmanTree> _tree = new();
    private readonly PinnedBuffer<byte> _fixed = new();
    private readonly PinnedBuffer<uint> _rleSymbols = new();
    private readonly PinnedBuffer<uint>[] _symbolCodes = [new(), new(), new()];
    private readonly PinnedBuffer<HistogramLiteral> _literalHistogram = new();
    private readonly PinnedBuffer<HistogramCommand> _commandHistogram = new();
    private readonly PinnedBuffer<HistogramDistance> _distanceHistogram = new();
    private readonly byte* _fixedBase;

    /// <summary>The bytes the storage's arenas hold.</summary>
    public long RetainedBytes
    {
        get
        {
            long bytes = _tree.Bytes + _fixed.Bytes + _rleSymbols.Bytes + _literalHistogram.Bytes + _commandHistogram.Bytes + _distanceHistogram.Bytes;
            foreach (PinnedBuffer<uint> codes in _symbolCodes)
            {
                bytes += codes.Bytes;
            }

            return bytes;
        }
    }

    private const int ContextMapSymbols = Prefix.MaxBlockTypes + 16;
    private const int CodesOffset = 0;
    private const int CodesSize = ((Prefix.MaxBlockTypes + 2 + Prefix.NumBlockLengthSymbols) * 3) + 8;
    private const int HistogramOffset = CodesOffset + (3 * CodesSize);
    private const int DepthsOffset = HistogramOffset + (sizeof(uint) * ContextMapSymbols);
    private const int BitsOffset = DepthsOffset + ContextMapSymbols + 16;
    private const int LiteralDepthOffset = BitsOffset + (sizeof(ushort) * ContextMapSymbols);
    private const int LiteralBitsOffset = LiteralDepthOffset + Prefix.NumLiteralSymbols;
    private const int CommandDepthOffset = LiteralBitsOffset + (sizeof(ushort) * Prefix.NumLiteralSymbols);
    private const int CommandBitsOffset = CommandDepthOffset + Prefix.NumCommandSymbols;
    private const int DistanceDepthOffset = CommandBitsOffset + (sizeof(ushort) * Prefix.NumCommandSymbols);
    private const int DistanceBitsOffset = DistanceDepthOffset + HistogramDistance.Symbols;
    private const int LiteralsOffset = DistanceBitsOffset + (sizeof(ushort) * HistogramDistance.Symbols);
    private const int FixedSize = LiteralsOffset + Histogram.LiteralsAtOnce + Histogram.LiteralsSlack;

    public MetaBlockStorage()
    {
        Tree = _tree.Ensure(BitStream.MaxHuffmanTreeSize);
        _fixedBase = _fixed.Ensure(FixedSize);
        LiteralHistogram = _literalHistogram.Ensure(1);
        CommandHistogram = _commandHistogram.Ensure(1);
        DistanceHistogram = _distanceHistogram.Ensure(1);
    }

    public HuffmanTree* Tree { get; }

    public HistogramLiteral* LiteralHistogram { get; }

    public HistogramCommand* CommandHistogram { get; }

    public HistogramDistance* DistanceHistogram { get; }

    public uint* ContextMapHistogram => (uint*)(_fixedBase + HistogramOffset);

    public byte* ContextMapDepths => _fixedBase + DepthsOffset;

    public ushort* ContextMapBits => (ushort*)(_fixedBase + BitsOffset);

    public byte* LiteralDepth => _fixedBase + LiteralDepthOffset;

    public ushort* LiteralBits => (ushort*)(_fixedBase + LiteralBitsOffset);

    public byte* CommandDepth => _fixedBase + CommandDepthOffset;

    public ushort* CommandBits => (ushort*)(_fixedBase + CommandBitsOffset);

    public byte* DistanceDepth => _fixedBase + DistanceDepthOffset;

    public ushort* DistanceBits => (ushort*)(_fixedBase + DistanceBitsOffset);

    /// <summary>The literals that are lined up to be counted.</summary>
    public byte* Literals => _fixedBase + LiteralsOffset;

    /// <summary>The block switch codes of the category <paramref name="category"/>.</summary>
    public byte* Codes(int category) => _fixedBase + CodesOffset + (category * CodesSize);

    public uint* RleSymbols(nuint size) => _rleSymbols.Ensure(size);

    /// <summary>The codes of the category <paramref name="category"/>'s symbols, combined.</summary>
    public uint* SymbolCodes(int category, nuint size) => _symbolCodes[category].Ensure(size);

    /// <summary>The depths of one histogram's symbols, of any category.</summary>
    public byte* SymbolDepths => CommandDepth;

    /// <summary>The bits of one histogram's symbols, of any category.</summary>
    public ushort* SymbolBits => CommandBits;
}
