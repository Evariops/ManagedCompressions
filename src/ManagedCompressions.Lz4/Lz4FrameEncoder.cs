using System;
using System.Buffers;
using System.Diagnostics;
using ManagedCompressions.Internal;
using ManagedCompressions.Lz4.Internal;

namespace ManagedCompressions.Lz4;

/// <summary>
/// Compresses LZ4 frames as their content arrives: the bytes lz4 1.12.0's lz4frame writes
/// (<c>LZ4F_compressBegin</c>, <c>LZ4F_compressUpdate</c>, <c>LZ4F_flush</c>, <c>LZ4F_compressEnd</c>)
/// for the same calls, each call's source one update. Shaped as ManagedCompressions.Zstd's
/// <c>ZstdEncoder</c>.
/// </summary>
/// <remarks>
/// <para>
/// Where a call's output does not fit in its destination, it waits in the encoder, and the next calls
/// hand it out before taking more input: the bytes never depend on the destinations' sizes, but for a
/// source of nearly 2 GiB, whose output might not wait in one array (see <see cref="Compress"/>). A
/// destination of <see cref="GetMaxCompressedLength"/> for the call's source always holds it.
/// </para>
/// <para>
/// Like an lz4frame context reused from frame to frame, the encoder keeps its compressor's state across
/// frames, and like lz4's, no block reaches what that state holds of earlier frames: each frame is the
/// frame a new encoder writes, whatever the encoder wrote before.
/// <see cref="Lz4FrameCompressor"/> writes <c>LZ4F_compressFrame</c>'s one-shot frames.
/// </para>
/// <para>An encoder is not thread-safe. Once warm, it allocates nothing.</para>
/// </remarks>
public sealed unsafe class Lz4FrameEncoder : IPooledCodec
{
    private const ulong Unknown = ulong.MaxValue;

    /// <summary>The source each update takes when a call's output could not wait in one array: blocks of any size, whole.</summary>
    private const int LargeSourcePiece = 1 << 26;

    private readonly Lz4FrameCompressionOptions _options;
    private readonly byte[] _dictionary;
    private readonly Lz4FrameWriter _writer = new();

    private bool _begun;

    /// <summary>
    /// Why every call is refused until <see cref="Reset"/>, if they are. <see cref="Refusal.Threw"/> for the
    /// time of each call: one that throws leaves it.
    /// </summary>
    private Refusal _refusal;

    /// <summary>A frame ended with output still waiting: the next final call with no source hands it out, and begins nothing.</summary>
    private bool _endWaits;
    private ulong _pledged = Unknown;

    /// <summary>Output that did not fit in a destination, from <see cref="_outStart"/> to <see cref="_outEnd"/>.</summary>
    private byte[] _out = [];
    private int _outStart;
    private int _outEnd;

    private enum Refusal
    {
        None,

        /// <summary>The content was not of the size pledged.</summary>
        ContentSize,

        /// <summary>A call threw, an allocation having failed: some of the frame is lost, or was written and not counted.</summary>
        Threw,
    }

    /// <summary>Creates an encoder at <paramref name="level"/>, lz4frame's other preferences at their defaults.</summary>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public Lz4FrameEncoder(int level = 0)
        : this(new Lz4FrameCompressionOptions { Level = level })
    {
    }

    /// <summary>Creates an encoder with <paramref name="options"/>, read once: later changes to them do not reach it.</summary>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public Lz4FrameEncoder(Lz4FrameCompressionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Platform.Require();
        _options = options.Clone();
        _dictionary = Lz4FrameWriter.DictionaryTail(options.Dictionary);
        _options.Dictionary = default;
    }

    /// <summary>
    /// Pledges the size of the next frame's content, which the header then carries when
    /// <see cref="Lz4FrameCompressionOptions.WriteContentSize"/> asks for it: a content of another
    /// size ends the frame with <see cref="OperationStatus.InvalidData"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">A frame has begun.</exception>
    public void SetSourceLength(long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (_begun)
        {
            throw new InvalidOperationException("The source length is set before a frame begins.");
        }

        _pledged = (ulong)length;
    }

    /// <summary>
    /// The room in which a call with <paramref name="inputLength"/> bytes of source writes all its
    /// output, the frame's header and end included, whatever input the encoder holds from earlier calls:
    /// lz4frame's <c>LZ4F_compressBound</c>, which counts a block short of a byte as held, and a header;
    /// with the output that waits from a call given less room, if any.
    /// </summary>
    /// <remarks>
    /// Without autoFlush, the encoder holds up to a block short of a byte between calls, which the next
    /// call completes and writes: a call's output is that input's and its own. The bound counts the most
    /// it may hold, so that a destination of this size for a call's source holds that call's output
    /// whichever calls came before: one size, from the largest source, does for all of them.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="inputLength"/> is negative, or its bound exceeds <see cref="long.MaxValue"/>.</exception>
    public long GetMaxCompressedLength(long inputLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(inputLength);
        long blockSize = 1L << (8 + (2 * (int)_options.BlockSize));
        long blockCrc = _options.BlockChecksum ? 4 : 0;
        long held = _options.AutoFlush ? 0 : blockSize - 1;
        Int128 blocks = (((Int128)held + inputLength) / blockSize) + 1;
        Int128 bound = Lz4FrameWriter.MaxHeader + (blocks * (blockSize + 4 + blockCrc)) + 8 + (_outEnd - _outStart);
        return Lz4FrameWriter.Bounded(bound, inputLength, nameof(inputLength));
    }

    /// <summary>The memory the encoder holds on to, roughly.</summary>
    internal long RetainedBytes => _writer.RetainedBytes + _out.Length;

    long IPooledCodec.RetainedBytes => RetainedBytes;

    /// <summary>Lets go of the output held for a destination too small, when it grew past <paramref name="limit"/> with a large call.</summary>
    void IPooledCodec.Trim(long limit)
    {
        if (_out.Length > limit)
        {
            _out = [];
        }
    }

    /// <summary>A reset that also lets the compressor's state go, for the encoder's next stream from the pool.</summary>
    void IPooledCodec.Reset()
    {
        Reset();
        _writer.Fresh();
    }

    /// <summary>
    /// Forgets the frame in progress, its pledged size and any refusal, that of a call that threw included:
    /// the next call begins a new frame, the frame a new encoder writes. The compressor's state is kept, as
    /// lz4frame keeps it.
    /// </summary>
    public void Reset()
    {
        _begun = false;
        _refusal = Refusal.None;
        _pledged = Unknown;
        _outStart = 0;
        _outEnd = 0;
        _endWaits = false;
    }

    /// <summary>
    /// Compresses <paramref name="source"/> into <paramref name="destination"/>, as one
    /// <c>LZ4F_compressUpdate</c>: whole blocks compressed, the rest gathered until a block fills, or
    /// <paramref name="isFinalBlock"/> ends the frame.
    /// </summary>
    /// <param name="source">The content's next bytes. An empty source that is not final hands out the output that waits, if any, and does nothing else.</param>
    /// <param name="destination">Where the frame's next bytes go.</param>
    /// <param name="bytesConsumed">
    /// The bytes of <paramref name="source"/> taken: all of it, or none while earlier output waits. A
    /// source of nearly 2 GiB, whose output might not wait in one array, may be taken in part: given a
    /// destination smaller than <see cref="GetMaxCompressedLength"/> says, it is compressed as several
    /// updates of 64 MiB, until one leaves output waiting.
    /// </param>
    /// <param name="bytesWritten">The bytes written to <paramref name="destination"/>.</param>
    /// <param name="isFinalBlock">Whether the source ends the frame: the frame is then written to its end.</param>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> when the source is taken and no output waits, and with
    /// <paramref name="isFinalBlock"/> the frame written to its end: the next call begins another.
    /// <see cref="OperationStatus.DestinationTooSmall"/> when output waits: call again, with the rest
    /// of the source if it was not taken. <see cref="OperationStatus.InvalidData"/> when the content
    /// differs from the size pledged (<see cref="SetSourceLength"/>): every call is then refused until
    /// <see cref="Reset"/>.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// An earlier call threw, for want of memory, and the frame it was writing is lost: <see cref="Reset"/>
    /// begins another.
    /// </exception>
    public OperationStatus Compress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten, bool isFinalBlock)
    {
        bytesConsumed = 0;
        bytesWritten = 0;
        if (_refusal != Refusal.None)
        {
            return Refuse();
        }

        _refusal = Refusal.Threw;
        OperationStatus status = Run(source, destination, ref bytesConsumed, ref bytesWritten, isFinalBlock);
        _refusal = status == OperationStatus.InvalidData ? Refusal.ContentSize : Refusal.None;
        return status;
    }

    private OperationStatus Refuse() => _refusal == Refusal.ContentSize
        ? OperationStatus.InvalidData
        : throw new InvalidOperationException("An earlier call threw while compressing: its frame is lost, and the encoder goes no further until a reset.");

    /// <summary><see cref="Compress"/>, for an encoder that refuses nothing; the counts are zero.</summary>
    private OperationStatus Run(ReadOnlySpan<byte> source, Span<byte> destination, ref int bytesConsumed, ref int bytesWritten, bool isFinalBlock)
    {
        // The output that waits goes out first, whatever the call: Done promises that none waits.
        if (!Drain(destination, ref bytesWritten))
        {
            return OperationStatus.DestinationTooSmall;
        }

        if (_endWaits)
        {
            // The end of the last frame, handed out: a final call with no source asked for it.
            _endWaits = false;
            if (source.IsEmpty && isFinalBlock)
            {
                return OperationStatus.Done;
            }
        }

        if (source.IsEmpty && !isFinalBlock)
        {
            return OperationStatus.Done;
        }

        Span<byte> rest = destination[bytesWritten..];
        long need = (_begun ? 0 : Lz4FrameWriter.MaxHeader) + Bound(source.Length, isFinalBlock);
        bool direct = rest.Length >= need;
        if (!direct)
        {
            if (need > Array.MaxLength)
            {
                return CompressInPieces(source, destination, ref bytesConsumed, ref bytesWritten, isFinalBlock);
            }

            EnsureOut((int)need);
        }

        int written;
        fixed (byte* src = source)
        fixed (byte* dst0 = rest)
        fixed (byte* buffer = _out)
        {
            byte* dst = direct ? dst0 : buffer;
            byte* p = dst;
            if (!_begun)
            {
                // A first call that ends the frame knows the content's size.
                ulong size = _pledged != Unknown ? _pledged : isFinalBlock ? (ulong)source.Length : Unknown;
                if (_pledged == Unknown && isFinalBlock)
                {
                    _pledged = size;
                }

                p += Begin(p, _options.WriteContentSize && size != Unknown ? size : 0);
            }

            if (!source.IsEmpty)
            {
                p += _writer.Update(p, src, source.Length, stableSrc: false);
            }

            if (isFinalBlock)
            {
                if (_pledged != Unknown && _pledged != _writer.TotalIn)
                {
                    _begun = false;
                    return OperationStatus.InvalidData;
                }

                int end = _writer.End(p);
                p += end;
                _begun = false;
                _pledged = Unknown;
            }

            written = (int)(p - dst);
            Debug.Assert(written <= need, "the call writes within its bound, which the destination or the buffer holds");
        }

        bytesConsumed = source.Length;
        if (direct)
        {
            bytesWritten += written;
            return OperationStatus.Done;
        }

        _outStart = 0;
        _outEnd = written;
        if (Drain(destination, ref bytesWritten))
        {
            return OperationStatus.Done;
        }

        _endWaits = isFinalBlock;
        return OperationStatus.DestinationTooSmall;
    }

    /// <summary>
    /// <see cref="Compress"/> for a source whose output could be larger than the array it would wait in:
    /// as many updates as leave none waiting, the last ending the frame if <paramref name="isFinalBlock"/>.
    /// </summary>
    private OperationStatus CompressInPieces(ReadOnlySpan<byte> source, Span<byte> destination, ref int bytesConsumed, ref int bytesWritten, bool isFinalBlock)
    {
        if (isFinalBlock && !_begun && _pledged == Unknown && _options.WriteContentSize)
        {
            // A first call that ends the frame knows the content's size, which the first piece does not.
            _pledged = (ulong)source.Length;
        }

        OperationStatus status;
        do
        {
            int length = Math.Min(source.Length - bytesConsumed, LargeSourcePiece);
            bool last = length == source.Length - bytesConsumed;
            int consumed = 0;
            int written = 0;
            status = Run(source.Slice(bytesConsumed, length), destination[bytesWritten..], ref consumed, ref written, isFinalBlock && last);
            bytesConsumed += consumed;
            bytesWritten += written;
        }
        while (status == OperationStatus.Done && bytesConsumed < source.Length);

        return status;
    }

    /// <summary>
    /// Compresses the input gathered so far as a block, without ending the frame: <c>LZ4F_flush</c>.
    /// </summary>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> when nothing waits; <see cref="OperationStatus.DestinationTooSmall"/>
    /// when the destination filled first: flush again. <see cref="OperationStatus.InvalidData"/> after a refusal.
    /// </returns>
    /// <exception cref="InvalidOperationException">As <see cref="Compress"/>: an earlier call threw.</exception>
    public OperationStatus Flush(Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        if (_refusal != Refusal.None)
        {
            return Refuse();
        }

        _refusal = Refusal.Threw;
        OperationStatus status = RunFlush(destination, ref bytesWritten);
        _refusal = Refusal.None;
        return status;
    }

    /// <summary><see cref="Flush"/>, for an encoder that refuses nothing.</summary>
    private OperationStatus RunFlush(Span<byte> destination, ref int bytesWritten)
    {
        if (!Drain(destination, ref bytesWritten))
        {
            return OperationStatus.DestinationTooSmall;
        }

        // The end of the last frame, if it waited, is handed out: a final call after begins a new frame.
        _endWaits = false;
        if (!_begun)
        {
            return OperationStatus.Done;
        }

        EnsureOut(_writer.MaxBlockSize + 16);
        fixed (byte* buffer = _out)
        {
            _outStart = 0;
            _outEnd = _writer.Flush(buffer);
        }

        return Drain(destination, ref bytesWritten) ? OperationStatus.Done : OperationStatus.DestinationTooSmall;
    }

    private int Begin(byte* dst, ulong contentSize)
    {
        Lz4FrameCompressionOptions o = _options;
        int length = _writer.Begin(dst, o.Level, o.BlockSize, o.IndependentBlocks, o.BlockChecksum, o.ContentChecksum, o.AutoFlush, o.FavorDecompressionSpeed, contentSize, o.DictionaryId, _dictionary);
        _begun = true;
        return length;
    }

    /// <summary>
    /// The most a call writes for <paramref name="length"/> bytes, its header aside: the blocks the input
    /// buffered and the source complete, each its size at most (a block lz4 cannot shrink is stored),
    /// with its block header and checksum; the rest as a block too with autoFlush or at the end; at the
    /// end, the end mark and the content checksum. A small message fits a small destination this way,
    /// and is written there directly.
    /// </summary>
    private long Bound(long length, bool isFinalBlock)
    {
        long blockSize = 1L << (8 + (2 * (int)_options.BlockSize));
        long blockExtra = 4 + (_options.BlockChecksum ? 4 : 0);
        long total = (_begun ? _writer.Buffered : 0) + length;
        long bound = total / blockSize * (blockSize + blockExtra);
        long rest = total % blockSize;
        if (rest > 0 && (isFinalBlock || _options.AutoFlush))
        {
            bound += rest + blockExtra;
        }

        return bound + (isFinalBlock ? 8 : 0);
    }

    private void EnsureOut(int need)
    {
        if (_out.Length < need)
        {
            _out = GC.AllocateUninitializedArray<byte>(need);
        }
    }

    /// <summary>Hands out the output that waits; true once none does.</summary>
    private bool Drain(Span<byte> destination, ref int written)
    {
        int length = Math.Min(_outEnd - _outStart, destination.Length - written);
        if (length > 0)
        {
            _out.AsSpan(_outStart, length).CopyTo(destination[written..]);
            _outStart += length;
            written += length;
        }

        return _outStart == _outEnd;
    }
}
