using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ManagedCompressions.Internal;
using ManagedCompressions.Zstd.Internal;

namespace ManagedCompressions.Zstd;

public sealed unsafe partial class ZstdCompressor
{
    /// <summary>
    /// Room for a block's compressed form past its size: a block that does not fit its own size, less
    /// the minimum gain, is written raw, so the room only needs the margin its sections may overrun by.
    /// </summary>
    private const int BlockBufferMargin = 2048;

    /// <summary>The smallest block the buffers are sized for: frames smaller than this share it.</summary>
    private const int MinBlockCapacity = 1 << 10;

    /// <summary>libzstd's <c>MIN_CBLOCK_SIZE</c>.</summary>
    private const int MinCompressedBlockSize = 2;

    /// <summary>libzstd's <c>rleMaxLength</c>: a compressed block shorter than this may be RLE instead.</summary>
    private const int RleMaxLength = 25;

    /// <summary>libzstd's <c>SUSPECT_UNCOMPRESSIBLE_LITERAL_RATIO</c>.</summary>
    private const int SuspectUncompressibleLiteralRatio = 20;

    // The block buffer, sized as the sequence store for the largest block so far (see
    // EnsureBlockCapacity), and the room a block's compressed form is given: its size and the margin.
    private byte[] _blockBuffer = [];
    private byte* _blockStart;
    private int _blockBufferSize;
    /// <summary>
    /// The compressor's small pinned tables in one array (see <see cref="PinnedSlab"/>): the block
    /// states', the Huffman workspace's, the sequence counts, the row hash cache and candidates, the
    /// post-splitter's counts, partitions and scratch.
    /// </summary>
    private readonly PinnedSlab _slab;
    private readonly SequenceStore _store;
    private readonly HuffmanWorkspace _huffmanWorkspace;
    private BlockState _previous;
    private BlockState _next;
    private uint[] _hashTable = [];
    private uint[] _chainTable = [];
    private byte[] _tagTable = [];
    private uint[] _hashTable3 = [];

    /// <summary>
    /// libzstd's <c>tableValidEnd</c>, for each table of indices: how many entries, from the first, hold
    /// none at or above the next frame's. All of them, as frames continue the indices of the last; but
    /// a frame that copies a prepared dictionary's tables restarts at the dictionary's, and only the
    /// entries it copied are known below its own: a later frame clears the others before it uses them.
    /// (The tags need no such care: those left over point at cleared entries, which end the search.)
    /// </summary>
    private int _hashTableValid = int.MaxValue;
    private int _chainTableValid = int.MaxValue;
    private int _hashTable3Valid = int.MaxValue;
    private OptimalState? _optimal;
    private LongDistanceMatcher? _longDistanceMatcher;
    private bool _longDistance;
    private readonly uint* _hashCache;
    private readonly uint* _candidates;
    private MatchState _matchState;
    private CompressionParameters _parameters;
    private bool _isFirstBlock;

    /// <summary>The index the next frame starts at: where the last one ended.</summary>
    private uint _nextIndex = WindowStartIndex;

    /// <summary>
    /// The memory the compressor holds on to, roughly: its tables and block buffers, the long-distance
    /// matcher's table; not its workers'.
    /// </summary>
    internal long RetainedBytes =>
        (4L * (_hashTable.Length + _chainTable.Length + _hashTable3.Length)) + _tagTable.Length + _blockBuffer.Length
        + (3L * _store.Capacity) + (_longDistanceMatcher?.RetainedBytes ?? 0);

    /// <summary>The last frame's <see cref="MatchState.RowHashSalt"/>, of which the next frame's is drawn.</summary>
    private ulong _rowHashSalt;

    /// <summary>
    /// libzstd's <c>ZSTD_resetCCtx_internal</c> for a frame: the tables sized for its parameters, the
    /// window placed after the last frame's (restarting, tables cleared, only near the index limit),
    /// the long-distance matcher started afresh when on, and the block state every frame starts from.
    /// </summary>
    /// <param name="parameters">The parameters of the frame's tables.</param>
    /// <param name="source">The frame's content.</param>
    /// <param name="sourceSize">Its size.</param>
    /// <param name="longDistance">Whether the long-distance matcher is on.</param>
    /// <param name="minimumStart">The lowest index the frame may start at: above an attached dictionary's.</param>
    /// <param name="loadedIndices">The indices a dictionary loaded before the source takes.</param>
    /// <param name="stream">
    /// Whether the frame is streamed, its size unknown and <paramref name="source"/> its first chunk:
    /// the indices then restart only when the last frame ended past the limit, as libzstd's
    /// <c>ZSTD_indexTooCloseToMax</c> decides, or when the dictionary loaded would take them past it;
    /// and the stream keeps <see cref="_nextIndex"/> at the window's end as its chunks arrive.
    /// </param>
    /// <param name="plainEntries">Whether a dictionary's tables are to be copied, or searched beside as the frame's are, whose entries are not tagged as <see cref="EntryTags"/>.</param>
    /// <remarks>
    /// A dictionary loaded from a high index would end past the limit: past 4 GiB for one larger than
    /// libzstd's <c>ZSTD_CHUNKSIZE_MAX</c>, which wrapped its end and read its tables' positions outside
    /// it, and else past the overflow correction, which dropped it once it came. libzstd restarts for the
    /// first (<c>ZSTD_dictTooBig</c>) and drops the dictionary in the second
    /// (<c>ZSTD_overflowCorrectIfNeeded</c>); a frame started low writes what a new encoder writes in both.
    /// </remarks>
    private void BeginFrame(
        CompressionParameters parameters, byte* source, int sourceSize, bool longDistance, uint minimumStart = WindowStartIndex, ulong loadedIndices = 0, bool stream = false, bool plainEntries = false)
    {
        _parameters = parameters;
        _frameParameters = parameters;
        // btultra2 moves the window past its first block once (OptimalMatchFinder): the frame may
        // reach a block's indices further than its size.
        uint shift = parameters.Strategy == Strategy.BinaryTreeUltra2 ? (uint)FrameFormat.MaxBlockSize : 0;
        bool restart = stream
            ? (ulong)Math.Max(_nextIndex, minimumStart) + loadedIndices > IndexLimit
            : (ulong)Math.Max(_nextIndex, minimumStart) + loadedIndices + (ulong)sourceSize + shift > IndexLimit;
        bool rows = parameters.UsesRowMatchFinder;
        int hashSize = 1 << parameters.HashLog;
        int chainSize = parameters.Strategy == Strategy.Fast || rows ? 0 : 1 << parameters.ChainLog;
        int hashLog3 = parameters.Strategy >= Strategy.BinaryTreeOptimal && parameters.MinMatch == 3
            ? Math.Min(OptimalMatchFinder.HashLog3Max, parameters.WindowLog)
            : 0;
        int hashSize3 = hashLog3 == 0 ? 0 : 1 << hashLog3;
        bool tagged = !plainEntries && EntryTags.Fit(parameters) && !FiltersMatches();
        int tagSize = rows && !tagged ? hashSize : 0;
        if (_entriesTagged && !tagged)
        {
            // Entries whose tags an index alone would be mistaken for: none is valid.
            _hashTableValid = 0;
            _chainTableValid = 0;
        }

        uint* hashTable = Reserve(ref _hashTable, ref _hashTableValid, hashSize, restart);
        uint* chainTable = Reserve(ref _chainTable, ref _chainTableValid, chainSize, restart);
        byte* tagTable = Tables.Reserve(ref _tagTable, tagSize, restart);
        uint* hashTable3 = Reserve(ref _hashTable3, ref _hashTable3Valid, hashSize3, restart);

        if (parameters.Strategy >= Strategy.BinaryTreeOptimal)
        {
            // libzstd's ZSTD_invalidateMatchState: the optimal parser's statistics start over.
            _optimal ??= new OptimalState();
            _optimal.LiteralLengthSum = 0;
            _optimal.LongDistance.Count = 0;
            _optimal.LongDistance.Start = 0;
            _optimal.LongDistance.StartInSequence = 0;
        }

        _jobSequenceCount = 0;

        _longDistance = longDistance;
        if (longDistance)
        {
            _longDistanceMatcher ??= new LongDistanceMatcher();
            _longDistanceMatcher.CorrectOverflowFrequently = CorrectOverflowFrequently;
            _longDistanceMatcher.BeginFrame(parameters, source);
            _optimal!.LongDistance.Sequences = _longDistanceMatcher.Sequences;
        }

        if (restart)
        {
            _nextIndex = WindowStartIndex;
            _overflowCorrections = 0;
        }

        uint start = Math.Max(_nextIndex, minimumStart);
        BeginEntryTags(tagged, hashTable, hashSize, chainTable, chainSize, start, restart);
        new Span<uint>(_hashCache, LazyMatchFinder.PackedRowHashCacheSize).Clear();
        _rowHashSalt = NextSalt(_rowHashSalt);
        _matchState = new MatchState
        {
            Base = source - start,
            DictLimit = start,
            LowLimit = start,
            NextToUpdate = start,
            End = start,
            HashTable = hashTable,
            ChainTable = chainTable,
            TagTable = tagTable,
            HashTable3 = hashTable3,
            HashLog3 = hashLog3,
            HashCache = _hashCache,
            Candidates = _candidates,
            RowHashLog = parameters.HashLog - Math.Clamp(parameters.SearchLog, 4, 6),
            RowHashSalt = _rowHashSalt,
            Parameters = parameters,
            Tagged = tagged,
        };

        _nextIndex = stream ? start : start + (uint)sourceSize + shift;
        _previous.Reset();
        _isFirstBlock = true;
    }

    /// <summary>
    /// The salt of a frame's row hashes after <paramref name="salt"/>, the last one's: a step of
    /// SplitMix64, whose every bit changes, those the rows and tags take with them.
    /// </summary>
    internal static ulong NextSalt(ulong salt)
    {
        ulong z = salt + 0x9E3779B97F4A7C15;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
        return z ^ (z >> 31);
    }

    /// <summary>
    /// libzstd's <c>ZSTD_compress_frameChunk</c> over a whole frame: the source cut into blocks, each
    /// compressed, RLE or raw, the last one flagged.
    /// </summary>
    /// <returns>The size of the blocks, or -1 when they do not fit.</returns>
    private int CompressBlocks(byte* source, int sourceSize, byte* destination, int capacity) =>
        CompressBlocks(source, sourceSize, destination, capacity, _parameters.BlockSizeMax(sourceSize), lastChunk: true, savings: 0);

    /// <summary>
    /// libzstd's <c>ZSTD_compress_frameChunk</c>: a chunk of the frame cut into blocks of up to
    /// <paramref name="blockSizeMax"/>, each compressed, RLE or raw, the last one flagged when the
    /// chunk ends the frame. <paramref name="savings"/> is what the frame saved before the chunk
    /// (libzstd's consumed less produced sizes), which allows its blocks to be split.
    /// </summary>
    /// <returns>The size of the blocks, or -1 when they do not fit.</returns>
    private int CompressBlocks(byte* source, int sourceSize, byte* destination, int capacity, int blockSizeMax, bool lastChunk, long savings)
    {
        EnsureBlockCapacity(Math.Min(blockSizeMax, sourceSize));
        int remaining = sourceSize;
        byte* ip = source;
        int op = 0;
        while (remaining > 0)
        {
            int blockSize = OptimalBlockSize(ip, remaining, blockSizeMax, savings);
            int lastBlock = lastChunk && blockSize == remaining ? 1 : 0;
            CorrectOverflowIfNeeded(ip, ip + blockSize);

            // As libzstd: a dictionary dropped for the whole block when the window passes it before
            // the block's end; the window moved from the block's start, covering the block whole,
            // the matches then limited to it by the match finder.
            if (_dictionary is not null)
            {
                _matchState.CheckDictionaryValidity(ip + blockSize);
            }

            _matchState.EnforceMaxDistance(ip);
            if (_matchState.NextToUpdate < _matchState.LowLimit)
            {
                _matchState.NextToUpdate = _matchState.LowLimit;
            }

            SweepEntryTags((uint)(ip - _matchState.Base), (uint)blockSize);

            int blockTotal;
            if (PostSplitterEnabled)
            {
                blockTotal = CompressSplitBlock(ip, blockSize, lastBlock, destination + op, capacity - op);
                if (blockTotal < 0)
                {
                    return -1;
                }

                savings += blockSize - blockTotal;
                ip += blockSize;
                remaining -= blockSize;
                op += blockTotal;
                _isFirstBlock = false;
                continue;
            }

            byte* compressed = BlockOutput(destination + op, capacity - op);
            nuint size = CompressBlock(compressed, (nuint)(_blockBufferSize - FrameFormat.BlockHeaderSize), ip, blockSize);
            if (size == 0)
            {
                // Raw: the block as it is.
                blockTotal = FrameFormat.BlockHeaderSize + blockSize;
                if (capacity - op < blockTotal)
                {
                    return -1;
                }

                Bounds.Within(destination + op, blockTotal, destination, destination + capacity);
                WriteBlockHeader(destination + op, lastBlock, blockSize << 3);
                Buffer.MemoryCopy(ip, destination + op + FrameFormat.BlockHeaderSize, blockSize, blockSize);
            }
            else if (size == 1)
            {
                // RLE: one byte the block repeats.
                blockTotal = FrameFormat.BlockHeaderSize + 1;
                if (capacity - op < blockTotal)
                {
                    return -1;
                }

                Bounds.Within(destination + op, blockTotal, destination, destination + capacity);
                WriteBlockHeader(destination + op, lastBlock, (1 << 1) | (blockSize << 3));
                destination[op + FrameFormat.BlockHeaderSize] = *compressed;
            }
            else
            {
                blockTotal = FrameFormat.BlockHeaderSize + (int)size;
                if (capacity - op < blockTotal)
                {
                    return -1;
                }

                Bounds.Within(destination + op, blockTotal, destination, destination + capacity);
                WriteBlockHeader(destination + op, lastBlock, (2 << 1) | ((int)size << 3));
                CopyBlockOutput(compressed, destination + op, size);
            }

            // The savings so far allow the next blocks to be split: see OptimalBlockSize.
            savings += blockSize - blockTotal;
            ip += blockSize;
            remaining -= blockSize;
            op += blockTotal;
            _isFirstBlock = false;
        }

        return op;
    }

    /// <summary>
    /// Sizes the buffers of a block, the block buffer, the sequence store and the Huffman streams, for
    /// blocks of up to <paramref name="blockSize"/> bytes: a power of two from <see cref="MinBlockCapacity"/>
    /// to the largest block, grown with the frames, never shrunk. A compressor of small records keeps
    /// buffers of their size, some kilobytes, where the largest block takes more than a megabyte.
    /// </summary>
    private void EnsureBlockCapacity(int blockSize)
    {
        if (blockSize > _store.Capacity)
        {
            // The store last, whose capacity says that all of them are this large: an allocation that fails
            // leaves the next call to start over. Each keeps its old size until it has its new buffer.
            int capacity = (int)Math.Min(FrameFormat.MaxBlockSize, BitOperations.RoundUpToPowerOf2((uint)Math.Max(blockSize, MinBlockCapacity)));
            _blockBuffer = GC.AllocateUninitializedArray<byte>(capacity + BlockBufferMargin, pinned: true);
            _blockBufferSize = _blockBuffer.Length;
            _blockStart = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_blockBuffer));
            _huffmanWorkspace.EnsureCapacity(capacity);
            _store.EnsureCapacity(capacity, _parameters.MinMatch);
            return;
        }

        // The sequences, for a frame whose minimum match is shorter than the last ones'.
        _store.EnsureCapacity(_store.Capacity, _parameters.MinMatch);
    }

    /// <summary>
    /// Where a block's compressed form is written: after its header in the destination, when the
    /// destination has the room the block buffer has (the block is then compressed in place, as
    /// libzstd compresses it, and is not copied); else the block buffer, copied out once its size is
    /// known to fit. A block emitted raw or RLE instead is written over whatever was compressed.
    /// </summary>
    private byte* BlockOutput(byte* blockHeader, int capacity) =>
        capacity >= _blockBufferSize ? blockHeader + FrameFormat.BlockHeaderSize : _blockStart + FrameFormat.BlockHeaderSize;

    /// <summary>A compressed block's content after its header, unless <see cref="BlockOutput"/> put it there already.</summary>
    private static void CopyBlockOutput(byte* compressed, byte* blockHeader, nuint size)
    {
        byte* content = blockHeader + FrameFormat.BlockHeaderSize;
        if (compressed != content)
        {
            Buffer.MemoryCopy(compressed, content, size, size);
        }
    }

    /// <summary>
    /// libzstd's <c>ZSTD_optimalBlockSize</c>: full blocks, split before their match finding once
    /// the frame has saved three bytes or more (never the first block, nor incompressible data), at
    /// the depth the strategy allows.
    /// </summary>
    private int OptimalBlockSize(byte* source, int size, int blockSizeMax, long savings)
    {
        const int FullBlock = 128 << 10;
        if (size < FullBlock || blockSizeMax < FullBlock)
        {
            return Math.Min(size, blockSizeMax);
        }

        if (savings < 3)
        {
            return FullBlock;
        }

        ReadOnlySpan<byte> splitLevels = [0, 0, 1, 2, 2, 3, 3, 4, 4, 4];
        return BlockSplitter.Split(source, blockSizeMax, splitLevels[(int)_parameters.Strategy]);
    }

    /// <summary>
    /// libzstd's <c>ZSTD_compressBlock_internal</c> for a block of a frame: its sequences, then its
    /// entropy coding; an RLE block if it is one byte repeated and compresses to little; the block
    /// state handed on only if it is compressed.
    /// </summary>
    /// <returns>The size of the compressed block, 1 for an RLE block (its byte written), 0 for a raw one.</returns>
    private nuint CompressBlock(byte* destination, nuint capacity, byte* source, int size)
    {
        nuint compressedSize;
        if (size < MinCompressedBlockSize + FrameFormat.BlockHeaderSize + 1 + 1)
        {
            // Too small to try.
            compressedSize = 0;
            SkipJobSequences(size);
        }
        else
        {
            FindSequences(source, size);
            compressedSize = EntropyCompress(_store.Whole, destination, capacity, (nuint)size);
            if (!_isFirstBlock && compressedSize < RleMaxLength && IsRle(source, size))
            {
                // libzstd never makes the first block RLE: zstd up to 1.4.3 refused such frames.
                compressedSize = 1;
                destination[0] = source[0];
            }
        }

        if (Recorder is not null)
        {
            Record(source, size, compressedSize);
        }

        if (compressedSize > 1)
        {
            (_previous, _next) = (_next, _previous);
        }

        if (_previous.OffsetRepeat == FseRepeat.Valid)
        {
            _previous.OffsetRepeat = FseRepeat.Check;
        }

        return compressedSize;
    }

    /// <summary>
    /// <see cref="Tables.Reserve"/> for a table of indices, whose entries past <paramref name="valid"/>
    /// are cleared first (libzstd's <c>ZSTD_cwksp_clean_tables</c>): all of them are then valid.
    /// </summary>
    private static uint* Reserve(ref uint[] table, ref int valid, int size, bool restart)
    {
        uint[] before = table;
        uint* entries = Tables.Reserve(ref table, size, restart);
        if (restart || table != before)
        {
            valid = int.MaxValue;
        }
        else if (valid < size)
        {
            new Span<uint>(entries + valid, size - valid).Clear();
            valid = size;
        }

        return entries;
    }

    /// <summary>
    /// libzstd's <c>ZSTD_buildSeqStore</c>: the block's sequences and literals into the store, the
    /// repeat offsets of the next block state updated from the previous one's.
    /// </summary>
    private void FindSequences(byte* source, int size)
    {
        _store.Reset();
        MatchFinder.EnterWindow(_matchState);
        AssertTables();

        // A limited update after a very long match.
        uint current = (uint)(source - _matchState.Base);
        if (current > _matchState.NextToUpdate + 384)
        {
            _matchState.NextToUpdate = current - Math.Min(192, current - _matchState.NextToUpdate - 384);
        }

        uint* rep = _next.Rep;
        rep[0] = _previous.Rep[0];
        rep[1] = _previous.Rep[1];
        rep[2] = _previous.Rep[2];
        if (_optimal is not null)
        {
            // libzstd's opt.symbolCosts: the block state before, a dictionary's for the first block.
            _optimal.SymbolCosts = _previous;
        }
        if (_longDistance)
        {
            // libzstd's ZSTD_ldm_blockCompress for the optimal parsers: the block's long-distance
            // matches are only offered to the parser, which weighs them with its own.
            _optimal!.LongDistance.Count = _longDistanceMatcher!.GenerateSequences(source, (nuint)size);
        }
        else if (_jobSequenceCount != 0)
        {
            // A job's sequences (libzstd's externSeqStore), offered the same way while some are left,
            // from where the block before stopped.
            _optimal!.LongDistance.Sequences = _jobSequences;
            _optimal.LongDistance.Count = _optimal.LongDistance.Start < _jobSequenceCount ? _jobSequenceCount : 0;
        }

        if (_matchState.LowLimit < _matchState.DictLimit || _matchState.Dictionary != null)
        {
            // libzstd's ZSTD_matchState_dictMode: a segment below the prefix (extDict), or an
            // attached dictionary.
            nuint dictionaryLiterals = FindSequencesWithDictionary(source, size, rep);
            _store.StoreLastLiterals(source + size - (nint)dictionaryLiterals, dictionaryLiterals);
            _store.ComputeCodes();
            _store.AssertWithin((nuint)size);
            MatchFinder.LeaveWindow();
            SkipJobSequences(size);
            return;
        }

        nuint lastLiterals = _parameters.Strategy switch
        {
            Strategy.Fast => FastMatchFinder.CompressBlock(ref _matchState, _store, rep, source, (nuint)size),
            Strategy.DoubleFast => DoubleFastMatchFinder.CompressBlock(ref _matchState, _store, rep, source, (nuint)size, FiltersMatches()),
            < Strategy.BinaryTreeOptimal => LazyMatchFinder.CompressBlock(ref _matchState, _store, rep, source, (nuint)size),
            _ => OptimalMatchFinder.CompressBlock(ref _matchState, _optimal!, _store, rep, source, (nuint)size),
        };

        _store.StoreLastLiterals(source + size - (nint)lastLiterals, lastLiterals);
        _store.ComputeCodes();
        _store.AssertWithin((nuint)size);
        MatchFinder.LeaveWindow();
        SkipJobSequences(size);
    }

    /// <summary>
    /// Asserts that the match finder's tables hold what its parameters index: the hash table, the chain or
    /// binary tree, the row tags, the hash table of three-byte matches. They were reserved for the frame's
    /// parameters, or for a dictionary's whose tables were copied: those the match state carries.
    /// </summary>
    [Conditional("DEBUG")]
    private void AssertTables()
    {
        CompressionParameters parameters = _matchState.Parameters;
        bool rows = parameters.UsesRowMatchFinder;
        Tables.AssertHolds(_hashTable, _matchState.HashTable, 1 << parameters.HashLog);
        Tables.AssertHolds(_chainTable, _matchState.ChainTable, parameters.Strategy == Strategy.Fast || rows ? 0 : 1 << parameters.ChainLog);
        Tables.AssertHolds(_tagTable, _matchState.TagTable, rows && !_matchState.Tagged ? 1 << parameters.HashLog : 0);
        Tables.AssertHolds(_hashTable3, _matchState.HashTable3, _matchState.HashLog3 == 0 ? 0 : 1 << _matchState.HashLog3);
    }

    /// <summary>
    /// libzstd's <c>ZSTD_ldm_skipRawSeqStoreBytes</c> on a job's sequences after each block, searched
    /// or too small to: the next one starts past it.
    /// </summary>
    private void SkipJobSequences(int size)
    {
        if (_jobSequenceCount != 0)
        {
            _optimal!.LongDistance.Advance((uint)size, _jobSequenceCount);
        }
    }

    /// <summary>
    /// Whether the experimental match filter is on (<see cref="ZstdExperimentalOptions.EntropyAwareMatches"/>):
    /// then the block's literal cost is to be estimated, at its first match.
    /// </summary>
    private bool FiltersMatches()
    {
        if ((Experimental & ZstdExperimentalOptions.EntropyAwareMatches) == 0)
        {
            return false;
        }

        _matchState.LiteralCost16 = EntropyMatchFilter.Unknown;
        return true;
    }

    /// <summary>libzstd's <c>ZSTD_isRLE</c>: whether every byte equals the first.</summary>
    private static bool IsRle(byte* source, int size)
    {
        return new ReadOnlySpan<byte>(source + 1, size - 1).IndexOfAnyExcept(source[0]) < 0;
    }

    /// <summary>libzstd's <c>ZSTD_minGain</c>: what a compressed block or literals section must save.</summary>
    private static nuint MinGain(nuint size, Strategy strategy)
    {
        int minLog = strategy >= Strategy.BinaryTreeUltra ? (int)strategy - 1 : 6;
        return (size >> minLog) + 2;
    }

    /// <summary>
    /// libzstd's <c>ZSTD_entropyCompressSeqStore</c>: the literals section, then the sequences section.
    /// </summary>
    /// <returns>The size of the compressed block, or 0 when it is not worth it.</returns>
    private nuint EntropyCompress(in SequenceSection section, byte* destination, nuint capacity, nuint blockSize)
    {
        Strategy strategy = _parameters.Strategy;
        byte* op = destination;
        byte* oend = destination + capacity;
        nuint sequenceCount = section.SequenceCount;
        nuint literalCount = section.LiteralCount;

        // ---- literals; suspected incompressible from their ratio to the sequences
        bool suspectUncompressible = sequenceCount == 0 || literalCount / sequenceCount >= SuspectUncompressibleLiteralRatio;
        bool literalCompressionDisabled = strategy == Strategy.Fast && _parameters.TargetLength > 0;
        op += CompressLiterals(op, capacity, section.LiteralsStart, literalCount, literalCompressionDisabled, suspectUncompressible);
        Debug.Assert(op <= oend, "the literals section within the block's room");

        // ---- the sequences section's header, then its tables and bitstream
        if (oend - op < 3 + 1)
        {
            return 0;
        }

        op += SequenceEncoder.WriteSequenceCount(op, sequenceCount);
        if (sequenceCount == 0)
        {
            // The tables carry over as if repeated.
            _next.CopySequenceTablesFrom(_previous);
        }
        else
        {
            byte* modes = op++;
            SequenceEncoder.Statistics stats = SequenceEncoder.BuildStatistics(section, _previous, _next, op, strategy);
            *modes = (byte)(((int)stats.LiteralLengths << 6) + ((int)stats.Offsets << 4) + ((int)stats.MatchLengths << 2));
            op += stats.Size;
            Debug.Assert(op <= oend, "the tables' descriptions within the block's room");

            nuint bitstreamSize = SequenceEncoder.EncodeSequences(
                op, (nuint)(oend - op), _next.LiteralLengths, _next.Offsets, _next.MatchLengths, section.SequencesStart, sequenceCount);
            if (bitstreamSize == 0)
            {
                return 0;
            }

            op += bitstreamSize;
            Debug.Assert(op <= oend, "the bitstream within the block's room");

            // zstd up to 1.3.4 refuses a last table description of 2 bytes followed by a bitstream of
            // one: such a block is written raw.
            if (stats.LastCountSize != 0 && stats.LastCountSize + bitstreamSize < 4)
            {
                return 0;
            }
        }

        nuint compressedSize = (nuint)(op - destination);
        if (compressedSize >= blockSize - MinGain(blockSize, strategy))
        {
            return 0;
        }

        return compressedSize;
    }

    /// <summary>
    /// libzstd's <c>ZSTD_compressLiterals</c>: raw below a size, Huffman-coded with the previous tree or
    /// a new one, one stream below 256 literals, four from there, RLE when they are one byte repeated,
    /// raw when the coding does not gain enough. <c>_next</c>'s tree is the one used.
    /// </summary>
    /// <returns>The size of the literals section.</returns>
    private nuint CompressLiterals(byte* destination, nuint capacity, byte* source, nuint size, bool disabled, bool suspectUncompressible)
    {
        Strategy strategy = _parameters.Strategy;
        nuint headerSize = 3 + (size >= 1 << 10 ? 1u : 0u) + (size >= 16 << 10 ? 1u : 0u);
        bool singleStream = size < 256;
        SymbolEncodingType type = SymbolEncodingType.Compressed;

        // The previous tree, assumed reused: the state takes a new one only when it is used.
        _next.Huffman = _previous.Huffman;
        _next.HuffmanRepeat = _previous.HuffmanRepeat;
        if (disabled || size < MinLiteralsToCompress(strategy, _previous.HuffmanRepeat))
        {
            AssertRawLiterals(capacity, size);
            return WriteRawLiterals(destination, source, size);
        }

        Debug.Assert(capacity >= headerSize + 1);
        HuffmanRepeat repeat = _previous.HuffmanRepeat;
        bool preferRepeat = strategy < Strategy.Lazy && size <= 1024;
        bool optimalDepth = strategy >= Strategy.BinaryTreeUltra;
        if (repeat == HuffmanRepeat.Valid && headerSize == 3)
        {
            singleStream = true;
        }

        HuffmanCTable fresh = _next.FreshHuffman(_previous);
        nuint compressed = HuffmanEncoder.Compress(
            destination + headerSize, capacity - headerSize, source, size, singleStream, _previous.Huffman, fresh,
            _huffmanWorkspace, ref repeat, preferRepeat, optimalDepth, suspectUncompressible);
        if (repeat != HuffmanRepeat.None)
        {
            type = SymbolEncodingType.Repeat;
        }

        nuint minGain = MinGain(size, strategy);
        if (compressed == 0 || compressed >= size - minGain)
        {
            AssertRawLiterals(capacity, size);
            return WriteRawLiterals(destination, source, size);
        }

        if (compressed == 1)
        {
            // One symbol, or, for fewer than 8 literals, possibly one byte of stream: checked.
            if (size >= 8 || new ReadOnlySpan<byte>(source + 1, (int)size - 1).IndexOfAnyExcept(source[0]) < 0)
            {
                return WriteRleLiterals(destination, source, size);
            }
        }

        if (type == SymbolEncodingType.Compressed)
        {
            _next.Huffman = fresh;
            _next.HuffmanRepeat = HuffmanRepeat.Check;
        }

        uint lhc;
        switch (headerSize)
        {
            case 3:
                lhc = (uint)type + ((singleStream ? 0u : 1u) << 2) + ((uint)size << 4) + ((uint)compressed << 14);
                destination[0] = (byte)lhc;
                destination[1] = (byte)(lhc >> 8);
                destination[2] = (byte)(lhc >> 16);
                break;
            case 4:
                lhc = (uint)type + (2u << 2) + ((uint)size << 4) + ((uint)compressed << 18);
                Unsafe.WriteUnaligned(destination, lhc);
                break;
            default:
                lhc = (uint)type + (3u << 2) + ((uint)size << 4) + ((uint)compressed << 22);
                Unsafe.WriteUnaligned(destination, lhc);
                destination[4] = (byte)(compressed >> 10);
                break;
        }

        return headerSize + compressed;
    }

    /// <summary>
    /// Asserts that raw literals, with the largest header of a literals section, fit the room of a block:
    /// its content and the margin of the block buffer, which raw literals never exceed.
    /// </summary>
    [Conditional("DEBUG")]
    private static void AssertRawLiterals(nuint capacity, nuint size) =>
        Debug.Assert(size + 5 <= capacity, "raw literals within the block's room");

    /// <summary>
    /// libzstd's <c>ZSTD_minLiteralsToCompress</c>: 64 literals for the fast strategies, halving for
    /// each stronger one down to 8; 6 with a tree known valid.
    /// </summary>
    private static nuint MinLiteralsToCompress(Strategy strategy, HuffmanRepeat repeat)
    {
        int shift = Math.Min(9 - (int)strategy, 3);
        return repeat == HuffmanRepeat.Valid ? 6u : (nuint)8 << shift;
    }

    /// <summary>libzstd's <c>ZSTD_noCompressLiterals</c>.</summary>
    private static nuint WriteRawLiterals(byte* destination, byte* source, nuint size)
    {
        nuint headerSize = WriteLiteralsHeader(destination, (uint)SymbolEncodingType.Basic, size);
        Buffer.MemoryCopy(source, destination + headerSize, size, size);
        return headerSize + size;
    }

    /// <summary>libzstd's <c>ZSTD_compressRleLiteralsBlock</c>.</summary>
    private static nuint WriteRleLiterals(byte* destination, byte* source, nuint size)
    {
        nuint headerSize = WriteLiteralsHeader(destination, (uint)SymbolEncodingType.Rle, size);
        destination[headerSize] = *source;
        return headerSize + 1;
    }

    /// <summary>The header of a raw or RLE literals section: the size in 5, 12 or 20 bits.</summary>
    private static nuint WriteLiteralsHeader(byte* destination, uint type, nuint size)
    {
        if (size <= 31)
        {
            destination[0] = (byte)(type + ((uint)size << 3));
            return 1;
        }

        if (size <= 4095)
        {
            Unsafe.WriteUnaligned(destination, (ushort)(type + (1u << 2) + ((uint)size << 4)));
            return 2;
        }

        uint value = type + (3u << 2) + ((uint)size << 4);
        destination[0] = (byte)value;
        destination[1] = (byte)(value >> 8);
        destination[2] = (byte)(value >> 16);
        return 3;
    }
}
