using System;
using System.Buffers;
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
/// It accepts and refuses the streams liblzma 5.8.4's <c>lzma_stream_decoder</c> does with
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
/// A decoder serves one stream at a time, and is not thread-safe. Once warm, it allocates nothing.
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

    /// <summary>Creates a decoder for dictionaries of up to <see cref="XzDecompressionOptions.DefaultMaxDictionarySize"/>.</summary>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian: see the README.</exception>
    public XzDecoder()
        : this(null)
    {
    }

    /// <summary>Creates a decoder with <paramref name="options"/>, which are read once, here.</summary>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian: see the README.</exception>
    public XzDecoder(XzDecompressionOptions? options)
    {
        LittleEndian.Require();
        _indexDecoder = new IndexDecoder(_index);
        _maxDictionarySize = options?.MaxDictionarySize ?? XzDecompressionOptions.DefaultMaxDictionarySize;
        _ignoreChecks = options?.IgnoreChecks ?? false;
        _rejectUnsupportedChecks = options?.RejectUnsupportedChecks ?? false;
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
    internal long RetainedBytes => (long)_window.Length + _chunk.Length;

    long IPooledCodec.RetainedBytes => RetainedBytes;

    /// <summary>Between streams, lets go of the window when it holds more than <paramref name="limit"/>: it grows again with the next stream.</summary>
    void IPooledCodec.Trim(long limit)
    {
        if (_window.Length > limit)
        {
            _window = [];
        }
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
    public OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten)
    {
        int inPos = 0;
        int outPos = 0;
        OperationStatus status = Run(source, ref inPos, destination, ref outPos);
        bytesConsumed = inPos;
        bytesWritten = outPos;
        return status;
    }

    /// <summary>
    /// Forgets the stream in progress and any refusal: the next call starts a new stream, whose first
    /// bytes must be a stream header. The buffers are kept.
    /// </summary>
    public void Reset()
    {
        _stage = Stage.StreamHeader;
        _first = true;
        _gathered = 0;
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
    internal XzError EndOfInput()
    {
        switch (_stage)
        {
            case Stage.Failed:
                return LastError;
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
        return OperationStatus.InvalidData;
    }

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
            XzError error;
            switch (_stage)
            {
                case Stage.Failed:
                    return OperationStatus.InvalidData;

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
                        inPos++;
                        _indexDecoder.Start();
                        _stage = Stage.Index;
                        break;
                    }

                    _need = (source[inPos] + 1) * 4;
                    _gathered = 0;
                    _stage = Stage.BlockHeader;
                    break;

                case Stage.BlockHeader:
                    if (!Gather(source, ref inPos, _need))
                    {
                        return OperationStatus.NeedMoreData;
                    }

                    error = XzHeaders.ReadBlockHeader(_gather.AsSpan(0, _need), _check, out _block);
                    if (error != XzError.None)
                    {
                        return Fail(error);
                    }

                    if (Lzma2Decoder.RoundDictionarySize(_block.DictionarySize) > _maxDictionarySize)
                    {
                        return Fail(XzError.DictionaryTooLarge);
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
    /// byte after it, else gathered first.
    /// </summary>
    private OperationStatus? StepLzmaChunk(ReadOnlySpan<byte> source, ref int inPos)
    {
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

            if (_chunkInput > bytes)
            {
                if (inPos == source.Length)
                {
                    return OperationStatus.NeedMoreData;
                }

                _chunk[bytes] = source[inPos];
            }

            status = DecodeLzmaChunk(_chunk.AsSpan(0, _chunkInput), out consumed, out _);
            gathered = true;
            _chunkGathered = 0;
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
