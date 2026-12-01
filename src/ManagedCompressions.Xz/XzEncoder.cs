using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using ManagedCompressions.Internal;
using ManagedCompressions.Xz.Internal;

namespace ManagedCompressions.Xz;

/// <summary>
/// Compresses into <c>.xz</c> streams as the content arrives and room comes for the output: the bytes
/// liblzma 5.8.4's <c>lzma_stream_encoder</c> writes for the same calls. The streaming counterpart of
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
/// liblzma's multithreaded encoder, <c>lzma_stream_encoder_mt</c>, on the calling thread: blocks of
/// that size, each with both sizes in its header, which decoders can share out among threads. A
/// block is gathered whole, then compressed and handed out: the encoder holds a block's content and
/// its output. <see cref="Flush"/> ends the block then, as <see cref="FlushBlock"/>: that encoder has
/// no <c>LZMA_SYNC_FLUSH</c>.
/// </para>
/// <para>
/// An encoder keeps its window, hash tables and buffers from one stream to the next: once warm, it
/// allocates nothing. It is not thread-safe.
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

    /// <summary>Bytes to hand out before going on: a header, padding and check, the index and footer.</summary>
    private byte[] _pending = new byte[1024];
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
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian: see the README.</exception>
    public XzEncoder(int preset = 6)
        : this(new XzCompressionOptions { Preset = preset })
    {
    }

    /// <summary>Creates an encoder with <paramref name="options"/>, which are read once, here.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">The LZMA2 options set <c>lc + lp</c> over 4, or more than three filters come before LZMA2.</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian: see the README.</exception>
    public XzEncoder(XzCompressionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        LittleEndian.Require();
        _options = options.EncoderOptions();
        _check = (int)options.Check;
        _filterList = options.FilterChain();
        if (options.BlockSize is long blockSize)
        {
            _blockCompressor = new XzCompressor(options);
            _blockSize = blockSize;
        }

        Reset();
    }

    /// <summary>
    /// Whether <see cref="Flush"/> ends the block: liblzma refuses <c>LZMA_SYNC_FLUSH</c> with a branch
    /// filter, and its multithreaded encoder has none.
    /// </summary>
    internal bool FlushEndsBlock => _blockCompressor is not null || Array.Exists(_filterList, f => f.Id != FilterId.Delta);

    /// <summary>The memory the encoder holds on to, roughly.</summary>
    internal long RetainedBytes =>
        _lzma2.RetainedBytes + _pending.Length + (_blockCompressor?.RetainedBytes ?? 0) + _blockInput.Length + _blockOutput.Length;

    long IPooledCodec.RetainedBytes => RetainedBytes;

    void IPooledCodec.Trim(long limit)
    {
        _lzma2.Trim(limit);
        if (_blockInput.Length + _blockOutput.Length > limit)
        {
            _blockInput = [];
            _blockOutput = [];
        }
    }

    /// <summary>Forgets the stream in progress: the next call begins a new one.</summary>
    public void Reset()
    {
        _stage = Stage.StreamHeader;
        _action = ActionRun;
        _records.Clear();
        _gathered = 0;
        XzWriter.WriteStreamHeader(_pending, _check);
        _pendingPos = 0;
        _pendingLength = XzFormat.StreamHeaderSize;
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
    /// <exception cref="InvalidOperationException">A flush is in progress, which must end first.</exception>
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
    /// <exception cref="InvalidOperationException">Another action is in progress, which must end first.</exception>
    public OperationStatus Flush(Span<byte> destination, out int bytesWritten) =>
        Code([], destination, out _, out bytesWritten, FlushEndsBlock ? ActionFullFlush : ActionSyncFlush);

    /// <summary>Ends the block: <c>LZMA_FULL_FLUSH</c>. The next content goes into a new block, which a decoder can start from.</summary>
    /// <returns>As <see cref="Flush"/>.</returns>
    /// <exception cref="InvalidOperationException">Another action is in progress, which must end first.</exception>
    public OperationStatus FlushBlock(Span<byte> destination, out int bytesWritten) =>
        Code([], destination, out _, out bytesWritten, ActionFullFlush);

    private OperationStatus Code(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten, int action)
    {
        if (_action != ActionRun && action != _action)
        {
            throw new InvalidOperationException("An action is in progress: repeat it until it is done.");
        }

        int inPos = 0;
        int outPos = 0;
        bool done = Run(source, ref inPos, destination, ref outPos, action);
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
                    (_stage == Stage.BlockOut ? _blockOutput : _pending).AsSpan(_pendingPos, count).CopyTo(destination[outPos..]);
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

                    _stage = _stage switch
                    {
                        Stage.StreamHeader => _blockCompressor is null ? Stage.BlockInit : Stage.Gather,
                        Stage.BlockHeader => Stage.BlockEncode,
                        Stage.BlockOut => Stage.Gather,
                        _ => Stage.BlockInit,
                    };
                    break;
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
