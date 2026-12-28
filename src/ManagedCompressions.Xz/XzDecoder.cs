using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using ManagedCompressions.Internal;
using ManagedCompressions.Xz.Internal;

namespace ManagedCompressions.Xz;

/// <summary>
/// Decompresses <c>.xz</c> streams as their bytes arrive and as room comes for their content: a stream
/// may be cut anywhere across calls, and its content may be larger than any buffer. The streaming
/// counterpart of <see cref="XzDecompressor"/>, shaped as System.IO.Compression's decoders.
/// </summary>
/// <remarks>
/// <para>
/// It accepts and refuses the streams liblzma 5.8.5's <c>lzma_stream_decoder</c> does with
/// <c>LZMA_CONCATENATED</c>, however they arrive, and <see cref="LastError"/> names the check that
/// failed. Its memory is bounded by the dictionary a block declares, at most
/// <see cref="XzDecompressionOptions.MaxDictionarySize"/>: a window of the dictionary and half as
/// much again (2 MiB at least), or of the block's declared size when smaller, plus a chunk of
/// compressed input, 64 KiB, and 200 KiB for the filters.
/// </para>
/// <para>
/// Each LZMA2 chunk is decoded whole into the window: read in place when the source holds it, or
/// gathered from its pieces. The content then goes out from the window, through the filters if the
/// block has any.
/// </para>
/// <para>
/// With a <see cref="XzDecompressionOptions.MaxDegreeOfParallelism"/> above 1, a block whose header
/// declares both its sizes (<c>xz -T</c>'s) is gathered whole and decoded on the thread pool while the
/// next ones arrive, its content then given out in its order; a block without sizes is decoded here,
/// once the blocks before it are out. A call may return <see cref="OperationStatus.NeedMoreData"/>
/// while blocks are still decoding: their content comes out in the next calls, and the end of a stream
/// waits for them. A block no thread of the pool has begun when the decoder can go no further without it
/// is decoded by the calling thread: a pool whose threads are all taken delays a call, and never holds
/// it. The verdict on invalid data is the one a decoder on one thread gives, a block that
/// fails being decoded again here; the content before it is all given out, but at an end of input that
/// cuts the stream short.
/// </para>
/// <para>
/// A call that throws, out of memory, loses the content it had decoded: the next calls throw
/// <see cref="InvalidOperationException"/> until <see cref="Reset"/>, rather than go on past it to an end
/// that nothing would tell from the content's.
/// </para>
/// <para>
/// A decoder serves one stream at a time, and is not thread-safe. Once warm, it allocates nothing (on
/// several threads, but for its blocks' own objects; their buffers come from <see cref="ArrayPool{T}.Shared"/>).
/// </para>
/// </remarks>
public sealed unsafe class XzDecoder : IPooledCodec
{
    /// <summary>The most an LZMA2 chunk decodes to: 2 MiB.</summary>
    private const int ChunkContentMax = 1 << 21;

    /// <summary>The most an LZMA chunk reads: 64 KiB, and the byte after it liblzma lets it read.</summary>
    private const int ChunkInputMax = (1 << 16) + 1;

    private enum Stage
    {
        StreamHeader,
        BlockStart,
        BlockHeader,
        BlockData,
        BlockPadding,
        Check,
        Index,
        Footer,
        StreamPadding,

        /// <summary>Raw LZMA2: its end reached; what follows is left untaken.</summary>
        RawEnd,
        Failed,

        /// <summary>A call threw: the stream cannot go on, short of the content it lost.</summary>
        Broken,

        /// <summary>On several threads: a block with both sizes, its bytes gathered whole for a worker.</summary>
        ParallelGather,

        /// <summary>On several threads: the blocks in flight handed out, before what follows them (<see cref="_afterDrain"/>).</summary>
        Drain,
    }

    /// <summary>What follows the blocks in flight, once they are out.</summary>
    private enum AfterDrain
    {
        /// <summary>A block without sizes, its header read, decoded on the calling thread.</summary>
        SerialBlock,

        /// <summary>The index.</summary>
        Index,

        /// <summary>The refusal the calling thread found past them (<see cref="_deferred"/>).</summary>
        Refuse,
    }

    /// <summary>What handing out the blocks in flight came to.</summary>
    private enum Served
    {
        Out,
        DestinationFull,
        Refused,
    }

    /// <summary>How long handing out the blocks in flight waits for them.</summary>
    private enum Wait
    {
        /// <summary>Not at all: the blocks done, up to the first still decoding.</summary>
        None,

        /// <summary>For the oldest block, then as <see cref="None"/>.</summary>
        Oldest,

        /// <summary>For every block in flight.</summary>
        All,
    }

    private enum Lzma2Stage
    {
        Control,
        Header,
        Stored,
        Lzma,
        End,
    }

    private readonly Lzma2Decoder _lzma2 = new();
    private readonly IndexHash _index = new();
    private readonly IndexDecoder _indexDecoder;
    private readonly XzCheckState _checkState = new();
    private readonly FilterPipeline _filters = new();
    private readonly long _maxDictionarySize;
    private readonly bool _ignoreChecks;
    private readonly bool _rejectUnsupportedChecks;

    /// <summary>A header, a check or a chunk header, gathered as its bytes arrive.</summary>
    private readonly byte[] _gather = new byte[1024];
    private int _gathered;
    private int _need;

    /// <summary>An LZMA chunk's input, gathered when the source does not hold it whole.</summary>
    private byte[] _chunk = [];
    private int _chunkGathered;

    private Stage _stage;
    private bool _first = true;
    private int _check;
    private BlockHeader _block;
    private bool _hasFilters;
    private bool _filtersEnded;
    private int _padding;

    /// <summary>The block's data read so far, its LZMA2 data alone.</summary>
    private ulong _blockConsumed;

    /// <summary>The block's content decoded so far.</summary>
    private ulong _blockProduced;

    /// <summary>
    /// Whether LZMA2 stopped at the block's declared uncompressed size with more to decode: any input
    /// after that refuses the block, as liblzma's block decoder refuses it.
    /// </summary>
    private bool _outputStopped;

    private Lzma2Stage _lzma2Stage;
    private uint _control;
    private Lzma2Decoder.Chunk _chunkKind;
    private int _storedLeft;
    private int _contentSize;
    private int _compressedSize;

    /// <summary>The block's data read before the LZMA chunk being decoded: what liblzma counts its reads from.</summary>
    private ulong _chunkStart;

    /// <summary>What the LZMA chunk may read: its compressed size, and a byte more within the block.</summary>
    private int _chunkInput;

    /// <summary>
    /// Whether the LZMA chunk, decoded without the byte after it, which had not come, read to its end
    /// and wanted more: the byte after it, when it comes, refuses the block, as liblzma refuses it.
    /// </summary>
    private bool _chunkOverran;

    /// <summary>The window: the block's content since its last dictionary reset, up to the dictionary's size behind the last chunk.</summary>
    private byte[] _window = [];

    /// <summary>How far the window may grow for the block.</summary>
    private long _windowLimit;

    /// <summary>Where the next chunk goes.</summary>
    private int _pos;

    /// <summary>How much of the window has gone out.</summary>
    private int _flushed;

    /// <summary>The content since the last dictionary reset.</summary>
    private long _sinceReset;

    private nint _dictionarySize;

    /// <summary>The most blocks decoding at once on the thread pool; 1 for the calling thread alone.</summary>
    private readonly int _degree;

    /// <summary>On several threads: what the blocks in flight may hold together.</summary>
    private readonly long _maxParallelMemory;

    /// <summary>On several threads: the blocks left to the workers, oldest first.</summary>
    private readonly Queue<BlockJob> _jobs = new();

    /// <summary>On several threads: the slots of the blocks decoding, the degree of them.</summary>
    private readonly WorkerSlots? _slots;

    /// <summary>
    /// On several threads: what the buffers of the blocks in flight hold, the one gathering included,
    /// as the pool handed them out.
    /// </summary>
    private long _inFlight;

    /// <summary>On several threads: the block whose bytes are being gathered.</summary>
    private BlockJob? _gathering;

    /// <summary>On several threads: the block whose content is going out, and how much of it has.</summary>
    private BlockJob? _handing;
    private int _handed;

    /// <summary>
    /// On several threads: a block a worker refused, decoded again on the calling thread by
    /// <see cref="_replayDecoder"/>, for the content and the verdict the calling thread alone gives. That
    /// decoder, whose window may be as large as this one's, is let go of with the stream: files a worker
    /// refuses blocks of are few.
    /// </summary>
    private BlockJob? _replay;
    private int _replayPos;
    private XzDecoder? _replayDecoder;

    private AfterDrain _afterDrain;
    private XzError _deferred;

    /// <summary>On several threads: the decompressors the workers decode with, kept from block to block.</summary>
    private readonly Stack<XzDecompressor> _workers = new();

    /// <summary>
    /// Whether the blocks left to workers are decoded on the calling thread as they are left, in order:
    /// for the fuzzing, whose coverage threads would blur. Everything else goes as on several threads.
    /// </summary>
    internal bool InlineJobs { get; set; }

    /// <summary>For the tests: what each block's decoding runs first, on whichever thread does it.</summary>
    internal Action? BlockFault { get; set; }

    /// <summary>
    /// For the tests: the decompressors of the workers, idle. One is made only when every other is
    /// busy: with no block decoding, the most blocks that decoded at once.
    /// </summary>
    internal int IdleWorkerCount
    {
        get
        {
            lock (_workers)
            {
                return _workers.Count;
            }
        }
    }

    /// <summary>For the tests: the most the buffers of the blocks in flight held at once.</summary>
    internal long MostInFlight { get; private set; }

    /// <summary>
    /// For the tests: where the last block whose header the decoder reached starts in the input since
    /// <see cref="Reset"/>, and the check of its stream, to hand liblzma's block decoder that block.
    /// </summary>
    internal long LastBlockStart { get; private set; }

    /// <inheritdoc cref="LastBlockStart"/>
    internal int LastBlockCheck { get; private set; }

    /// <summary>The input the calls took since <see cref="Reset"/>.</summary>
    private long _taken;

    /// <summary>Whether blocks are in flight, or going out.</summary>
    private bool HasJobs => _jobs.Count > 0 || _handing is not null || _replay is not null || _gathering is not null;

    /// <summary>Creates a decoder for dictionaries of up to <see cref="XzDecompressionOptions.DefaultMaxDictionarySize"/>.</summary>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public XzDecoder()
        : this(null)
    {
    }

    /// <summary>Creates a decoder with <paramref name="options"/>, which are read once, here.</summary>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public XzDecoder(XzDecompressionOptions? options)
    {
        Platform.Require();
        _indexDecoder = new IndexDecoder(_index);
        _maxDictionarySize = options?.MaxDictionarySize ?? XzDecompressionOptions.DefaultMaxDictionarySize;
        _ignoreChecks = options?.IgnoreChecks ?? false;
        _rejectUnsupportedChecks = options?.RejectUnsupportedChecks ?? false;
        _degree = options?.Degree ?? 1;
        _maxParallelMemory = options?.MaxParallelMemory ?? XzDecompressionOptions.DefaultMaxParallelMemory;
        _slots = _degree > 1 ? new WorkerSlots(_degree) : null;
    }

    /// <summary>
    /// A decoder of raw LZMA2 with a dictionary of <paramref name="dictionarySize"/>, as
    /// <c>lzma_raw_decoder</c>: an LZMA2 block's data alone, without sizes or check, the input after its
    /// end left untaken.
    /// </summary>
    internal XzDecoder(uint dictionarySize, XzDecompressionOptions? options)
        : this(options)
    {
        _rawDictionary = dictionarySize;
        Reset();
    }

    /// <summary>Raw LZMA2: the dictionary its properties declare; null for <c>.xz</c> streams.</summary>
    private readonly uint? _rawDictionary;

    /// <summary>
    /// Why the decoder refused its stream, after <see cref="OperationStatus.InvalidData"/>: the check
    /// that failed. <see cref="XzError.None"/> otherwise.
    /// </summary>
    public XzError LastError { get; private set; }

    /// <summary>The memory the decoder holds on to, its window and buffers, roughly.</summary>
    internal long RetainedBytes => (long)_window.Length + _chunk.Length + (_replayDecoder?.RetainedBytes ?? 0);

    long IPooledCodec.RetainedBytes => RetainedBytes;

    /// <summary>Between streams, lets go of the window when it holds more than <paramref name="limit"/>: it grows again with the next stream.</summary>
    void IPooledCodec.Trim(long limit)
    {
        if (_window.Length > limit)
        {
            _window = [];
        }

        ((IPooledCodec?)_replayDecoder)?.Trim(limit);
    }

    /// <summary>
    /// Decodes as much of <paramref name="source"/> as it can into <paramref name="destination"/>, up to
    /// the end of the stream it is in.
    /// </summary>
    /// <param name="source">The stream's next bytes; those taken need not be passed again.</param>
    /// <param name="destination">Where the content goes, from its start.</param>
    /// <param name="bytesConsumed">The bytes of <paramref name="source"/> taken.</param>
    /// <param name="bytesWritten">The bytes of content written to <paramref name="destination"/>.</param>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> when a stream ends and all its content has been written, and
    /// again after the zeros of stream padding, as long as they are a multiple of four: the source can
    /// end there. The next call goes on with the padding or the next stream.
    /// <see cref="OperationStatus.NeedMoreData"/> when the source has been taken whole inside a stream,
    /// whose content so far has been written. <see cref="OperationStatus.DestinationTooSmall"/> when the
    /// destination is full, with more content to come. <see cref="OperationStatus.InvalidData"/> when
    /// the stream is not valid <c>.xz</c> (see <see cref="LastError"/>): from then on, until
    /// <see cref="Reset"/>, the decoder refuses every call.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// An earlier call threw, which lost the content it had decoded: <see cref="Reset"/> begins another stream.
    /// </exception>
    public OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten)
    {
        ThrowIfBroken();
        int inPos = 0;
        int outPos = 0;
        OperationStatus status;
        try
        {
            status = Run(source, ref inPos, destination, ref outPos);
        }
        catch
        {
            Break();
            throw;
        }

        _taken += inPos;
        bytesConsumed = inPos;
        bytesWritten = outPos;
        return status;
    }

    /// <summary>
    /// After an exception: what the call had decoded, and counted as given out, never reached the caller. A
    /// decoder that went on would leave it out without a word, so this one refuses to until a reset.
    /// </summary>
    private void Break()
    {
        _stage = Stage.Broken;
        ReleaseHashes();
        AbandonJobs();
    }

    private void ThrowIfBroken()
    {
        if (_stage == Stage.Broken)
        {
            throw new InvalidOperationException("A call threw while decompressing: some of the content is lost, and the decoder goes no further until a reset.");
        }
    }

    /// <summary>
    /// Forgets the stream in progress and any refusal: the next call starts a new stream, whose first
    /// bytes must be a stream header. The buffers are kept. The one way on for a decoder a call threw from.
    /// </summary>
    public void Reset()
    {
        AbandonJobs();
        _stage = Stage.StreamHeader;
        _first = true;
        _gathered = 0;
        _taken = 0;
        LastError = XzError.None;
        if (_rawDictionary is uint dictionarySize)
        {
            // A block of LZMA2 alone, without sizes or check.
            _check = 0;
            _block = default;
            _block.FilterCount = 1;
            _block.Ids[0] = FilterId.Lzma2;
            _block.Values[0] = dictionarySize;
            _block.CompressedSize = ulong.MaxValue;
            _block.UncompressedSize = ulong.MaxValue;
            if (Lzma2Decoder.RoundDictionarySize(dictionarySize) > _maxDictionarySize)
            {
                Fail(XzError.DictionaryTooLarge);
                return;
            }

            StartBlock();
            _stage = Stage.BlockData;
        }
    }

    /// <summary>
    /// What the end of the input means where the decoder stands, as liblzma's <c>LZMA_FINISH</c> finds:
    /// <see cref="XzError.None"/> between streams after a multiple of four zeros of padding, otherwise
    /// why the input cannot end here: cut short, the padding, or an LZMA chunk that its first bytes
    /// already show corrupt.
    /// </summary>
    /// <remarks>
    /// Any verdict but <see cref="XzError.None"/> is final, as a refusal of <see cref="Decompress"/> is:
    /// the decoder refuses every call after it with that verdict, until <see cref="Reset"/>, and this
    /// gives it again. Finding it may decode the chunk the input cut, which moves the decoder on past
    /// the room its header set aside: called again from there, it would decode the chunk a second time,
    /// further on, out of its window.
    /// </remarks>
    internal XzError EndOfInput()
    {
        ThrowIfBroken();
        if (_stage == Stage.Failed)
        {
            return LastError;
        }

        XzError error;
        try
        {
            error = EndOfInputVerdict();
        }
        catch
        {
            Break();
            throw;
        }

        if (error != XzError.None)
        {
            AbandonJobs();
            Fail(error);
        }

        return error;
    }

    /// <summary>The verdict of <see cref="EndOfInput"/>, the decoder not yet failed.</summary>
    private XzError EndOfInputVerdict()
    {
        if (HasJobs || _stage == Stage.Drain)
        {
            // On several threads: the verdict the calling thread alone gives at this end, the first block
            // in flight that fails (decoded again here), then the one being gathered. The content of the
            // blocks before them has nowhere to go: it is left.
            XzError error = EndOfInputInFlight();
            if (error != XzError.None)
            {
                return error;
            }
        }

        switch (_stage)
        {
            case Stage.RawEnd:
                return XzError.None;
            case Stage.StreamPadding:
                return (_padding & 3) == 0 ? XzError.None : XzError.StreamPadding;
            case Stage.BlockData when _lzma2Stage == Lzma2Stage.Lzma && _chunkGathered > 0 && !_outputStopped:
            {
                // liblzma decodes what it has of the chunk: corrupt there, it says so before it finds the input cut.
                LzmaStatus status = DecodeLzmaChunk(_chunk.AsSpan(0, _chunkGathered), out nint consumed, out _);
                if (status == LzmaStatus.Corrupt || consumed > _compressedSize || (status == LzmaStatus.Done && consumed != _compressedSize))
                {
                    return XzError.CorruptData;
                }

                // Out of room at the block's declared size, with bytes of the chunk not read: input still there.
                return status == LzmaStatus.OutputFull && consumed < _chunkGathered ? XzError.BlockSizeMismatch : XzError.Truncated;
            }

            default:
                return XzError.Truncated;
        }
    }

    private OperationStatus Fail(XzError error)
    {
        _stage = Stage.Failed;
        LastError = error;
        ReleaseHashes();
        return OperationStatus.InvalidData;
    }

    /// <summary>
    /// The SHA-256 states of the check and the index, native handles, let go of at a refusal. A decoder
    /// that goes on keeps them from stream to stream, as it keeps its window, so that a warm one allocates
    /// nothing; a decoder no longer used lets them go through their finalizer, as an IncrementalHash
    /// never disposed of does.
    /// </summary>
    private void ReleaseHashes()
    {
        _checkState.Release();
        _index.Release();
    }

    /// <summary>For the tests: whether a SHA-256 state, a native handle, is held.</summary>
    internal bool HoldsNativeState => _checkState.HoldsNativeState || _index.HoldsNativeState;

    /// <summary>Gathers the first <paramref name="count"/> bytes of something into <see cref="_gather"/>; whether they are all there.</summary>
    private bool Gather(ReadOnlySpan<byte> source, ref int inPos, int count)
    {
        int take = Math.Min(count - _gathered, source.Length - inPos);
        source.Slice(inPos, take).CopyTo(_gather.AsSpan(_gathered));
        inPos += take;
        _gathered += take;
        return _gathered == count;
    }

    private OperationStatus Run(ReadOnlySpan<byte> source, ref int inPos, Span<byte> destination, ref int outPos)
    {
        while (true)
        {
            if (HasJobs && _stage != Stage.Failed)
            {
                // On several threads: the blocks done go out first, oldest first.
                Served served = Serve(destination, ref outPos, Wait.None);
                if (served != Served.Out)
                {
                    return served == Served.DestinationFull ? OperationStatus.DestinationTooSmall : OperationStatus.InvalidData;
                }
            }

            XzError error;
            switch (_stage)
            {
                case Stage.Failed:
                    return OperationStatus.InvalidData;

                case Stage.ParallelGather:
                {
                    BlockJob job = _gathering!;
                    if (job.Bytes.Length == 0)
                    {
                        if (_jobs.Count > 0 && (_jobs.Count >= 2 * _degree || _inFlight + job.Needs > _maxParallelMemory))
                        {
                            // As many blocks in flight as allowed, or as fit: the oldest out first, waited for.
                            Served served = Serve(destination, ref outPos, Wait.Oldest);
                            if (served != Served.Out)
                            {
                                return served == Served.DestinationFull ? OperationStatus.DestinationTooSmall : OperationStatus.InvalidData;
                            }

                            break;
                        }

                        RentBuffers(job);
                    }

                    int take = Math.Min(job.Length - job.Gathered, source.Length - inPos);
                    source.Slice(inPos, take).CopyTo(job.Bytes.AsSpan(job.Gathered));
                    inPos += take;
                    job.Gathered += take;
                    if (job.Gathered < job.Length)
                    {
                        return OperationStatus.NeedMoreData;
                    }

                    // In the queue before it starts, for AbandonJobs to find it there whatever throws.
                    _jobs.Enqueue(job);
                    _gathering = null;
                    if (InlineJobs)
                    {
                        _slots!.RunHere(job);
                        job.ThrowIfFailed();
                    }
                    else
                    {
                        _slots!.Start(job);
                    }

                    _index.AppendBlock((ulong)job.HeaderSize + job.Header.CompressedSize + (ulong)XzFormat.CheckSizes[job.Check], job.Header.UncompressedSize);
                    _stage = Stage.BlockStart;
                    break;
                }

                case Stage.Drain:
                {
                    Served served = Serve(destination, ref outPos, Wait.All);
                    if (served != Served.Out)
                    {
                        return served == Served.DestinationFull ? OperationStatus.DestinationTooSmall : OperationStatus.InvalidData;
                    }

                    if (_afterDrain == AfterDrain.Refuse)
                    {
                        return Fail(_deferred);
                    }

                    if (_afterDrain == AfterDrain.SerialBlock)
                    {
                        StartBlock();
                        _stage = Stage.BlockData;
                    }
                    else
                    {
                        _stage = Stage.BlockStart;
                    }

                    break;
                }

                case Stage.RawEnd:
                    return OperationStatus.Done;

                case Stage.StreamHeader:
                    if (!Gather(source, ref inPos, XzFormat.StreamHeaderSize))
                    {
                        return OperationStatus.NeedMoreData;
                    }

                    error = XzHeaders.ReadStreamHeader(_gather.AsSpan(0, XzFormat.StreamHeaderSize), _first, _rejectUnsupportedChecks, out _check);
                    if (error != XzError.None)
                    {
                        return Fail(error);
                    }

                    _first = false;
                    _index.Reset();
                    _stage = Stage.BlockStart;
                    break;

                case Stage.BlockStart:
                    if (inPos == source.Length)
                    {
                        return OperationStatus.NeedMoreData;
                    }

                    if (source[inPos] == 0)
                    {
                        if (HasJobs)
                        {
                            // The index after the blocks in flight, whose content comes first.
                            _afterDrain = AfterDrain.Index;
                            _stage = Stage.Drain;
                            break;
                        }

                        inPos++;
                        _indexDecoder.Start();
                        _stage = Stage.Index;
                        break;
                    }

                    _need = (source[inPos] + 1) * 4;
                    _gathered = 0;
                    LastBlockStart = _taken + inPos;
                    LastBlockCheck = _check;
                    _stage = Stage.BlockHeader;
                    break;

                case Stage.BlockHeader:
                    if (!Gather(source, ref inPos, _need))
                    {
                        return OperationStatus.NeedMoreData;
                    }

                    error = XzHeaders.ReadBlockHeader(_gather.AsSpan(0, _need), _check, out _block);
                    if (error == XzError.None && Lzma2Decoder.RoundDictionarySize(_block.DictionarySize) > _maxDictionarySize)
                    {
                        error = XzError.DictionaryTooLarge;
                    }

                    if (error != XzError.None)
                    {
                        if (HasJobs)
                        {
                            // Past the blocks in flight: refused once they are out, as on one thread.
                            _deferred = error;
                            _afterDrain = AfterDrain.Refuse;
                            _stage = Stage.Drain;
                            break;
                        }

                        return Fail(error);
                    }

                    if (_degree > 1 && TryStartJob())
                    {
                        _stage = Stage.ParallelGather;
                        break;
                    }

                    if (HasJobs)
                    {
                        // A block decoded here, its content after theirs.
                        _afterDrain = AfterDrain.SerialBlock;
                        _stage = Stage.Drain;
                        break;
                    }

                    StartBlock();
                    _stage = Stage.BlockData;
                    break;

                case Stage.BlockData:
                {
                    OperationStatus? status = RunBlockData(source, ref inPos, destination, ref outPos);
                    if (status is { } stop)
                    {
                        return stop;
                    }

                    break;
                }

                case Stage.BlockPadding:
                    for (; _padding > 0; _padding--)
                    {
                        if (inPos == source.Length)
                        {
                            return OperationStatus.NeedMoreData;
                        }

                        if (source[inPos++] != 0)
                        {
                            return Fail(XzError.BlockPadding);
                        }
                    }

                    _need = XzFormat.CheckSizes[_check];
                    _gathered = 0;
                    _stage = Stage.Check;
                    break;

                case Stage.Check:
                    if (!Gather(source, ref inPos, _need))
                    {
                        return OperationStatus.NeedMoreData;
                    }

                    if (_need > 0 && !_ignoreChecks && !_checkState.Matches(_gather.AsSpan(0, _need)))
                    {
                        return Fail(XzError.CheckMismatch);
                    }

                    _index.AppendBlock((ulong)_block.Size + _blockConsumed + (ulong)_need, _blockProduced);
                    _stage = Stage.BlockStart;
                    break;

                case Stage.Index:
                    error = _indexDecoder.Decode(source, ref inPos);
                    if (error != XzError.None)
                    {
                        return Fail(error);
                    }

                    if (!_indexDecoder.IsDone)
                    {
                        return OperationStatus.NeedMoreData;
                    }

                    _gathered = 0;
                    _stage = Stage.Footer;
                    break;

                case Stage.Footer:
                    if (!Gather(source, ref inPos, XzFormat.StreamHeaderSize))
                    {
                        return OperationStatus.NeedMoreData;
                    }

                    error = XzHeaders.ReadStreamFooter(
                        _gather.AsSpan(0, XzFormat.StreamHeaderSize), XzFormat.IndexSize(_index.Blocks.Count, _index.Blocks.ListSize), _check);
                    if (error != XzError.None)
                    {
                        return Fail(error);
                    }

                    _padding = 0;
                    _stage = Stage.StreamPadding;
                    return OperationStatus.Done;

                default:
                    // Stream padding: zeros, a multiple of four of them, then the next stream.
                    while (inPos < source.Length && source[inPos] == 0)
                    {
                        inPos++;
                        _padding++;
                    }

                    if (inPos == source.Length)
                    {
                        return (_padding & 3) == 0 ? OperationStatus.Done : OperationStatus.NeedMoreData;
                    }

                    if ((_padding & 3) != 0)
                    {
                        inPos++;
                        return Fail(XzError.StreamPadding);
                    }

                    _gathered = 0;
                    _stage = Stage.StreamHeader;
                    break;
            }
        }
    }

    private void StartBlock()
    {
        _blockConsumed = 0;
        _blockProduced = 0;
        _outputStopped = false;
        _chunkOverran = false;
        _lzma2.Reset();
        _lzma2Stage = Lzma2Stage.Control;
        _dictionarySize = Lzma2Decoder.RoundDictionarySize(_block.DictionarySize);

        // The dictionary and half as much again, 2 MiB at least, for a chunk to decode after it; or
        // the block's declared size, which the content cannot pass.
        long limit = (long)_dictionarySize + Math.Max((long)_dictionarySize / 2, ChunkContentMax);
        _windowLimit = _block.UncompressedSize < (ulong)limit ? (long)_block.UncompressedSize : limit;
        _pos = 0;
        _flushed = 0;
        _sinceReset = 0;
        _hasFilters = _block.FilterCount > 1;
        _filtersEnded = false;
        if (_hasFilters)
        {
            _filters.Start(in _block);
        }

        _checkState.Reset(_check);
    }

    /// <summary>
    /// On several threads, the block whose header was just read: when it declares both its sizes and
    /// its buffers fit in <see cref="_maxParallelMemory"/> alone, a block for a worker, its buffers
    /// rented once the blocks in flight leave room for them.
    /// </summary>
    private bool TryStartJob()
    {
        if (_block.CompressedSize == ulong.MaxValue || _block.UncompressedSize == ulong.MaxValue)
        {
            return false;
        }

        int checkSize = XzFormat.CheckSizes[_check];
        ulong length = (ulong)_need + ((_block.CompressedSize + 3) & ~3UL) + (ulong)checkSize;
        if (_block.CompressedSize > (ulong)Array.MaxLength || _block.UncompressedSize > (ulong)Array.MaxLength || length > (ulong)Array.MaxLength)
        {
            return false;
        }

        long needs = PooledLength((int)length) + PooledLength(Math.Max((int)_block.UncompressedSize, 1));
        if (needs > _maxParallelMemory)
        {
            return false;
        }

        _gathering = new BlockJob(_slots!, this)
        {
            Header = _block,
            HeaderSize = _need,
            Check = _check,
            Length = (int)length,
            ContentLength = (int)_block.UncompressedSize,
            Needs = needs,
        };
        return true;
    }

    /// <summary>
    /// The most <see cref="ArrayPool{T}.Shared"/> hands out for <paramref name="length"/> bytes: the
    /// power of two at or above it, the length itself past its largest arrays.
    /// </summary>
    private static long PooledLength(int length) => BitOperations.RoundUpToPowerOf2((uint)Math.Max(length, 16));

    /// <summary>The buffers of the block being gathered, counted as the pool hands them out, its header in them.</summary>
    private void RentBuffers(BlockJob job)
    {
        job.Bytes = ArrayPool<byte>.Shared.Rent(job.Length);
        job.Content = ArrayPool<byte>.Shared.Rent(Math.Max(job.ContentLength, 1));
        job.Memory = (long)job.Bytes.Length + job.Content.Length;
        _inFlight += job.Memory;
        MostInFlight = Math.Max(MostInFlight, _inFlight);
        _gather.AsSpan(0, job.HeaderSize).CopyTo(job.Bytes);
        job.Gathered = job.HeaderSize;
    }

    /// <summary>
    /// On several threads: the blocks done go out into the destination, oldest first, waited for as
    /// <paramref name="wait"/> says. A block a worker refused is decoded again here, its content out as
    /// far as it goes and its verdict the decoder's.
    /// </summary>
    private Served Serve(Span<byte> destination, ref int outPos, Wait wait)
    {
        while (true)
        {
            if (_replay is { } replay)
            {
                XzDecoder decoder = _replayDecoder!;
                OperationStatus status = decoder.Decompress(replay.Bytes.AsSpan(_replayPos, replay.Length - _replayPos), destination[outPos..], out int consumed, out int written);
                _replayPos += consumed;
                outPos += written;
                if (status == OperationStatus.DestinationTooSmall)
                {
                    return Served.DestinationFull;
                }

                // Its bytes are the ones the block's own decoding reads: all of them taken, it is whole.
                XzError error = status == OperationStatus.InvalidData ? decoder.LastError
                    : decoder.BetweenBlocks ? XzError.None
                    : decoder.EndOfInput();
                _replay = null;
                ReturnJob(replay);
                if (error != XzError.None)
                {
                    AbandonJobs();
                    Fail(error);
                    return Served.Refused;
                }

                continue;
            }

            if (_handing is { } handing)
            {
                int count = Math.Min(handing.ContentLength - _handed, destination.Length - outPos);
                handing.Content.AsSpan(_handed, count).CopyTo(destination[outPos..]);
                _handed += count;
                outPos += count;
                if (_handed < handing.ContentLength)
                {
                    return Served.DestinationFull;
                }

                _handing = null;
                ReturnJob(handing);
            }

            if (_jobs.Count == 0)
            {
                return Served.Out;
            }

            BlockJob head = _jobs.Peek();
            if (wait == Wait.None && !head.IsDone)
            {
                return Served.Out;
            }

            if (wait == Wait.Oldest)
            {
                wait = Wait.None;
            }

            XzError result = ResultOf(head);
            _jobs.Dequeue();
            if (result == XzError.None)
            {
                _handing = head;
                _handed = 0;
                continue;
            }

            (_replayDecoder ??= new XzDecoder(new XzDecompressionOptions
            {
                MaxDictionarySize = _maxDictionarySize,
                IgnoreChecks = _ignoreChecks,
                RejectUnsupportedChecks = _rejectUnsupportedChecks,
            })).BeginBlock(head.Header, head.Check);
            _replay = head;
            _replayPos = head.HeaderSize;
        }
    }

    /// <summary>
    /// On several threads, at the end of the input: the verdict of the first block in flight that
    /// fails, decoded again here, then of the block being gathered; <see cref="XzError.None"/> when
    /// neither fails, where the stage gives the verdict.
    /// </summary>
    private XzError EndOfInputInFlight()
    {
        if (_replay is { } replay)
        {
            // Its decoder is part way through it: on to its end, its content left.
            XzError error = Verdict(_replayDecoder!, replay.Bytes.AsSpan(_replayPos, replay.Length - _replayPos), replay.ContentLength, whole: true);
            if (error != XzError.None)
            {
                return error;
            }
        }

        foreach (BlockJob job in _jobs)
        {
            if (ResultOf(job) != XzError.None)
            {
                XzError error = VerdictOf(job, job.Length, whole: true);
                if (error != XzError.None)
                {
                    return error;
                }
            }
        }

        if (_stage == Stage.ParallelGather)
        {
            // Cut inside the block being gathered: what the calling thread alone makes of its bytes so far.
            return VerdictOf(_gathering!, _gathering!.Gathered, whole: false);
        }

        // Past the blocks in flight: a refusal found there, or the input cut before the next block or the index.
        return _stage != Stage.Drain ? XzError.None
            : _afterDrain == AfterDrain.Refuse ? _deferred
            : XzError.Truncated;
    }

    /// <summary>
    /// What a worker made of <paramref name="job"/>, waited for, or the calling thread when no worker has
    /// begun it. The job stays in the queue until it is done: an interruption of the wait, the calling
    /// thread's affair, comes out and leaves it there, for <see cref="AbandonJobs"/> to give its buffers
    /// back once its worker is through with them.
    /// </summary>
    private static XzError ResultOf(BlockJob job)
    {
        job.Finish();
        if (job.Failure is { } thrown)
        {
            // Not a verdict, which a worker returns: out of memory on its thread, or a bug. Decoded
            // again here, alone, the block gives its content and its verdict all the same; a bug
            // does not hide from the tests, which run checked builds too.
            WorkerThrew(thrown);
            return XzError.CorruptData;
        }

        return job.Verdict;
    }

    /// <summary>A worker's exception: out of memory, the one a worker may meet; any other, a bug of the library.</summary>
    [Conditional("DEBUG")]
    private static void WorkerThrew(Exception e) => Debug.Assert(e is OutOfMemoryException, $"A worker threw: {e}");

    /// <summary>
    /// The verdict of <paramref name="job"/>'s first <paramref name="end"/> bytes, decoded on the calling
    /// thread alone: its header alone while it waits for its buffers.
    /// </summary>
    private XzError VerdictOf(BlockJob job, int end, bool whole)
    {
        XzDecoder decoder = _replayDecoder ??= new XzDecoder(new XzDecompressionOptions
        {
            MaxDictionarySize = _maxDictionarySize,
            IgnoreChecks = _ignoreChecks,
            RejectUnsupportedChecks = _rejectUnsupportedChecks,
        });
        decoder.BeginBlock(job.Header, job.Check);
        ReadOnlySpan<byte> data = job.Bytes.Length == 0 ? [] : job.Bytes.AsSpan(job.HeaderSize, end - job.HeaderSize);
        return Verdict(decoder, data, job.ContentLength, whole);
    }

    /// <summary><paramref name="input"/> through <paramref name="decoder"/>, its content left: its verdict, whole or at the end of the input.</summary>
    private static XzError Verdict(XzDecoder decoder, ReadOnlySpan<byte> input, int contentLength, bool whole)
    {
        byte[] scratch = ArrayPool<byte>.Shared.Rent(Math.Max(Math.Min(contentLength, 1 << 20), 1));
        try
        {
            int pos = 0;
            while (true)
            {
                OperationStatus status = decoder.Decompress(input[pos..], scratch, out int consumed, out _);
                pos += consumed;
                if (status == OperationStatus.InvalidData)
                {
                    return decoder.LastError;
                }

                if (status != OperationStatus.DestinationTooSmall)
                {
                    return whole && decoder.BetweenBlocks ? XzError.None : decoder.EndOfInput();
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    /// <summary>
    /// Starts this decoder inside a block whose header is read, in a stream of <paramref name="check"/>:
    /// for the blocks a decoder on several threads decodes again on its calling thread.
    /// </summary>
    private void BeginBlock(in BlockHeader block, int check)
    {
        Reset();
        _first = false;
        _check = check;
        _index.Reset();
        _block = block;
        StartBlock();
        _stage = Stage.BlockData;
    }

    /// <summary>Whether the decoder stands between two blocks: a block begun by <see cref="BeginBlock"/> is done.</summary>
    private bool BetweenBlocks => _stage == Stage.BlockStart;

    /// <summary>
    /// The blocks in flight forgotten, their failures with them, their buffers given back: those no worker
    /// has begun dropped, the others waited for. An interruption waits for the end: the thread is
    /// interrupted again then.
    /// </summary>
    private void AbandonJobs()
    {
        bool interrupted = false;
        foreach (BlockJob job in _jobs)
        {
            job.Drop();
        }

        while (_jobs.Count > 0)
        {
            BlockJob job = _jobs.Peek();
            interrupted |= job.WaitThrough();
            _jobs.Dequeue();
            ReturnJob(job);
        }

        _slots?.Clear();

        if (_handing is not null)
        {
            ReturnJob(_handing);
        }

        if (_replay is not null)
        {
            ReturnJob(_replay);
        }

        if (_gathering is not null)
        {
            ReturnJob(_gathering);
        }

        _handing = null;
        _replay = null;
        _replayDecoder = null;
        _gathering = null;
        _inFlight = 0;
        if (interrupted)
        {
            Thread.CurrentThread.Interrupt();
        }
    }

    private void ReturnJob(BlockJob job)
    {
        if (job.Bytes.Length == 0)
        {
            // Gathered no further than its header: nothing rented.
            return;
        }

        _inFlight -= job.Memory;
        ArrayPool<byte>.Shared.Return(job.Bytes);
        if (job.Content.Length > 0)
        {
            // None when it could not be rented.
            ArrayPool<byte>.Shared.Return(job.Content);
        }
    }

    private XzDecompressor RentWorker()
    {
        lock (_workers)
        {
            if (_workers.TryPop(out XzDecompressor? worker))
            {
                return worker;
            }
        }

        return new XzDecompressor(_ignoreChecks, _rejectUnsupportedChecks);
    }

    private void ReturnWorker(XzDecompressor worker)
    {
        lock (_workers)
        {
            _workers.Push(worker);
        }
    }

    /// <summary>A block left to a worker: its bytes from its header to its check, then its content and its verdict.</summary>
    private sealed class BlockJob(WorkerSlots slots, XzDecoder owner) : BlockWork(slots)
    {
        public BlockHeader Header;
        public int HeaderSize;
        public int Check;
        public int Length;
        public int Gathered;
        public int ContentLength;

        /// <summary>What its buffers may take, at most: the room it waits for.</summary>
        public long Needs;

        /// <summary>What its buffers take, once rented.</summary>
        public long Memory;
        public byte[] Bytes = [];
        public byte[] Content = [];
        public XzError Verdict;

        protected override void Run()
        {
            XzDecompressor worker = owner.RentWorker();
            try
            {
                owner.BlockFault?.Invoke();
                Verdict = worker.DecodeLoneBlock(Bytes.AsSpan(0, Length), Content.AsSpan(0, ContentLength), Check);
            }
            finally
            {
                owner.ReturnWorker(worker);
            }
        }
    }

    /// <summary>The block's content, then its end: null once its data is done, else the status to return.</summary>
    private OperationStatus? RunBlockData(ReadOnlySpan<byte> source, ref int inPos, Span<byte> destination, ref int outPos)
    {
        while (true)
        {
            if (!HandOut(destination, ref outPos))
            {
                return OperationStatus.DestinationTooSmall;
            }

            if (_lzma2Stage == Lzma2Stage.End)
            {
                if (_rawDictionary is not null)
                {
                    _stage = Stage.RawEnd;
                    return null;
                }

                if (_hasFilters && !_filtersEnded)
                {
                    // What the branch filters held back goes out as it is.
                    _filters.Push([], final: true);
                    _filtersEnded = true;
                    continue;
                }

                if ((_block.CompressedSize != ulong.MaxValue && _blockConsumed != _block.CompressedSize)
                    || (_block.UncompressedSize != ulong.MaxValue && _blockProduced != _block.UncompressedSize))
                {
                    return Fail(XzError.BlockSizeMismatch);
                }

                _padding = (int)((4 - (_blockConsumed & 3)) & 3);
                _stage = Stage.BlockPadding;
                return null;
            }

            OperationStatus? status = StepLzma2(source, ref inPos);
            if (status is { } stop)
            {
                return stop;
            }
        }
    }

    /// <summary>Gives out the content decoded: whether all of it went, through the filters if any.</summary>
    private bool HandOut(Span<byte> destination, ref int outPos)
    {
        if (!_hasFilters)
        {
            int count = Math.Min(_pos - _flushed, destination.Length - outPos);
            ReadOnlySpan<byte> content = _window.AsSpan(_flushed, count);
            content.CopyTo(destination[outPos..]);
            _checkState.Append(content);
            _flushed += count;
            outPos += count;
            return _flushed == _pos;
        }

        while (true)
        {
            ReadOnlySpan<byte> output = _filters.Output;
            if (output.Length > 0)
            {
                int count = Math.Min(output.Length, destination.Length - outPos);
                output[..count].CopyTo(destination[outPos..]);
                _checkState.Append(output[..count]);
                _filters.Take(count);
                outPos += count;
                if (count < output.Length)
                {
                    return false;
                }

                continue;
            }

            if (_flushed == _pos)
            {
                return true;
            }

            int piece = Math.Min(_pos - _flushed, FilterPipeline.PieceSize);
            _filters.Push(_window.AsSpan(_flushed, piece), final: false);
            _flushed += piece;
        }
    }

    /// <summary>
    /// Makes room in the window for <paramref name="count"/> more bytes of content, once all of it has
    /// gone out: grows it up to its limit, then moves the dictionary to its start.
    /// </summary>
    private void EnsureRoom(int count)
    {
        if ((long)_pos + count <= _window.Length && _pos + count <= _windowLimit)
        {
            return;
        }

        int keep = (int)Math.Min(_sinceReset, _dictionarySize);
        keep = Math.Min(keep, _pos);
        int required = keep + count;
        if (_window.Length < required || (_pos + count > _window.Length && _window.Length < _windowLimit))
        {
            long size = Math.Max(required, Math.Min(_windowLimit, Math.Max((long)_window.Length * 2, 1 << 16)));
            byte[] window = GC.AllocateUninitializedArray<byte>((int)size);
            _window.AsSpan(_pos - keep, keep).CopyTo(window);
            _window = window;
        }
        else
        {
            _window.AsSpan(_pos - keep, keep).CopyTo(_window);
        }

        _pos = keep;
        _flushed = keep;
    }

    /// <summary>A step of LZMA2: a control byte, a chunk header, stored bytes or a whole LZMA chunk; null after it, else the status to return.</summary>
    private OperationStatus? StepLzma2(ReadOnlySpan<byte> source, ref int inPos)
    {
        if (_outputStopped)
        {
            // Out of room at the block's declared size, liblzma refuses the block once more input comes.
            return inPos < source.Length ? Fail(XzError.BlockSizeMismatch) : OperationStatus.NeedMoreData;
        }

        ulong compressedLeft = _block.CompressedSize == ulong.MaxValue ? ulong.MaxValue : _block.CompressedSize - _blockConsumed;
        ulong uncompressedLeft = _block.UncompressedSize == ulong.MaxValue ? ulong.MaxValue : _block.UncompressedSize - _blockProduced;
        int available = (int)Math.Min((ulong)(source.Length - inPos), compressedLeft);
        switch (_lzma2Stage)
        {
            case Lzma2Stage.Control:
            {
                if (available == 0)
                {
                    // At the block's declared compressed size, LZMA2 cannot have more.
                    return compressedLeft == 0 ? Fail(XzError.BlockSizeMismatch) : OperationStatus.NeedMoreData;
                }

                _control = source[inPos++];
                _blockConsumed++;
                _chunkKind = _lzma2.Control(_control, out bool dictionaryReset);
                if (_chunkKind == Lzma2Decoder.Chunk.End)
                {
                    _lzma2Stage = Lzma2Stage.End;
                    return null;
                }

                if (_chunkKind == Lzma2Decoder.Chunk.Corrupt)
                {
                    return Fail(XzError.CorruptData);
                }

                _need = _chunkKind switch { Lzma2Decoder.Chunk.Stored => 2, Lzma2Decoder.Chunk.Lzma => 4, _ => 5 };
                _gathered = 0;
                _lzma2Stage = Lzma2Stage.Header;
                if (dictionaryReset)
                {
                    _sinceReset = 0;

                    // liblzma stops after a dictionary reset when its output is full.
                    if (uncompressedLeft == 0)
                    {
                        return StopForOutput(compressedLeft - 1 == 0);
                    }
                }

                return null;
            }

            case Lzma2Stage.Header:
            {
                int take = Math.Min(_need - _gathered, available);
                source.Slice(inPos, take).CopyTo(_gather.AsSpan(_gathered));
                inPos += take;
                _gathered += take;
                _blockConsumed += (ulong)take;
                if (_gathered < _need)
                {
                    return compressedLeft == (ulong)take ? Fail(XzError.BlockSizeMismatch) : OperationStatus.NeedMoreData;
                }

                if (_chunkKind == Lzma2Decoder.Chunk.Stored)
                {
                    _storedLeft = Lzma2Decoder.Size16(_gather[0], _gather[1]);
                    EnsureRoom((int)Math.Min((ulong)_storedLeft, uncompressedLeft));
                    _lzma2Stage = Lzma2Stage.Stored;
                    return null;
                }

                _contentSize = Lzma2Decoder.ContentSize(_control, _gather[0], _gather[1]);
                _compressedSize = Lzma2Decoder.Size16(_gather[2], _gather[3]);
                if (_chunkKind == Lzma2Decoder.Chunk.LzmaWithProperties && !_lzma2.Properties(_gather[4]))
                {
                    return Fail(XzError.CorruptData);
                }

                EnsureRoom((int)Math.Min((ulong)_contentSize, uncompressedLeft));
                _chunkGathered = 0;
                _chunkOverran = false;
                _chunkStart = _blockConsumed;
                _chunkInput = (int)Math.Min((ulong)_compressedSize + 1, _block.CompressedSize == ulong.MaxValue ? ulong.MaxValue : _block.CompressedSize - _blockConsumed);
                _lzma2Stage = Lzma2Stage.Lzma;
                return null;
            }

            case Lzma2Stage.Stored:
            {
                // As many as both ends allow, as liblzma copies them.
                int count = (int)Math.Min(Math.Min((ulong)_storedLeft, (ulong)available), uncompressedLeft);
                source.Slice(inPos, count).CopyTo(_window.AsSpan(_pos));
                inPos += count;
                _pos += count;
                _storedLeft -= count;
                _blockConsumed += (ulong)count;
                _blockProduced += (ulong)count;
                _sinceReset += count;
                if (_storedLeft == 0)
                {
                    _lzma2Stage = Lzma2Stage.Control;
                    return null;
                }

                bool compressedDone = compressedLeft == (ulong)count;
                if (uncompressedLeft == (ulong)count)
                {
                    return StopForOutput(compressedDone);
                }

                if (compressedDone)
                {
                    return Fail(XzError.BlockSizeMismatch);
                }

                return count > 0 ? null : OperationStatus.NeedMoreData;
            }

            case Lzma2Stage.Lzma:
                return StepLzmaChunk(source, ref inPos);

            default:
                return null;
        }
    }

    /// <summary>
    /// Out of room at the block's declared uncompressed size, with more to decode: liblzma refuses the
    /// block now if its compressed size is reached too, or as soon as more input is there.
    /// </summary>
    private OperationStatus? StopForOutput(bool compressedDone)
    {
        if (compressedDone)
        {
            return Fail(XzError.BlockSizeMismatch);
        }

        _outputStopped = true;
        return null;
    }

    /// <summary>
    /// An LZMA chunk, decoded whole into the window: read in place when the source holds it and the
    /// byte after it, else gathered first. Gathered, and the source ending with it, it is decoded
    /// without the byte after it, as liblzma decodes what it has: what a writer flushed is read before
    /// it writes on.
    /// </summary>
    private OperationStatus? StepLzmaChunk(ReadOnlySpan<byte> source, ref int inPos)
    {
        if (_chunkOverran)
        {
            // liblzma reads the byte after the chunk, more than its compressed size: the data is corrupt.
            return inPos < source.Length ? Fail(XzError.CorruptData) : OperationStatus.NeedMoreData;
        }

        // The chunk's own bytes, and the byte after them when the chunk may read it.
        int bytes = Math.Min(_compressedSize, _chunkInput);
        LzmaStatus status;
        nint consumed;
        bool gathered;
        if (_chunkGathered == 0 && source.Length - inPos >= _chunkInput)
        {
            status = DecodeLzmaChunk(source.Slice(inPos, _chunkInput), out consumed, out _);
            gathered = false;
            inPos += (int)Math.Min(consumed, bytes);
        }
        else
        {
            // Gathered: the chunk's bytes taken as they come; the byte after them looked at, not taken.
            if (_chunk.Length == 0)
            {
                _chunk = GC.AllocateUninitializedArray<byte>(ChunkInputMax);
            }

            int take = Math.Min(bytes - _chunkGathered, source.Length - inPos);
            source.Slice(inPos, take).CopyTo(_chunk.AsSpan(_chunkGathered));
            inPos += take;
            _chunkGathered += take;
            _blockConsumed += (ulong)take;
            if (_chunkGathered < bytes)
            {
                return OperationStatus.NeedMoreData;
            }

            // The byte after the chunk, when the source has it; else the chunk alone.
            int input = bytes;
            if (_chunkInput > bytes && inPos < source.Length)
            {
                _chunk[bytes] = source[inPos];
                input = _chunkInput;
            }

            status = DecodeLzmaChunk(_chunk.AsSpan(0, input), out consumed, out _);
            gathered = true;
            _chunkGathered = 0;
            if (status == LzmaStatus.InputEnd && input < _chunkInput)
            {
                // It reads past its compressed size, which only the byte after it can show.
                _blockConsumed = _chunkStart + (ulong)consumed;
                _chunkOverran = true;
                return OperationStatus.NeedMoreData;
            }
        }

        if (consumed > _compressedSize || status == LzmaStatus.Corrupt)
        {
            return Fail(XzError.CorruptData);
        }

        // What liblzma counts as read: what the chunk read, whether the rest was gathered or not.
        _blockConsumed = _chunkStart + (ulong)consumed;
        switch (status)
        {
            case LzmaStatus.Done:
                if (consumed != _compressedSize)
                {
                    return Fail(XzError.CorruptData);
                }

                _lzma2Stage = Lzma2Stage.Control;
                return null;

            case LzmaStatus.InputEnd:
                // The chunk reads past the block's declared compressed size.
                return Fail(XzError.BlockSizeMismatch);

            default:
            {
                // Out of room at the block's declared uncompressed size. The bytes of the chunk it did
                // not read, gathered, are input still there in liblzma's count.
                OperationStatus? stop = StopForOutput(_blockConsumed == _block.CompressedSize);
                return stop is null && gathered && consumed < bytes ? Fail(XzError.BlockSizeMismatch) : stop;
            }
        }
    }

    /// <summary>Decodes an LZMA chunk from <paramref name="input"/> into the window, up to the block's declared size.</summary>
    private LzmaStatus DecodeLzmaChunk(ReadOnlySpan<byte> input, out nint consumed, out int produced)
    {
        ulong uncompressedLeft = _block.UncompressedSize == ulong.MaxValue ? ulong.MaxValue : _block.UncompressedSize - _blockProduced;
        int room = (int)Math.Min((ulong)_contentSize, uncompressedLeft);

        // The room the chunk's header set aside (EnsureRoom), from where the decoder stands: state an
        // earlier call left, so checked in every build, once for the whole chunk.
        Invariant.Require(room >= 0 && (long)_pos + room <= _window.Length);
        LzmaStatus status;
        fixed (byte* src = input)
        fixed (byte* window = _window)
        {
            byte* start = window + _pos;
            byte* position = start;
            Bounds.Within(start, room, window, window + _window.Length);
            status = _lzma2.DecodeChunk(
                src, src + input.Length, out consumed, _sinceReset, _dictionarySize, ref position, start + _contentSize, start + room);
            produced = (int)(position - start);
        }

        _pos += produced;
        _blockProduced += (ulong)produced;
        _sinceReset += produced;
        return status;
    }
}
