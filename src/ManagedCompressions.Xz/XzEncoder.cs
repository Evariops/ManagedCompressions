using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using ManagedCompressions.Internal;
using ManagedCompressions.Xz.Internal;

namespace ManagedCompressions.Xz;

/// <summary>
/// Compresses into <c>.xz</c> streams as the content arrives and room comes for the output: the bytes
/// liblzma 5.8.5's <c>lzma_stream_encoder</c> writes for the same calls. The streaming counterpart of
/// <see cref="XzCompressor"/>, shaped as System.IO.Compression's encoders.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Compress"/> is <c>lzma_code</c> with <c>LZMA_RUN</c>, or <c>LZMA_FINISH</c> when
/// the block is final; <see cref="Flush"/> is <c>LZMA_SYNC_FLUSH</c> and <see cref="FlushBlock"/>
/// <c>LZMA_FULL_FLUSH</c>. The blocks' headers carry no sizes, as liblzma's single-threaded encoder
/// writes them. Once a stream ends, the next call begins another.
/// </para>
/// <para>
/// With a <see cref="XzCompressionOptions.BlockSize"/>, the encoder writes instead the bytes of
/// liblzma's multithreaded encoder, <c>lzma_stream_encoder_mt</c>: blocks of that size, each with both
/// sizes in its header, which decoders can share out among threads. A block is gathered whole, then
/// compressed and handed out: the encoder holds a block's content and its output. <see cref="Flush"/>
/// ends the block then, as <see cref="FlushBlock"/>: that encoder has no <c>LZMA_SYNC_FLUSH</c>.
/// </para>
/// <para>
/// With a <see cref="XzCompressionOptions.MaxDegreeOfParallelism"/> above 1, those blocks (of
/// liblzma's size when no block size is set) compress on the thread pool, a full block leaving while
/// the next one gathers, and come out in their order: the same bytes, faster. Up to twice the degree
/// of blocks are in flight, the degree of them compressing at once, the others waiting their turn; a
/// call blocks once that many are in flight, until the oldest is done; a flush or the end of the
/// stream waits for all of them. A block no thread of the pool has begun by then is compressed by the
/// calling thread: a pool whose threads are all taken delays a call, and never holds it. Each block in
/// flight holds its content, its output and, while it compresses, a compressor of its own.
/// </para>
/// <para>
/// A call that throws while compressing, a block's compression on a worker included, leaves the
/// stream cut short: the next calls throw <see cref="InvalidOperationException"/> until
/// <see cref="Reset"/>, rather than go on to a valid stream without the content lost.
/// </para>
/// <para>
/// An encoder keeps its window, hash tables and buffers from one stream to the next: once warm, it
/// allocates nothing (on several threads, but for its blocks' own objects). It is not thread-safe.
/// </para>
/// </remarks>
public sealed class XzEncoder : IPooledCodec
{
    private enum Stage
    {
        StreamHeader,
        BlockInit,
        BlockHeader,
        BlockEncode,
        BlockEnd,
        Trailer,

        /// <summary>In blocks: the content gathered into the next block.</summary>
        Gather,

        /// <summary>In blocks: a block handed out.</summary>
        BlockOut,

        /// <summary>A call threw while compressing: the stream cannot go on, short of the content it lost.</summary>
        Failed,
    }

    private const int ActionRun = LzWindow.ActionRun;
    private const int ActionSyncFlush = LzWindow.ActionSyncFlush;
    private const int ActionFullFlush = LzWindow.ActionFullFlush;
    private const int ActionFinish = LzWindow.ActionFinish;

    private readonly Lzma2Encoder _lzma2 = new();
    private readonly FilterPipeline _filters = new();
    private readonly XzCheckState _checkState = new();
    private readonly LzmaEncoderOptions _options;
    private readonly int _check;
    private readonly XzFilter[] _filterList;
    private readonly List<BlockRecord> _records = [];

    /// <summary>In blocks (<see cref="XzCompressionOptions.BlockSize"/>): the compressor of each block; null otherwise.</summary>
    private readonly XzCompressor? _blockCompressor;
    private readonly long _blockSize;

    /// <summary>In blocks: the content of the block gathered so far, then the block once compressed.</summary>
    private byte[] _blockInput = [];
    private int _gathered;
    private byte[] _blockOutput = [];

    /// <summary>In blocks: the most blocks compressing at once, 1 for the calling thread alone.</summary>
    private readonly int _degree;

    /// <summary>On several threads: the blocks in flight, oldest first.</summary>
    private readonly Queue<BlockJob> _jobs = new();

    /// <summary>On several threads: the slots of the blocks compressing, the degree of them.</summary>
    private readonly WorkerSlots? _slots;

    /// <summary>On several threads: buffers of the blocks done, for the next ones.</summary>
    private readonly Stack<byte[]> _freeInputs = new();
    private readonly Stack<byte[]> _freeOutputs = new();

    /// <summary>On several threads: the block being handed out, its output given back once it is.</summary>
    private BlockJob? _handing;

    /// <summary>Bytes to hand out before going on: a header, padding and check, the index and footer.</summary>
    private byte[] _pending = new byte[1024];

    /// <summary>
    /// The most of <see cref="_pending"/> and of <see cref="_records"/> a stream leaves to the next: an
    /// index of a few thousand blocks. Past that, a stream's index (up to 18 bytes a block) is let go of
    /// once written.
    /// </summary>
    private const int KeptPending = 64 << 10;

    /// <inheritdoc cref="KeptPending"/>
    private const int KeptRecords = 4096;

    private int _pendingPos;
    private int _pendingLength;

    private Stage _stage;
    private int _headerSize;
    private ulong _compressedSize;
    private ulong _uncompressedSize;
    private bool _filtersEnded;

    /// <summary>The action in progress, other than <c>LZMA_RUN</c>: the calls must repeat it until it is done.</summary>
    private int _action;

    /// <summary>Creates an encoder at <paramref name="preset"/>, 0 to 9, with a CRC64 check.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="preset"/> is not 0 to 9.</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public XzEncoder(int preset = 6)
        : this(new XzCompressionOptions { Preset = preset })
    {
    }

    /// <summary>Creates an encoder with <paramref name="options"/>, which are read once, here.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">The LZMA2 options set <c>lc + lp</c> over 4, or more than three filters come before LZMA2.</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public XzEncoder(XzCompressionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Platform.Require();
        _options = options.EncoderOptions();
        _check = (int)options.Check;
        _filterList = options.FilterChain();
        _degree = options.Degree;
        if (options.BlockSize is not null || _degree > 1)
        {
            _blockCompressor = new XzCompressor(options);
            _blockSize = _blockCompressor.BlockSize;
            _blockCompressor.PrepareWorkers();
            _slots = _degree > 1 ? new WorkerSlots(_degree) : null;
        }

        Reset();
    }

    /// <summary>The settings of an encoder with no filters, block size nor threads: the key of the encoders kept for streams.</summary>
    internal readonly record struct Settings(LzmaEncoderOptions Lzma2, XzCheck Check)
    {
        public static Settings Of(int preset) => new(LzmaOptions.PresetOptions(preset), XzCheck.Crc64);

        /// <summary>The settings <paramref name="options"/> make, or null with filters, a block size or several threads.</summary>
        public static Settings? Of(XzCompressionOptions options) =>
            options.Filters.Count == 0 && options.BlockSize is null && options.Degree == 1 ? new Settings(options.EncoderOptions(), options.Check) : null;

        public XzCompressionOptions Options() => new() { Lzma2 = new LzmaOptions(Lzma2), Check = Check };
    }

    /// <summary>The settings of an encoder of the pool's.</summary>
    internal Settings PoolKey => new(_options, (XzCheck)_check);

    /// <summary>
    /// Whether <see cref="Flush"/> ends the block: liblzma refuses <c>LZMA_SYNC_FLUSH</c> with a branch
    /// filter, and its multithreaded encoder has none.
    /// </summary>
    internal bool FlushEndsBlock => _blockCompressor is not null || Array.Exists(_filterList, f => f.Id != FilterId.Delta);

    /// <summary>Whether a call threw while compressing: the stream is cut short, and its end is not to be written.</summary>
    internal bool Failed => _stage == Stage.Failed;

    /// <summary>Whether a flush or the end is in progress: it must be repeated until it is done, and refuses any other call.</summary>
    internal bool ActionInProgress => _action != ActionRun;

    /// <summary>For the tests: the length of the buffer of headers, checks and index.</summary>
    internal int PendingLength => _pending.Length;

    /// <summary>For the tests, on several threads: the compressors of the workers, idle (see <see cref="XzCompressor.IdleWorkerCount"/>).</summary>
    internal int IdleWorkerCount => _blockCompressor!.IdleWorkerCount;

    /// <summary>For the tests, on several threads: what each block's compression runs first, on whichever thread does it.</summary>
    internal Action? BlockFault { get; set; }

    /// <summary>The memory the encoder holds on to, roughly.</summary>
    internal long RetainedBytes
    {
        get
        {
            long bytes = _lzma2.RetainedBytes + _pending.Length + _blockInput.Length + _blockOutput.Length
                + (_blockCompressor is { } blocks ? blocks.RetainedBytes + blocks.IdleWorkerBytes : 0);
            foreach (byte[] buffer in _freeInputs)
            {
                bytes += buffer.Length;
            }

            foreach (byte[] buffer in _freeOutputs)
            {
                bytes += buffer.Length;
            }

            return bytes;
        }
    }

    long IPooledCodec.RetainedBytes => RetainedBytes;

    void IPooledCodec.Trim(long limit)
    {
        _lzma2.Trim(limit);
        if (RetainedBytes - _lzma2.RetainedBytes > limit)
        {
            _blockInput = [];
            _blockOutput = [];
            _freeInputs.Clear();
            _freeOutputs.Clear();
            _blockCompressor?.ClearIdleWorkers();
        }
    }

    /// <summary>
    /// Forgets the stream in progress: the next call begins a new one. On several threads, it first
    /// waits for the blocks compressing. The one way on for an encoder a call threw from.
    /// </summary>
    public void Reset()
    {
        AbandonJobs();

        // Until all of it is done: a reset short of memory leaves an encoder to reset again, not one that
        // begins a stream without its header.
        _stage = Stage.Failed;

        // As at a stream's end: the large compressors of an abandoned or failed stream let go too.
        _blockCompressor?.TrimIdleWorkers();
        _action = ActionRun;
        _records.Clear();
        if (_records.Capacity > KeptRecords)
        {
            // The index of a stream of many blocks is written: its records and its bytes are not kept
            // for the next stream.
            _records.Capacity = KeptRecords;
        }

        if (_pending.Length > KeptPending)
        {
            _pending = new byte[1024];
        }

        _gathered = 0;
        XzWriter.WriteStreamHeader(_pending, _check);
        _pendingPos = 0;
        _pendingLength = XzFormat.StreamHeaderSize;
        _stage = Stage.StreamHeader;
    }

    /// <summary>
    /// Compresses <paramref name="source"/> into <paramref name="destination"/>, as far as the
    /// destination allows: <c>lzma_code</c> with <c>LZMA_RUN</c>, or with <c>LZMA_FINISH</c> when
    /// <paramref name="isFinalBlock"/>.
    /// </summary>
    /// <param name="source">The content's next bytes.</param>
    /// <param name="destination">Where the stream's next bytes go.</param>
    /// <param name="bytesConsumed">The bytes of <paramref name="source"/> taken.</param>
    /// <param name="bytesWritten">The bytes written to <paramref name="destination"/>.</param>
    /// <param name="isFinalBlock">Whether the source ends the stream: it is then written to its footer.</param>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> when the source is taken whole, and with
    /// <paramref name="isFinalBlock"/> the stream written to its end: the next call begins another.
    /// <see cref="OperationStatus.DestinationTooSmall"/> when the destination filled first: call again
    /// with the rest of the source.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// A flush is in progress, which must end first; or an earlier call threw while compressing, which
    /// left the stream cut short: <see cref="Reset"/> begins another.
    /// </exception>
    public OperationStatus Compress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten, bool isFinalBlock) =>
        Code(source, destination, out bytesConsumed, out bytesWritten, isFinalBlock ? ActionFinish : ActionRun);

    /// <summary>
    /// Writes out what the encoder holds, ending an LZMA2 chunk, the block going on:
    /// <c>LZMA_SYNC_FLUSH</c>. With a branch filter, which liblzma refuses this flush for, or in blocks
    /// of <see cref="XzCompressionOptions.BlockSize"/>, it ends the block, as <see cref="FlushBlock"/> does.
    /// </summary>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> once all of it is written; <see cref="OperationStatus.DestinationTooSmall"/>
    /// when the destination filled first: flush again.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// Another action is in progress, which must end first; or an earlier call threw while compressing:
    /// <see cref="Reset"/> begins another stream.
    /// </exception>
    public OperationStatus Flush(Span<byte> destination, out int bytesWritten) =>
        Code([], destination, out _, out bytesWritten, FlushEndsBlock ? ActionFullFlush : ActionSyncFlush);

    /// <summary>Ends the block: <c>LZMA_FULL_FLUSH</c>. The next content goes into a new block, which a decoder can start from.</summary>
    /// <returns>As <see cref="Flush"/>.</returns>
    /// <exception cref="InvalidOperationException">
    /// Another action is in progress, which must end first; or an earlier call threw while compressing:
    /// <see cref="Reset"/> begins another stream.
    /// </exception>
    public OperationStatus FlushBlock(Span<byte> destination, out int bytesWritten) =>
        Code([], destination, out _, out bytesWritten, ActionFullFlush);

    private OperationStatus Code(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten, int action)
    {
        if (_stage == Stage.Failed)
        {
            throw new InvalidOperationException("A call threw while compressing: the stream is cut short, and goes no further until a reset.");
        }

        if (_action != ActionRun && action != _action)
        {
            throw new InvalidOperationException("An action is in progress: repeat it until it is done.");
        }

        int inPos = 0;
        int outPos = 0;
        bool done;
        try
        {
            done = Run(source, ref inPos, destination, ref outPos, action);
        }
        catch
        {
            // A block's compression threw, on this thread or on a worker's: its content is lost, and a
            // stream that went on without it would be valid. The encoder refuses to go on instead.
            AbandonJobs();

            // The SHA-256 state of the check, a native handle, let go of: kept otherwise, a warm encoder
            // allocating nothing.
            _checkState.Release();
            _stage = Stage.Failed;
            throw;
        }
        bytesConsumed = inPos;
        bytesWritten = outPos;
        if (action == ActionRun)
        {
            return inPos == source.Length ? OperationStatus.Done : OperationStatus.DestinationTooSmall;
        }

        if (!done)
        {
            _action = action;
            return OperationStatus.DestinationTooSmall;
        }

        _action = ActionRun;
        if (action == ActionFinish)
        {
            Reset();
        }

        return OperationStatus.Done;
    }

    /// <summary><c>stream_encode</c>: true once an action other than <c>LZMA_RUN</c> is done.</summary>
    private bool Run(ReadOnlySpan<byte> source, ref int inPos, Span<byte> destination, ref int outPos, int action)
    {
        while (outPos < destination.Length)
        {
            switch (_stage)
            {
                case Stage.StreamHeader:
                case Stage.BlockHeader:
                case Stage.BlockEnd:
                case Stage.Trailer:
                case Stage.BlockOut:
                {
                    int count = Math.Min(_pendingLength - _pendingPos, destination.Length - outPos);
                    byte[] from = _stage != Stage.BlockOut ? _pending : _handing?.Output ?? _blockOutput;
                    from.AsSpan(_pendingPos, count).CopyTo(destination[outPos..]);
                    _pendingPos += count;
                    outPos += count;
                    if (_pendingPos < _pendingLength)
                    {
                        return false;
                    }

                    if (_stage == Stage.Trailer)
                    {
                        return true;
                    }

                    if (_handing is not null)
                    {
                        // Handed out whole: its buffers serve the next blocks.
                        _freeOutputs.Push(_handing.Output);
                        _handing = null;
                    }

                    _stage = _stage switch
                    {
                        Stage.StreamHeader => _blockCompressor is null ? Stage.BlockInit : Stage.Gather,
                        Stage.BlockHeader => Stage.BlockEncode,
                        Stage.BlockOut => Stage.Gather,
                        _ => Stage.BlockInit,
                    };
                    break;
                }

                case Stage.Gather when _degree > 1:
                {
                    if (GatherParallel(source, ref inPos, action, out bool done))
                    {
                        break;
                    }

                    return done;
                }

                case Stage.Gather:
                {
                    // stream_encode_in: the content into the block until it is whole, or the action ends it.
                    int take = (int)Math.Min(source.Length - inPos, _blockSize - _gathered);
                    if (take > 0)
                    {
                        if (_blockInput.Length - _gathered < take)
                        {
                            Array.Resize(ref _blockInput, (int)Math.Min(_blockSize, Math.Max((long)_gathered + take, 2L * _blockInput.Length)));
                        }

                        source.Slice(inPos, take).CopyTo(_blockInput.AsSpan(_gathered));
                        inPos += take;
                        _gathered += take;
                    }

                    if (_gathered == _blockSize || (_gathered > 0 && action != ActionRun && inPos == source.Length))
                    {
                        CompressGatheredBlock();
                        _stage = Stage.BlockOut;
                        break;
                    }

                    if (action == ActionFinish)
                    {
                        WriteTrailer();
                        _stage = Stage.Trailer;
                        break;
                    }

                    return action != ActionRun;
                }

                case Stage.BlockInit:
                    if (inPos == source.Length)
                    {
                        if (action != ActionFinish)
                        {
                            return action != ActionRun;
                        }

                        WriteTrailer();
                        _stage = Stage.Trailer;
                        break;
                    }

                    StartBlock();
                    _stage = Stage.BlockHeader;
                    break;

                case Stage.BlockEncode:
                {
                    // The block's action: LZMA_FULL_FLUSH and LZMA_FINISH end it.
                    int blockAction = action == ActionRun ? ActionRun : action == ActionSyncFlush ? ActionSyncFlush : ActionFinish;
                    if (!EncodeBlock(source, ref inPos, destination, ref outPos, blockAction))
                    {
                        return false;
                    }

                    if (blockAction == ActionSyncFlush)
                    {
                        return true;
                    }

                    EndBlock();
                    _stage = Stage.BlockEnd;
                    break;
                }
            }
        }

        return false;
    }

    private void StartBlock()
    {
        if (!_lzma2.Start(_options, uint.MaxValue))
        {
            throw new ArgumentException("The LZMA2 options are invalid.");
        }

        if (_filterList.Length > 0)
        {
            _filters.StartEncode(_filterList);
            _filtersEnded = false;
        }

        _checkState.Reset(_check);
        _compressedSize = 0;
        _uncompressedSize = 0;

        // The header, no sizes in it: lzma_block_header_size and lzma_block_header_encode.
        _headerSize = XzWriter.BlockHeaderSize(ulong.MaxValue, ulong.MaxValue, _filterList);
        XzWriter.WriteBlockHeader(_pending.AsSpan(0, _headerSize), ulong.MaxValue, ulong.MaxValue, _filterList, Lzma2Encoder.PropertiesByte(_options.DictSize));
        _pendingPos = 0;
        _pendingLength = _headerSize;
    }

    /// <summary>The block's data, through the filters if any: <c>block_encode</c>'s <c>SEQ_CODE</c>. True once the action is done.</summary>
    private bool EncodeBlock(ReadOnlySpan<byte> source, ref int inPos, Span<byte> destination, ref int outPos, int action)
    {
        int outStart = outPos;
        bool done;
        if (_filterList.Length == 0)
        {
            int inStart = inPos;
            done = _lzma2.Code(source, ref inPos, destination, ref outPos, action);
            _checkState.Append(source[inStart..inPos]);
            _uncompressedSize += (ulong)(inPos - inStart);
        }
        else
        {
            done = false;
            while (outPos < destination.Length)
            {
                // The filtered data LZMA2 has not taken yet, then the next piece of the content, then the action.
                ReadOnlySpan<byte> filtered = _filters.Output;
                if (filtered.Length > 0)
                {
                    int taken = 0;
                    _lzma2.Code(filtered, ref taken, destination, ref outPos, ActionRun);
                    _filters.Take(taken);
                    if (taken < filtered.Length)
                    {
                        break;
                    }

                    continue;
                }

                if (inPos < source.Length)
                {
                    int piece = Math.Min(source.Length - inPos, FilterPipeline.PieceSize);
                    ReadOnlySpan<byte> content = source.Slice(inPos, piece);
                    _checkState.Append(content);
                    _uncompressedSize += (ulong)piece;
                    _filters.Push(content, final: false);
                    inPos += piece;
                    continue;
                }

                if (action == ActionRun)
                {
                    break;
                }

                if (action == ActionFinish && !_filtersEnded)
                {
                    // What the branch filters held back goes to LZMA2 as it is.
                    _filters.Push([], final: true);
                    _filtersEnded = true;
                    continue;
                }

                int none = 0;
                done = _lzma2.Code([], ref none, destination, ref outPos, action);
                break;
            }
        }

        _compressedSize += (ulong)(outPos - outStart);
        return done;
    }

    /// <summary>The block's padding and check, and its record for the index.</summary>
    private void EndBlock()
    {
        int padding = (int)((4 - (_compressedSize & 3)) & 3);
        int checkSize = XzFormat.CheckSizes[_check];
        _pending.AsSpan(0, padding).Clear();
        if (checkSize > 0)
        {
            _checkState.Finish(_pending.AsSpan(padding, checkSize));
        }

        _pendingPos = 0;
        _pendingLength = padding + checkSize;
        _records.Add(new BlockRecord((ulong)_headerSize + _compressedSize + (ulong)checkSize, _uncompressedSize));
    }

    /// <summary>
    /// In blocks: the block gathered, compressed as a thread of <c>lzma_stream_encoder_mt</c> does, into
    /// the output handed out next.
    /// </summary>
    private void CompressGatheredBlock()
    {
        ReadOnlySpan<byte> content = _blockInput.AsSpan(0, _gathered);
        int capacity = (int)XzCompressor.BlockCapacity(_gathered, _blockSize);
        if (_blockOutput.Length < capacity)
        {
            _blockOutput = GC.AllocateUninitializedArray<byte>(capacity);
        }

        int size = _blockCompressor!.EncodeBlockInBlocks(content, _blockOutput.AsSpan(0, capacity), _blockSize, out ulong unpadded);
        if (size < 0)
        {
            throw new InvalidOperationException("A block exceeded its bound.");
        }

        _records.Add(new BlockRecord(unpadded, (ulong)_gathered));
        _gathered = 0;
        _pendingPos = 0;
        _pendingLength = size;
    }

    /// <summary>
    /// In blocks on several threads, the gathering: the oldest block done goes out first; the content
    /// gathers into the next block, which leaves for the pool once whole, or once the action ends it;
    /// an action other than <c>LZMA_RUN</c> then waits for every block in flight, oldest first. True
    /// to go on, false to return <paramref name="done"/>.
    /// </summary>
    private bool GatherParallel(ReadOnlySpan<byte> source, ref int inPos, int action, out bool done)
    {
        done = false;
        if (_jobs.Count > 0 && _jobs.Peek().IsDone)
        {
            HandOutOldest();
            return true;
        }

        int take = (int)Math.Min(source.Length - inPos, _blockSize - _gathered);
        if (take > 0)
        {
            if (_blockInput.Length - _gathered < take)
            {
                Array.Resize(ref _blockInput, (int)Math.Min(_blockSize, Math.Max((long)_gathered + take, 2L * _blockInput.Length)));
            }

            source.Slice(inPos, take).CopyTo(_blockInput.AsSpan(_gathered));
            inPos += take;
            _gathered += take;
        }

        bool ends = action != ActionRun && inPos == source.Length;
        if (_gathered == _blockSize || (_gathered > 0 && ends))
        {
            if (_jobs.Count >= 2 * _degree)
            {
                // As many blocks in flight as allowed: the oldest one first, waited for.
                HandOutOldest();
                return true;
            }

            Submit();
            return true;
        }

        if (!ends)
        {
            // The source taken whole into a block not yet full.
            return false;
        }

        if (_jobs.Count > 0)
        {
            HandOutOldest();
            return true;
        }

        if (action == ActionFinish)
        {
            // As CompressAsync does once its blocks are done: the large compressors let go.
            _blockCompressor!.TrimIdleWorkers();
            WriteTrailer();
            _stage = Stage.Trailer;
            return true;
        }

        done = true;
        return false;
    }

    /// <summary>The block gathered, to the pool with its buffers; the next one gathers into another.</summary>
    private void Submit()
    {
        int capacity = (int)XzCompressor.BlockCapacity(_gathered, _blockSize);
        byte[] output = _freeOutputs.TryPop(out byte[]? free) && free.Length >= capacity ? free : GC.AllocateUninitializedArray<byte>(capacity);
        var job = new BlockJob(_slots!, _blockCompressor!, _blockInput, _gathered, output, _blockSize, BlockFault);
        _jobs.Enqueue(job);

        // The buffer is the job's from here on, whatever fails below: let go of before anything can. Kept
        // as the encoder's too, it would come back twice after a reset, for two blocks at once.
        bool whole = _gathered == _blockSize;
        _blockInput = [];
        _gathered = 0;
        _slots!.Start(job);

        // After a whole block, the next ones most likely are too: a block's room at once, rather than
        // grown by doubling. A flush's short block leaves the next to grow as the first did.
        if (_freeInputs.TryPop(out byte[]? next))
        {
            _blockInput = next;
        }
        else if (whole)
        {
            _blockInput = GC.AllocateUninitializedArray<byte>((int)_blockSize);
        }
    }

    /// <summary>
    /// The oldest block handed out next: waited for if it is still compressing, compressed here if no
    /// worker has begun it.
    /// </summary>
    private void HandOutOldest()
    {
        // In the queue until it is done: were the wait interrupted, or the block lost, AbandonJobs would
        // find it there, and take its buffers back only once its worker is through with them.
        BlockJob job = _jobs.Peek();
        job.Finish();
        job.ThrowIfFailed();
        _records.Add(job.Record);
        _jobs.Dequeue();
        _freeInputs.Push(job.Input);
        _handing = job;
        _pendingPos = 0;
        _pendingLength = job.Size;
        _stage = Stage.BlockOut;
    }

    /// <summary>
    /// The blocks in flight forgotten, their failures with them, their buffers kept for the next stream:
    /// those no worker has begun dropped, the others waited for. An interruption waits for the end: the
    /// thread is interrupted again then.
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
            _freeInputs.Push(job.Input);
            _freeOutputs.Push(job.Output);
        }

        _slots?.Clear();
        if (_handing is not null)
        {
            _freeOutputs.Push(_handing.Output);
            _handing = null;
        }

        if (interrupted)
        {
            Thread.CurrentThread.Interrupt();
        }
    }

    /// <summary>A block left to a worker: its content, its output, and once done its size and its record.</summary>
    private sealed class BlockJob(WorkerSlots slots, XzCompressor owner, byte[] input, int length, byte[] output, long blockSize, Action? fault) : BlockWork(slots)
    {
        public byte[] Input { get; } = input;

        public byte[] Output { get; } = output;

        public int Size { get; private set; }

        public BlockRecord Record { get; private set; }

        /// <summary>The block, as a thread of <c>lzma_stream_encoder_mt</c> writes it, by a compressor of the owner's.</summary>
        protected override void Run()
        {
            XzCompressor worker = owner.RentWorker();
            try
            {
                fault?.Invoke();
                int capacity = (int)XzCompressor.BlockCapacity(length, blockSize);
                int size = worker.EncodeBlockInBlocks(Input.AsSpan(0, length), Output.AsSpan(0, capacity), blockSize, out ulong unpadded);
                if (size < 0)
                {
                    throw new InvalidOperationException("A block exceeded its bound.");
                }

                Record = new BlockRecord(unpadded, (ulong)length);
                Size = size;
            }
            finally
            {
                owner.ReturnWorker(worker);
            }
        }
    }

    /// <summary>The index of the blocks written, then the stream footer: <c>lzma_index_encoder</c>, <c>lzma_stream_footer_encode</c>.</summary>
    private void WriteTrailer()
    {
        ReadOnlySpan<BlockRecord> records = CollectionsMarshal.AsSpan(_records);
        int total = XzWriter.TrailerSize(records);
        if (_pending.Length < total)
        {
            _pending = new byte[Math.Max(total, _pending.Length * 2)];
        }

        _pendingPos = 0;
        _pendingLength = XzWriter.WriteTrailer(_pending, records, _check);
    }
}
