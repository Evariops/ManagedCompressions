using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.Intrinsics;
using ManagedCompressions.Internal;
using ManagedCompressions.Lz4.Internal;
using static ManagedCompressions.Lz4.Internal.Lz4FrameFormat;

namespace ManagedCompressions.Lz4;

/// <summary>
/// Decompresses LZ4 frames as their bytes arrive and as room comes for their content: a frame may be
/// cut anywhere across calls, may declare no content size, and may be larger than any buffer. Its
/// memory is bounded by the format: a block of 4 MiB, the 64 KiB of content a linked block reaches
/// back into, and the dictionary. Shaped as ManagedCompressions.Zstd's <c>ZstdDecoder</c>, after
/// <c>LZ4F_decompress</c>.
/// </summary>
/// <remarks>
/// <para>
/// It accepts and refuses what lz4 1.12.0's <c>LZ4F_decompress</c> does, frame by frame, with the
/// same checks in the same order (<see cref="LastError"/>), however the frame arrives, with two
/// exceptions in the blocks themselves, the ones <see cref="Lz4Block"/> documents: a block that breaks
/// the format's end-of-block rules, which are rules for encoders, is decoded when every literal and
/// match lies within its bounds (lz4's own verdict on it depends on its build and on the room it
/// decodes into); and a match at offset zero, which lz4 copies from whatever its output holds, is
/// refused. A frame whose blocks hold more content than it declares is refused at the first block past
/// the declared size, its content not given out, as lz4 refuses it since 1.12.0; earlier versions
/// give it all out and refuse it at the end mark, with the same error.
/// </para>
/// <para>
/// Frames follow each other in a stream: <see cref="Decompress"/> returns
/// <see cref="OperationStatus.Done"/> at the end of each, skippable frames included, and the next call
/// starts the next. A block whose content fits in the destination is decoded there, from the content
/// before it there and the history kept from earlier calls; otherwise into a window, then copied out.
/// </para>
/// <para>
/// A decoder serves one stream at a time, and is not thread-safe. Once warm, it allocates nothing.
/// </para>
/// </remarks>
public sealed unsafe partial class Lz4FrameDecoder : IPooledCodec
{
    private readonly bool _verifyBlockChecksums;
    private readonly bool _verifyContentChecksum;
    private readonly bool _legacyFrames;

    /// <summary>The last 64 KiB of the caller's dictionary, copied once; null without one.</summary>
    private readonly byte[]? _dictionary;

    private readonly Xxh32 _contentHash = new();
    private readonly Xxh32 _blockHash = new();

    /// <summary>The most threads a call uses: above 1, the content checksum on another one, and independent blocks shared out.</summary>
    private readonly int _degree;

    /// <summary>For the tests: the most threads a call uses.</summary>
    internal int Degree => _degree;

    /// <summary>For the tests: the bytes of history moved back to the window's start, since the decoder was made.</summary>
    internal long HistoryMoved { get; private set; }

    /// <summary>The content checksum on a thread of the pool, while it runs; made by the first call that uses it.</summary>
    private ParallelContentHash? _parallelHash;

    /// <summary>Where, in this call's destination, the content the helper hashes starts.</summary>
    private int _hashFrom;

    /// <summary>
    /// The bytes at the start of the block just decoded into the destination that the block decoder
    /// took into the content checksum as it wrote them (<see cref="DecodeHashing"/>).
    /// </summary>
    private int _hashedInPlace;

    /// <summary>
    /// The least room a call has for the content to be decoded straight into for the checksum to go to
    /// another thread: below, handing the work over costs more than the hash (Zstd's measurements of the
    /// same helper: 0.93x at 512 KiB, 1.04x at 4 MiB).
    /// </summary>
    private const int ParallelHashMin = 4 << 20;

    /// <summary>The first room for a block gathered: it doubles from there as the block's bytes arrive.</summary>
    private const int MinBlockBuffer = 64 << 10;

    /// <summary>The bytes of a header of <see cref="MinHeaderSize"/> bytes, among eight.</summary>
    private const ulong ShortestHeader = (1UL << (8 * MinHeaderSize)) - 1;

    /// <summary>The frame header, gathered across calls.</summary>
    private readonly byte[] _header = new byte[MaxHeaderSize];

    /// <summary>A block header, a checksum or a skippable frame's size, gathered across calls.</summary>
    private readonly byte[] _small = new byte[4];

    private Stage _stage;
    private int _headerLength;
    private int _smallLength;
    private Lz4FrameInfo _info;
    private bool _hasInfo;

    /// <summary>
    /// The shortest header, of <see cref="MinHeaderSize"/> bytes, that <see cref="_info"/> was last read
    /// from; zero, which no header is, when it was read from anything else.
    /// </summary>
    private ulong _knownHeader;

    // The frame being decoded.
    private bool _legacy;
    private int _maxBlockSize;
    private bool _linked;
    private bool _blockChecksum;
    private bool _contentChecksum;
    private bool _checkSize;
    private ulong _remaining;
    private long _skip;

    /// <summary>The compressed block being gathered, its checksum included; grown as its bytes arrive, never shrunk.</summary>
    private byte[] _block = [];
    private int _blockLength;
    private int _blockTarget;
    private int _copyLeft;

    /// <summary>
    /// The window: the history of linked blocks, up to 64 KiB, ending at <see cref="_histEnd"/>, and
    /// the blocks decoded here for want of room in the destination, not all given out yet. Grown,
    /// never shrunk.
    /// </summary>
    private byte[] _window = [];
    private int _histEnd;
    private int _histLength;
    private int _pendingStart;
    private int _pendingEnd;

    /// <summary>The position in the content of the window's <see cref="_histEnd"/>.</summary>
    private ulong _windowContentEnd;

    /// <summary>
    /// Linked blocks with a dictionary, before the window holds it: until then, no content of the frame
    /// has gone into the window or out of a call, and the history before the destination's content is the
    /// dictionary, read where it is.
    /// </summary>
    private bool _dictionaryPending;

    /// <summary>The content of the frame given out so far.</summary>
    private ulong _delivered;

    /// <summary>Creates a decoder without a dictionary, which checks every checksum and refuses legacy frames.</summary>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public Lz4FrameDecoder()
        : this(new Lz4FrameDecompressionOptions())
    {
    }

    /// <summary>Creates a decoder with <paramref name="options"/>, read once: later changes to them do not reach it.</summary>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public Lz4FrameDecoder(Lz4FrameDecompressionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Platform.Require();
        _verifyBlockChecksums = options.VerifyBlockChecksums;
        _verifyContentChecksum = options.VerifyContentChecksum;
        _legacyFrames = options.LegacyFrames;
        _degree = options.MaxDegreeOfParallelism > 0 ? options.MaxDegreeOfParallelism : Environment.ProcessorCount;
        if (!options.Dictionary.IsEmpty)
        {
            ReadOnlySpan<byte> dictionary = options.Dictionary.Span;
            _dictionary = dictionary[Math.Max(0, dictionary.Length - HistorySize)..].ToArray();
        }
    }

    private enum Stage
    {
        FrameStart,
        Header,
        BlockHeader,
        Block,
        Flush,
        Uncompressed,
        UncompressedChecksum,
        Suffix,
        SkippableSize,
        Skip,
        LegacyBlockHeader,
        Failed,

        /// <summary>A call threw, an allocation having failed: what it took and what it gave out were not counted.</summary>
        Threw,
    }

    /// <summary>
    /// Why the decoder refused its stream, after <see cref="OperationStatus.InvalidData"/>: the check
    /// that failed. <see cref="Lz4Error.None"/> otherwise.
    /// </summary>
    public Lz4Error LastError { get; private set; }

    /// <summary>The header of the frame being decoded, or of the last one, once it has been read.</summary>
    public Lz4FrameInfo? CurrentFrame => _hasInfo ? _info : null;

    /// <summary>
    /// Whether the decoder is inside a frame: a stream that ends here is cut short. Between two
    /// blocks of a legacy frame it is not, since such a frame ends with its stream.
    /// </summary>
    internal bool InFrame => _stage switch
    {
        Stage.FrameStart => _headerLength != 0,
        Stage.LegacyBlockHeader => _smallLength != 0,
        Stage.Failed or Stage.Threw => false,
        _ => true,
    };

    /// <summary>The memory the decoder holds on to, roughly.</summary>
    internal long RetainedBytes => (long)_window.Length + _block.Length;

    long IPooledCodec.RetainedBytes => RetainedBytes;

    /// <summary>Between streams, lets go of the window and the gathered block when they hold more than <paramref name="limit"/>.</summary>
    void IPooledCodec.Trim(long limit)
    {
        if ((long)_window.Length + _block.Length > limit)
        {
            _window = [];
            _block = [];
        }
    }

    /// <summary>
    /// Decodes as much of <paramref name="source"/> as it can into <paramref name="destination"/>, up to
    /// the end of the frame it is in.
    /// </summary>
    /// <param name="source">The stream's next bytes; those taken need not be passed again.</param>
    /// <param name="destination">Where the content goes, from its start.</param>
    /// <param name="bytesConsumed">The bytes of <paramref name="source"/> taken.</param>
    /// <param name="bytesWritten">The bytes of content written to <paramref name="destination"/>.</param>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> when a frame ends and all its content has been written: the
    /// next call starts the next frame. <see cref="OperationStatus.NeedMoreData"/> when the source has
    /// been taken whole, inside a frame or before one. <see cref="OperationStatus.DestinationTooSmall"/>
    /// when the destination is full, with more content to come. <see cref="OperationStatus.InvalidData"/>
    /// when the stream is not valid LZ4 (see <see cref="LastError"/>): from then on, until
    /// <see cref="Reset"/>, the decoder refuses every call.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// An earlier call threw, for want of memory, before it could say how far it went: <see cref="Reset"/>
    /// starts another stream.
    /// </exception>
    public OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten)
    {
        int consumed = 0;
        int written = 0;
        OperationStatus status;
        ulong startDelivered = _delivered;
        bool returns = false;
        fixed (byte* dst = destination)
        {
            try
            {
                status = Run(source, dst, destination.Length, ref consumed, ref written);
                if (status != OperationStatus.InvalidData && status != OperationStatus.Done && _linked && InFrame)
                {
                    // The destination may not hold its content until the next call: the history the next
                    // blocks reach back into moves to the window.
                    _delivered = startDelivered + (ulong)written;
                    if (_pendingStart == _pendingEnd)
                    {
                        SyncHistory(dst, written, startDelivered);
                    }
                }
                else if (status != OperationStatus.Done)
                {
                    _delivered = startDelivered + (ulong)written;
                }

                returns = true;
            }
            finally
            {
                if (_parallelHash is { Active: true } helper)
                {
                    // The destination goes back to the caller, whether the call returns or throws: the
                    // helper is done with it before, rather than left waiting with a pointer into it.
                    helper.Complete();
                }

                if (!returns)
                {
                    // The caller does not know what was taken and given out before: the same call again
                    // would give the same bytes twice, and count as history content the destination does
                    // not hold.
                    _stage = Stage.Threw;
                }
            }
        }

        // The window and the gathered block, read through pointers, are arrays only the decoder holds.
        GC.KeepAlive(this);
        bytesConsumed = consumed;
        bytesWritten = written;
        return status;
    }

    /// <summary>
    /// Forgets the frame in progress and any refusal, that of a call that threw included: the next call
    /// starts a new stream. The buffers and the dictionary are kept.
    /// </summary>
    public void Reset()
    {
        _stage = Stage.FrameStart;
        _headerLength = 0;
        _smallLength = 0;
        _hasInfo = false;
        LastError = Lz4Error.None;
        StartContent();
    }

    /// <summary>The content of a new frame: no history but the dictionary's, nothing pending.</summary>
    private void StartContent()
    {
        _blockLength = 0;
        _copyLeft = 0;
        _pendingStart = 0;
        _pendingEnd = 0;
        _histEnd = 0;
        _histLength = 0;
        _windowContentEnd = 0;
        _dictionaryPending = false;
        _delivered = 0;
        _linked = false;
        _legacy = false;
        _checkSize = false;
        _shortBlocks = false;
        _knownHeader = 0;

        // A legacy frame has neither: one after a frame that had them hashes nothing for them.
        _blockChecksum = false;
        _contentChecksum = false;
    }

    private OperationStatus Fail(Lz4Error error)
    {
        _stage = Stage.Failed;
        LastError = error;
        return OperationStatus.InvalidData;
    }

    private OperationStatus Run(ReadOnlySpan<byte> source, byte* dst, int capacity, ref int consumed, ref int written)
    {
        while (true)
        {
            switch (_stage)
            {
                case Stage.Failed:
                    return OperationStatus.InvalidData;

                case Stage.Threw:
                    throw new InvalidOperationException("An earlier call threw while decompressing: how far it went is lost, and the decoder goes no further until a reset.");

                case Stage.FrameStart:
                {
                    // A whole header in the source is read where it is. Anything else, refusals
                    // included, takes the gathering path, which judges the same bytes the same way.
                    if (_headerLength == 0 && TryHeaderInPlace(source[consumed..]))
                    {
                        consumed += _info.HeaderLength;
                        break;
                    }

                    if (!Gather(source, ref consumed, _header, ref _headerLength, MagicSize))
                    {
                        return OperationStatus.NeedMoreData;
                    }

                    uint magic = BinaryPrimitives.ReadUInt32LittleEndian(_header);
                    StartContent();
                    if ((magic & SkippableMask) == SkippableMagic)
                    {
                        _info = new Lz4FrameInfo(Lz4FrameKind.Skippable, MagicSize + 4, Lz4BlockSize.None, false, false, false, null, null);
                        _hasInfo = false;
                        _headerLength = 0;
                        _smallLength = 0;
                        _stage = Stage.SkippableSize;
                        break;
                    }

                    if (magic == LegacyMagic && _legacyFrames)
                    {
                        _info = new Lz4FrameInfo(Lz4FrameKind.Legacy, MagicSize, Lz4BlockSize.None, true, false, false, null, null);
                        _hasInfo = true;
                        _headerLength = 0;
                        _smallLength = 0;
                        _legacy = true;
                        _maxBlockSize = LegacyBlockSize;
                        _stage = Stage.LegacyBlockHeader;
                        break;
                    }

                    if (magic != Magic)
                    {
                        // lz4 judges the magic number once it holds the minimal header: a stream cut
                        // before then is only cut short.
                        if (!Gather(source, ref consumed, _header, ref _headerLength, MinHeaderSize))
                        {
                            return OperationStatus.NeedMoreData;
                        }

                        return Fail(Lz4Error.FrameTypeUnknown);
                    }

                    _stage = Stage.Header;
                    break;
                }

                case Stage.Header:
                {
                    // FLG first, as lz4 checks it once it holds the minimal header; then the rest.
                    if (!Gather(source, ref consumed, _header, ref _headerLength, MinHeaderSize))
                    {
                        return OperationStatus.NeedMoreData;
                    }

                    Lz4Error flags = CheckFlags(_header[4]);
                    if (flags != Lz4Error.None)
                    {
                        return Fail(flags);
                    }

                    if (!Gather(source, ref consumed, _header, ref _headerLength, HeaderLength(_header[4])))
                    {
                        return OperationStatus.NeedMoreData;
                    }

                    Lz4Error error = Lz4FrameFormat.Decode(_header.AsSpan(0, _headerLength), out _info);
                    if (error != Lz4Error.None)
                    {
                        return Fail(error);
                    }

                    _headerLength = 0;
                    BeginFrame();
                    break;
                }

                case Stage.BlockHeader:
                {
                    if (_degree > 1 && !_linked && !_shortBlocks && _smallLength == 0)
                    {
                        // The whole blocks the source holds; the others below, one at a time, and those
                        // that turned out not to be whole, or not valid.
                        DecodeOnThreads(source, ref consumed, dst, capacity, ref written);
                    }

                    if (!TryReadWord(source, ref consumed, out uint blockHeader))
                    {
                        return OperationStatus.NeedMoreData;
                    }

                    if (blockHeader == 0)
                    {
                        // The end mark: the content's size, then its checksum.
                        if (_checkSize && _remaining != 0)
                        {
                            return Fail(Lz4Error.FrameSizeWrong);
                        }

                        if (!_contentChecksum)
                        {
                            return EndFrame();
                        }

                        _stage = Stage.Suffix;
                        break;
                    }

                    int size = (int)(blockHeader & ~UncompressedFlag);
                    if (size > _maxBlockSize)
                    {
                        return Fail(Lz4Error.MaxBlockSizeInvalid);
                    }

                    if ((blockHeader & UncompressedFlag) != 0)
                    {
                        // More than the content the frame declares is left: refused before a byte of it
                        // is copied, as lz4 refuses it since 1.12.0.
                        if (_checkSize && (ulong)size > _remaining)
                        {
                            return Fail(Lz4Error.FrameSizeWrong);
                        }

                        _copyLeft = size;
                        if (_blockChecksum)
                        {
                            _blockHash.Reset();
                        }

                        _stage = Stage.Uncompressed;
                        break;
                    }

                    _blockTarget = size + (_blockChecksum ? ChecksumSize : 0);
                    _blockLength = 0;
                    _stage = Stage.Block;
                    break;
                }

                case Stage.LegacyBlockHeader:
                {
                    int start = consumed;
                    int gathered = _smallLength;
                    if (!TryReadWord(source, ref consumed, out uint size))
                    {
                        return OperationStatus.NeedMoreData;
                    }

                    if (size == 0)
                    {
                        // The Linux kernel's end mark, which lz4 reads since 1.11.0.
                        return EndFrame();
                    }

                    if (size > LegacyMaxCompressedSize)
                    {
                        // No block is this large: the four bytes are the next frame's magic number. Those of
                        // this call stay in the source, which whatever decodes the next frame starts from;
                        // those that calls before took are the start of that frame's header here.
                        OperationStatus end = EndFrame();
                        consumed = start;
                        BinaryPrimitives.WriteUInt32LittleEndian(_header, size);
                        _headerLength = gathered;
                        return end;
                    }

                    _blockTarget = (int)size;
                    _blockLength = 0;
                    _stage = Stage.Block;
                    break;
                }

                case Stage.Block:
                {
                    if (written == capacity)
                    {
                        // Nowhere for the block's content: its bytes stay in the source until there is.
                        return OperationStatus.DestinationTooSmall;
                    }

                    ReadOnlySpan<byte> block;
                    if (_blockLength == 0 && source.Length - consumed >= _blockTarget)
                    {
                        block = source.Slice(consumed, _blockTarget);
                        consumed += _blockTarget;
                    }
                    else
                    {
                        // Room for the bytes that arrived, not for the size the block header claims: a
                        // frame that declares 4 MiB blocks and sends a few bytes holds a few bytes.
                        int arrived = (int)Math.Min(_blockTarget, (long)_blockLength + (source.Length - consumed));
                        if (_block.Length < arrived)
                        {
                            int size = (int)Math.Min(_blockTarget, Math.Max(arrived, Math.Max(2L * _block.Length, MinBlockBuffer)));
                            byte[] grown = GC.AllocateUninitializedArray<byte>(size);
                            _block.AsSpan(0, _blockLength).CopyTo(grown);
                            _block = grown;
                        }

                        if (!Gather(source, ref consumed, _block, ref _blockLength, _blockTarget))
                        {
                            return OperationStatus.NeedMoreData;
                        }

                        block = _block.AsSpan(0, _blockTarget);
                        _blockLength = 0;
                    }

                    int dataLength = _blockTarget;
                    if (_blockChecksum && !_legacy)
                    {
                        dataLength -= ChecksumSize;
                        if (_verifyBlockChecksums
                            && Xxh32.HashToUInt32(block[..dataLength]) != BinaryPrimitives.ReadUInt32LittleEndian(block[dataLength..]))
                        {
                            return Fail(Lz4Error.BlockChecksumInvalid);
                        }
                    }

                    int decoded = DecodeBlock(block[..dataLength], dst, capacity, written);
                    if (decoded < 0)
                    {
                        return Fail(Lz4Error.DecompressionFailed);
                    }

                    // A block decoding to more than the content the frame declares is left: refused,
                    // its content not given out (as lz4 refuses it since 1.12.0).
                    if (_checkSize && (ulong)decoded > _remaining)
                    {
                        return Fail(Lz4Error.FrameSizeWrong);
                    }

                    if (_pendingStart == _pendingEnd)
                    {
                        // Decoded into the destination.
                        ProducedInPlace(dst, written, decoded, capacity);
                        written += decoded;
                        _stage = _legacy ? Stage.LegacyBlockHeader : Stage.BlockHeader;
                        break;
                    }

                    Produced(_window.AsSpan(_pendingStart, decoded));
                    _stage = Stage.Flush;
                    break;
                }

                case Stage.Flush:
                {
                    int length = Math.Min(_pendingEnd - _pendingStart, capacity - written);
                    _window.AsSpan(_pendingStart, length).CopyTo(new Span<byte>(dst + written, length));
                    written += length;
                    _pendingStart += length;
                    if (_pendingStart != _pendingEnd)
                    {
                        return OperationStatus.DestinationTooSmall;
                    }

                    _stage = _legacy ? Stage.LegacyBlockHeader : Stage.BlockHeader;
                    break;
                }

                case Stage.Uncompressed:
                {
                    if (_copyLeft > 0)
                    {
                        int length = Math.Min(_copyLeft, Math.Min(source.Length - consumed, capacity - written));
                        if (length == 0)
                        {
                            return written == capacity ? OperationStatus.DestinationTooSmall : OperationStatus.NeedMoreData;
                        }

                        ReadOnlySpan<byte> bytes = source.Slice(consumed, length);
                        bytes.CopyTo(new Span<byte>(dst + written, length));
                        if (_blockChecksum && _verifyBlockChecksums)
                        {
                            _blockHash.Append(bytes);
                        }

                        Produced(bytes);
                        consumed += length;
                        written += length;
                        _copyLeft -= length;
                        if (_copyLeft > 0)
                        {
                            break;
                        }
                    }

                    _stage = _blockChecksum ? Stage.UncompressedChecksum : Stage.BlockHeader;
                    break;
                }

                case Stage.UncompressedChecksum:
                {
                    if (!TryReadWord(source, ref consumed, out uint checksum))
                    {
                        return OperationStatus.NeedMoreData;
                    }

                    if (_verifyBlockChecksums && _blockHash.GetCurrentHashAsUInt32() != checksum)
                    {
                        return Fail(Lz4Error.BlockChecksumInvalid);
                    }

                    _stage = Stage.BlockHeader;
                    break;
                }

                case Stage.Suffix:
                {
                    if (!TryReadWord(source, ref consumed, out uint checksum))
                    {
                        return OperationStatus.NeedMoreData;
                    }

                    if (_parallelHash is { Active: true } helper)
                    {
                        helper.Complete();
                    }

                    if (_verifyContentChecksum && _contentHash.GetCurrentHashAsUInt32() != checksum)
                    {
                        return Fail(Lz4Error.ContentChecksumInvalid);
                    }

                    return EndFrame();
                }

                case Stage.SkippableSize:
                {
                    if (!TryReadWord(source, ref consumed, out uint size))
                    {
                        return OperationStatus.NeedMoreData;
                    }

                    _info = new Lz4FrameInfo(Lz4FrameKind.Skippable, MagicSize + 4, Lz4BlockSize.None, false, false, false, size, null);
                    _hasInfo = true;
                    _skip = size;
                    _stage = Stage.Skip;
                    break;
                }

                case Stage.Skip:
                {
                    int length = (int)Math.Min(_skip, source.Length - consumed);
                    consumed += length;
                    _skip -= length;
                    if (_skip != 0)
                    {
                        return OperationStatus.NeedMoreData;
                    }

                    return EndFrame();
                }
            }
        }
    }

    private OperationStatus EndFrame()
    {
        _stage = Stage.FrameStart;
        _headerLength = 0;
        _smallLength = 0;
        _linked = false;

        // The next frame's content counts from zero, from the call that starts it, which reads it as the
        // content given out before it.
        _delivered = 0;
        return OperationStatus.Done;
    }

    /// <summary>
    /// The checksum and the remaining size of the frame's content, given content whose first
    /// <paramref name="hashed"/> bytes the block decoder took into the checksum already.
    /// </summary>
    private void Produced(ReadOnlySpan<byte> content, int hashed = 0)
    {
        if (_contentChecksum && _verifyContentChecksum)
        {
            if (_parallelHash is { Active: true } helper)
            {
                // Content from elsewhere than this call's destination: the helper's part first, in order.
                Debug.Assert(hashed == 0, "no stripes taken while the helper hashes");
                helper.Complete();
            }

            _contentHash.Append(content[hashed..]);
        }

        // lz4's frameRemainingSize, which wraps around past the declared size, as a size_t does.
        _remaining = unchecked(_remaining - (ulong)content.Length);
    }

    /// <summary>
    /// <see cref="Produced"/> for a block decoded straight into this call's destination, at
    /// <paramref name="written"/>: on several threads, with room for at least
    /// <see cref="ParallelHashMin"/> in this call, its checksum goes to the helper, which takes the blocks
    /// after it as they come, until the call returns or content comes from elsewhere.
    /// </summary>
    private void ProducedInPlace(byte* dst, int written, int decoded, int capacity)
    {
        if (_contentChecksum && _verifyContentChecksum && _degree > 1)
        {
            Debug.Assert(_hashedInPlace == 0 || !HelperHashes(written, capacity), "the stripes taken while decoding only where this thread hashes");
            if (_parallelHash is { Active: true } helper)
            {
                helper.Publish(written + decoded - _hashFrom);
                _remaining = unchecked(_remaining - (ulong)decoded);
                return;
            }

            if (capacity - written >= ParallelHashMin)
            {
                helper = _parallelHash ??= new ParallelContentHash();
                helper.Start(_contentHash, dst + written);
                _hashFrom = written;
                helper.Publish(decoded);
                _remaining = unchecked(_remaining - (ulong)decoded);
                return;
            }
        }

        Produced(new ReadOnlySpan<byte>(dst + written, decoded), _hashedInPlace);
    }

    /// <summary>Whether <see cref="ProducedInPlace"/> hands a block decoded at <paramref name="written"/> to the helper.</summary>
    private bool HelperHashes(int written, int capacity) =>
        _degree > 1 && (_parallelHash is { Active: true } || capacity - written >= ParallelHashMin);

    /// <summary>
    /// Starts an LZ4 frame whose header <paramref name="rest"/> holds whole and valid, read where it is;
    /// false, having changed nothing, for anything else: another kind of frame, a header cut short or
    /// refused.
    /// </summary>
    private bool TryHeaderInPlace(ReadOnlySpan<byte> rest)
    {
        if (rest.Length < MinHeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(rest) != Magic)
        {
            return false;
        }

        // Frames that follow one another most often have the same header: once valid, always valid.
        ulong header = rest.Length >= sizeof(ulong) ? BinaryPrimitives.ReadUInt64LittleEndian(rest) & ShortestHeader : 0;
        if (header == _knownHeader && header != 0)
        {
            StartContent();
            _knownHeader = header;
            BeginFrame();
            return true;
        }

        byte flg = rest[4];
        int length = HeaderLength(flg);
        if (CheckFlags(flg) != Lz4Error.None
            || rest.Length < length
            || Lz4FrameFormat.Decode(rest[..length], out Lz4FrameInfo info) != Lz4Error.None)
        {
            return false;
        }

        StartContent();
        _info = info;
        _knownHeader = length == MinHeaderSize ? header : 0;
        BeginFrame();
        return true;
    }

    /// <summary>The frame <see cref="_info"/> describes, its header read: its blocks next.</summary>
    private void BeginFrame()
    {
        _hasInfo = true;
        _maxBlockSize = BlockSize((int)_info.BlockSize);
        _linked = !_info.IndependentBlocks;
        _blockChecksum = _info.BlockChecksum;
        _contentChecksum = _info.ContentChecksum;

        // lz4 reads a declared size of zero as no size at all.
        _checkSize = _info.ContentSize is > 0;
        _remaining = _info.ContentSize ?? 0;
        if (_contentChecksum)
        {
            _contentHash.Reset();
        }

        // The dictionary is the content before the frame's: read where it is, and copied into the window
        // only once the window serves (DecodeBlock, SyncHistory).
        _dictionaryPending = _linked && _dictionary is not null;
        _stage = Stage.BlockHeader;
    }

    /// <summary>
    /// Four bytes of the stream, little-endian: read where they are when the source holds them all,
    /// otherwise gathered across calls. False until they are all there.
    /// </summary>
    private bool TryReadWord(ReadOnlySpan<byte> source, ref int consumed, out uint value)
    {
        if (_smallLength == 0 && source.Length - consumed >= 4)
        {
            value = BinaryPrimitives.ReadUInt32LittleEndian(source[consumed..]);
            consumed += 4;
            return true;
        }

        if (!Gather(source, ref consumed, _small, ref _smallLength, 4))
        {
            value = 0;
            return false;
        }

        _smallLength = 0;
        value = BinaryPrimitives.ReadUInt32LittleEndian(_small);
        return true;
    }

    /// <summary>
    /// Copies bytes into <paramref name="buffer"/> from <paramref name="length"/> up to
    /// <paramref name="target"/>; true once they are all there.
    /// </summary>
    private static bool Gather(ReadOnlySpan<byte> source, ref int consumed, byte[] buffer, ref int length, int target)
    {
        int take = Math.Min(target - length, source.Length - consumed);
        if (take > 0)
        {
            source.Slice(consumed, take).CopyTo(buffer.AsSpan(length));
            consumed += take;
            length += take;
        }

        return length >= target;
    }

    /// <summary>
    /// Decodes a block into the destination when its content fits there, otherwise into the window,
    /// where it waits to be given out (<see cref="_pendingStart"/>). The bytes decoded, or -1.
    /// </summary>
    private int DecodeBlock(ReadOnlySpan<byte> block, byte* dst, int capacity, int written)
    {
        int room = capacity - written;
        int maxBlock = _maxBlockSize;
        bool fits = room >= maxBlock || (_checkSize && _remaining <= (ulong)room);
        _hashedInPlace = 0;
        fixed (byte* src = block)
        {
            if (fits)
            {
                // The content checksum on this thread, at a stripe's end: the block decoder takes the
                // block's stripes as it writes them, where they cost a fraction of a pass of their own.
                bool hash = _contentChecksum && _verifyContentChecksum && Vector128.IsHardwareAccelerated
                    && !HelperHashes(written, capacity) && _contentHash.AtStripe;
                int direct = DecodeInto(src, block.Length, dst, written, Math.Min(room, maxBlock), hash);
                if (direct >= 0 || room >= maxBlock)
                {
                    return direct;
                }

                // Less room than a block: the window has it all, and judges the block as lz4 would.
            }

            if (_linked)
            {
                SyncHistory(dst, written, _delivered);
                MaterializeDictionary();
            }

            // Room for what the block can decode to: its block size, or less for a short block, which
            // cannot reach past it either way. The same verdict as with a whole block's room.
            int bound = DecodedBound(block.Length);
            EnsureWindow(bound);
            int position = 0;
            if (_linked)
            {
                position = _histEnd;
                if (position + bound > _window.Length)
                {
                    // Back to the start, the history moved before it.
                    int keep = Math.Min(_histLength, HistorySize);
                    _window.AsSpan(_histEnd - keep, keep).CopyTo(_window);
                    HistoryMoved += keep;
                    _histEnd = keep;
                    _histLength = keep;
                    position = keep;
                }
            }

            int decoded;
            fixed (byte* window = _window)
            {
                byte* output = window + position;
                decoded = _linked
                    ? (int)Lz4Decoder.Decode(src, block.Length, output, bound, output - _histLength, null, 0)
                    : DecodeIndependent(src, block.Length, output, bound);
            }

            if (decoded < 0)
            {
                return decoded;
            }

            _pendingStart = position;
            _pendingEnd = position + decoded;
            if (_linked)
            {
                _histEnd = position + decoded;
                _histLength += decoded;
                _windowContentEnd += (ulong)decoded;
            }

            return decoded;
        }
    }

    /// <summary>
    /// A block decoded into the destination at <paramref name="written"/>, from the content before it;
    /// with <paramref name="hash"/>, its stripes into the content checksum where nothing precedes it
    /// outside the destination (<see cref="DecodeHashing"/>).
    /// </summary>
    private int DecodeInto(byte* src, int length, byte* dst, int written, int capacity, bool hash)
    {
        byte* output = dst + written;
        if (!_linked)
        {
            return _dictionary is null || _legacy
                ? DecodeHashing(src, length, output, capacity, output, hash)
                : DecodeIndependent(src, length, output, capacity);
        }

        // The content before the destination, in the window: as much as the destination lacks of 64 KiB.
        int extLength = 0;
        byte* ext = null;
        if (_dictionaryPending)
        {
            // No content of the frame before this call's: the dictionary, where it is, before the destination.
            Debug.Assert(_windowContentEnd == 0 && _delivered == 0, "the frame's content is all in the destination");
            extLength = Math.Min(_dictionary!.Length, HistorySize - written);
            if (extLength > 0)
            {
                fixed (byte* dictionary = _dictionary)
                {
                    return (int)Lz4Decoder.Decode(src, length, output, capacity, dst, dictionary + _dictionary.Length - extLength, extLength);
                }
            }
        }
        else if (written < HistorySize && _window.Length != 0)
        {
            ulong delivered = _delivered;
            int behind = (int)(_windowContentEnd - delivered);
            int available = _histLength - behind;
            extLength = Math.Min(available, HistorySize - written);
            if (extLength > 0)
            {
                fixed (byte* window = _window)
                {
                    ext = window + _histEnd - behind - extLength;
                    return (int)Lz4Decoder.Decode(src, length, output, capacity, dst, ext, extLength);
                }
            }
        }

        return DecodeHashing(src, length, output, capacity, dst, hash);
    }

    /// <summary>
    /// A block whose matches reach back to <paramref name="prefixStart"/> at most, decoded at
    /// <paramref name="output"/>; with <paramref name="hash"/>, its stripes taken into the content
    /// checksum as it decodes (<see cref="Lz4Decoder.DecodeHashing"/>), the bytes they cover in
    /// <see cref="_hashedInPlace"/>, and only once the block is decoded.
    /// </summary>
    private int DecodeHashing(byte* src, int length, byte* output, int capacity, byte* prefixStart, bool hash)
    {
        if (!hash)
        {
            return (int)Lz4Decoder.Decode(src, length, output, capacity, prefixStart, null, 0);
        }

        Vector128<uint> accumulators = _contentHash.Accumulators;
        nint decoded = Lz4Decoder.DecodeHashing(src, length, output, capacity, prefixStart, ref accumulators, out nint hashed);
        if (decoded >= 0)
        {
            Debug.Assert(hashed >= 0 && hashed <= decoded, "the stripes lie in the block's content");
            _contentHash.AppendStripes(accumulators, (int)hashed);
            _hashedInPlace = (int)hashed;
        }

        return (int)decoded;
    }

    /// <summary>A block that decodes on its own, from the dictionary if there is one.</summary>
    private int DecodeIndependent(byte* src, int length, byte* output, int capacity)
    {
        if (_dictionary is null || _legacy)
        {
            return (int)Lz4Decoder.Decode(src, length, output, capacity);
        }

        fixed (byte* dictionary = _dictionary)
        {
            return (int)Lz4Decoder.Decode(src, length, output, capacity, output, dictionary, _dictionary.Length);
        }
    }

    /// <summary>
    /// Brings the window's history up to the content written so far, <paramref name="written"/> bytes
    /// into the destination after <paramref name="startDelivered"/> bytes given out before: the last
    /// 64 KiB of it, which the next linked block may reach into. What a call adds goes after the
    /// history while the window has room, and the history moves back to the window's start only once
    /// it is full: about a byte moved for each byte given out, where moving it at every call cost
    /// 64 KiB a call to a reader of small pieces of blocks stored as they are.
    /// </summary>
    private void SyncHistory(byte* dst, int written, ulong startDelivered)
    {
        ulong position = startDelivered + (ulong)written;
        if (_windowContentEnd == position)
        {
            return;
        }

        // The dictionary into the window first, unless the content written puts it out of reach.
        if (_dictionaryPending && position >= HistorySize)
        {
            _dictionaryPending = false;
        }

        MaterializeDictionary();
        EnsureWindow(0);
        int gap = (int)(position - _windowContentEnd);
        if (gap >= HistorySize)
        {
            // SAFETY: the content past the window's is all in the destination, this call's.
            Bounds.Within(dst + written - HistorySize, HistorySize, dst, dst + written);
            new ReadOnlySpan<byte>(dst + written - HistorySize, HistorySize).CopyTo(_window);
            _histEnd = HistorySize;
            _histLength = HistorySize;
        }
        else if (_histEnd + gap <= _window.Length)
        {
            // After the history, while the window has room: nothing past it waits to be given out.
            Bounds.Within(dst + written - gap, gap, dst, dst + written);
            new ReadOnlySpan<byte>(dst + written - gap, gap).CopyTo(_window.AsSpan(_histEnd));
            _histEnd += gap;
            _histLength += gap;
        }
        else
        {
            int keep = Math.Min(_histLength, HistorySize - gap);
            _window.AsSpan(_histEnd - keep, keep).CopyTo(_window);
            HistoryMoved += keep;
            Bounds.Within(dst + written - gap, gap, dst, dst + written);
            new ReadOnlySpan<byte>(dst + written - gap, gap).CopyTo(_window.AsSpan(keep));
            _histEnd = keep + gap;
            _histLength = keep + gap;
        }

        _windowContentEnd = position;
    }

    /// <summary>The dictionary, while pending, copied into the window as the history before the frame's content.</summary>
    private void MaterializeDictionary()
    {
        if (_dictionaryPending)
        {
            EnsureWindow(0);
            _dictionary!.CopyTo(_window, 0);
            _histEnd = _dictionary.Length;
            _histLength = _dictionary.Length;
            _dictionaryPending = false;
        }
    }

    /// <summary>
    /// A window for <paramref name="content"/> bytes of a block and 128 KiB of history before them, as
    /// lz4frame's <c>tmpOutBuffer</c>, whose room is a whole block: grown as the blocks need it, to a
    /// block and 128 KiB at most, so that a frame that declares 4 MiB blocks and sends small ones holds
    /// what they decode to.
    /// </summary>
    private void EnsureWindow(int content)
    {
        int size = content + (2 * HistorySize);
        if (_window.Length < size)
        {
            int grown = (int)Math.Min(_maxBlockSize + (2L * HistorySize), Math.Max(size, 2L * _window.Length));
            byte[] window = GC.AllocateUninitializedArray<byte>(grown);
            _window.AsSpan(0, _histEnd).CopyTo(window);
            _window = window;
        }
    }

    /// <summary>
    /// The most a block of <paramref name="length"/> compressed bytes decodes to, its block size at
    /// most: a byte of a block gives 255 bytes of content at most (a length byte of 255), whatever the
    /// block holds, valid or not.
    /// </summary>
    private int DecodedBound(int length) => (int)Math.Min(_maxBlockSize, 255L * length);
}
