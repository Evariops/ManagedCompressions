using System;
using System.Buffers;
using ManagedCompressions.Internal;
using ManagedCompressions.Xz.Internal;

namespace ManagedCompressions.Xz;

/// <summary>
/// Compresses into <c>.xz</c> files in fully managed code, the bytes liblzma 5.8.5 writes:
/// <see cref="Compress"/> those of <c>lzma_stream_buffer_encode</c>, one block with both sizes in its
/// header; <see cref="CompressAsync"/> those of <c>lzma_stream_encoder_mt</c>, blocks of
/// <see cref="BlockSize"/> compressed on several threads.
/// </summary>
/// <remarks>
/// An instance keeps its window, hash tables and probabilities from one call to the next: a warm
/// compressor allocates nothing in <see cref="Compress"/>, but for a source past the dictionary (and
/// 1 MiB) with filters, whose filtered copy it rents from the shared array pool for the call rather than
/// keep. It is not thread-safe: use one per thread.
/// </remarks>
public sealed partial class XzCompressor
{
    private readonly Lzma2Encoder _encoder = new();
    private readonly LzmaEncoderOptions _options;
    private readonly int _check;
    private readonly XzFilter[] _filters;
    private readonly long _blockSize;

    /// <summary>
    /// The content through the filters, when there are any: grown up to <see cref="KeptFilteredLength"/>
    /// and kept, as the window is; a larger content's goes through a buffer of the shared array pool for
    /// the call alone, rather than stay with the compressor at the size of the largest source.
    /// </summary>
    private byte[] _filtered = [];

    /// <summary>The most of <see cref="_filtered"/> the compressor keeps: 1 MiB, or the dictionary when larger, a window's worth.</summary>
    private int KeptFilteredLength => (int)Math.Max(1u << 20, _options.DictSize);

    /// <summary>Creates a compressor at <paramref name="preset"/>, 0 to 9, with a CRC64 check.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="preset"/> is not 0 to 9.</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public XzCompressor(int preset = 6)
        : this(new XzCompressionOptions { Preset = preset })
    {
    }

    /// <summary>Creates a compressor with <paramref name="options"/>, which are read once, here.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">The LZMA2 options set <c>lc + lp</c> over 4, or more than three filters come before LZMA2.</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public XzCompressor(XzCompressionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Platform.Require();
        _options = options.EncoderOptions();
        _check = (int)options.Check;
        _filters = options.FilterChain();
        _blockSize = options.BlockSize ?? XzCompressionOptions.DefaultBlockSize(_options.DictSize);
    }

    /// <summary>A compressor for the blocks of <see cref="CompressAsync"/>, with the settings of <paramref name="owner"/>.</summary>
    private XzCompressor(XzCompressor owner)
    {
        _options = owner._options;
        _check = owner._check;
        _filters = owner._filters;
        _blockSize = owner._blockSize;
    }

    /// <summary>
    /// The size of the blocks <see cref="CompressAsync"/> cuts the content into:
    /// <see cref="XzCompressionOptions.BlockSize"/>, or liblzma's <c>lzma_mt_block_size</c>, three
    /// times the dictionary and at least 1 MiB, here at most <see cref="XzCompressionOptions.MaxBlockSize"/>.
    /// </summary>
    public long BlockSize => _blockSize;

    /// <summary>
    /// The largest file <see cref="Compress"/> writes for an input of <paramref name="length"/> bytes:
    /// <c>lzma_stream_buffer_bound</c>.
    /// </summary>
    /// <remarks>
    /// The bound of a file of one block, <see cref="Compress"/>'s alone. <see cref="CompressAsync"/> writes
    /// a header, a check and an index record for each block of <see cref="BlockSize"/>: content that does
    /// not compress may then take more than this, and be refused. Its bound, and that of an
    /// <see cref="XzEncoder"/> with a block size, is <see cref="GetMaxCompressedLength(long, long)"/>.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="length"/> is negative, or too large for a bound, where liblzma's is 0: LZMA2's
    /// bound past <c>COMPRESSED_SIZE_MAX</c>, or the file's past <see cref="long.MaxValue"/>.
    /// </exception>
    public static long GetMaxCompressedLength(long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return Bounded(XzWriter.BlockBound((Int128)length) + (2 * XzFormat.StreamHeaderSize) + IndexBound, length, length);
    }

    /// <summary>The most a one-record index takes: stream_buffer_encoder's <c>INDEX_BOUND</c>.</summary>
    private const int IndexBound = (1 + 1 + (2 * XzFormat.VliBytesMax) + 4 + 3) & ~3;

    /// <summary>The memory the compressor holds on to, roughly.</summary>
    internal long RetainedBytes => _encoder.RetainedBytes + _filtered.Length;

    /// <summary>Compresses <paramref name="source"/> into the start of <paramref name="destination"/>, a whole <c>.xz</c> file.</summary>
    /// <param name="source">The content.</param>
    /// <param name="destination">Where the file goes: <see cref="GetMaxCompressedLength(long)"/> bytes always hold it.</param>
    /// <param name="bytesConsumed">The source's length, once compressed; otherwise 0.</param>
    /// <param name="bytesWritten">The file's size, once compressed; otherwise 0.</param>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> once the file is written;
    /// <see cref="OperationStatus.DestinationTooSmall"/> when it does not fit; the destination may then
    /// hold a part of it, which <paramref name="bytesWritten"/> does not count.
    /// </returns>
    public OperationStatus Compress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten)
    {
        bytesConsumed = 0;
        bytesWritten = 0;
        int written = Encode(source, destination);
        if (written < 0)
        {
            return OperationStatus.DestinationTooSmall;
        }

        bytesConsumed = source.Length;
        bytesWritten = written;
        return OperationStatus.Done;
    }

    /// <summary>The file's bytes, or -1 when they do not fit.</summary>
    private int Encode(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        if (destination.Length < 2 * XzFormat.StreamHeaderSize)
        {
            return -1;
        }

        XzWriter.WriteStreamHeader(destination, _check);
        int pos = XzFormat.StreamHeaderSize;
        BlockRecord record = default;
        if (source.Length > 0)
        {
            int block = EncodeBlock(source, destination[pos..], out ulong unpadded);
            if (block < 0)
            {
                return -1;
            }

            pos += block;
            record = new BlockRecord(unpadded, (ulong)source.Length);
        }

        // The index, none or one record, then the footer.
        ReadOnlySpan<BlockRecord> records = source.Length > 0 ? new ReadOnlySpan<BlockRecord>(in record) : [];
        if (destination.Length - pos < XzWriter.TrailerSize(records))
        {
            return -1;
        }

        return pos + XzWriter.WriteTrailer(destination[pos..], records, _check);
    }

    /// <summary>
    /// The block, as <c>lzma_block_buffer_encode</c> writes it: its header sized for LZMA2's bound, the
    /// data through the filters and LZMA2, or the content in stored chunks, LZMA2 alone in the header,
    /// when that would not fit the bound; padding, check. The block's bytes, or -1 when they do not fit.
    /// </summary>
    private int EncodeBlock(ReadOnlySpan<byte> source, Span<byte> destination, out ulong unpadded)
    {
        unpadded = 0;
        int checkSize = XzFormat.CheckSizes[_check];
        long bound = XzWriter.Lzma2Bound(source.Length);
        int headerSize = XzWriter.BlockHeaderSize((ulong)bound, (ulong)source.Length, _filters);
        int available = destination.Length - checkSize;
        if (available <= headerSize)
        {
            return -1;
        }

        // The LZMA2 data, held to the bound: past it, stored chunks are written instead.
        int dataLimit = (int)Math.Min(bound, available - headerSize);
        int outPos = 0;
        ReadOnlySpan<XzFilter> filters = _filters;
        byte properties = Lzma2Encoder.PropertiesByte(_options.DictSize);
        if (!EncodeData(source, destination.Slice(headerSize, dataLimit), ref outPos))
        {
            headerSize = XzWriter.BlockHeaderSize((ulong)bound, (ulong)source.Length, []);
            if (bound > available - headerSize)
            {
                return -1;
            }

            outPos = XzWriter.WriteStored(source, destination.Slice(headerSize, (int)bound));
            filters = [];
            properties = 0;
        }

        return EndBlock(source, destination, headerSize, outPos, (ulong)outPos, (ulong)source.Length, filters, properties, out unpadded);
    }

    /// <summary>
    /// The content through the filters, from the first to the last, then LZMA2 with <c>LZMA_FINISH</c>,
    /// into <paramref name="data"/> from <paramref name="outPos"/>: false when it does not fit.
    /// </summary>
    private bool EncodeData(ReadOnlySpan<byte> source, Span<byte> data, ref int outPos)
    {
        ReadOnlySpan<byte> input = source;
        byte[]? rented = null;
        try
        {
            if (_filters.Length > 0)
            {
                Span<byte> filtered;
                if (source.Length > KeptFilteredLength)
                {
                    rented = ArrayPool<byte>.Shared.Rent(source.Length);
                    filtered = rented.AsSpan(0, source.Length);
                }
                else
                {
                    if (_filtered.Length < source.Length)
                    {
                        _filtered = GC.AllocateUninitializedArray<byte>(source.Length);
                    }

                    filtered = _filtered.AsSpan(0, source.Length);
                }

                source.CopyTo(filtered);
                foreach (XzFilter filter in _filters)
                {
                    if (filter.Id == FilterId.Delta)
                    {
                        DeltaEncoder.Encode(filtered, (int)filter.Value);
                    }
                    else
                    {
                        new BranchFilter(filter.Id, filter.Value).Encode(filtered);
                    }
                }

                input = filtered;
            }

            // The window held to the content, which it then never moves past.
            if (!_encoder.Start(_options, (uint)Math.Min((long)source.Length + 1, uint.MaxValue)))
            {
                throw new ArgumentException("The LZMA2 options are invalid.");
            }

            int inPos = 0;
            return _encoder.Code(input, ref inPos, data, ref outPos, LzWindow.ActionFinish);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>
    /// The block's header, at the start of <paramref name="destination"/>, over <paramref name="headerSize"/>
    /// bytes, with the sizes given; then, after the <paramref name="dataSize"/> bytes of data, its padding
    /// and the check of <paramref name="source"/>. The block's bytes, or -1 when they do not fit.
    /// </summary>
    private int EndBlock(
        ReadOnlySpan<byte> source, Span<byte> destination, int headerSize, int dataSize, ulong compressed, ulong uncompressed, ReadOnlySpan<XzFilter> filters,
        byte properties, out ulong unpadded)
    {
        unpadded = 0;
        int checkSize = XzFormat.CheckSizes[_check];
        int padding = (4 - (dataSize & 3)) & 3;
        if (headerSize + dataSize + padding + checkSize > destination.Length)
        {
            return -1;
        }

        XzWriter.WriteBlockHeader(destination[..headerSize], compressed, uncompressed, filters, properties);
        int pos = headerSize + dataSize;
        destination.Slice(pos, padding).Clear();
        pos += padding;
        XzCheckState.Compute(_check, source, destination.Slice(pos, checkSize));
        unpadded = (ulong)(headerSize + dataSize + checkSize);
        return pos + checkSize;
    }
}
