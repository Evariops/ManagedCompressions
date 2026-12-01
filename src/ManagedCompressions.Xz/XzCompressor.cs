using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Security.Cryptography;
using ManagedCompressions.Internal;
using ManagedCompressions.Xz.Internal;

namespace ManagedCompressions.Xz;

/// <summary>
/// Compresses into <c>.xz</c> files in fully managed code, the bytes liblzma 5.8.4's
/// <c>lzma_stream_buffer_encode</c> writes: one stream, one block with both sizes in its header.
/// </summary>
/// <remarks>
/// An instance keeps its window, hash tables and probabilities from one call to the next: a warm
/// compressor allocates nothing. It is not thread-safe: use one per thread.
/// </remarks>
public sealed class XzCompressor
{
    private readonly Lzma2Encoder _encoder = new();
    private readonly LzmaEncoderOptions _options;
    private readonly int _check;
    private readonly XzFilter[] _filters;

    /// <summary>The content through the filters, when there are any: grown, never shrunk.</summary>
    private byte[] _filtered = [];

    /// <summary>Creates a compressor at <paramref name="preset"/>, 0 to 9, with a CRC64 check.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="preset"/> is not 0 to 9.</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian: see the README.</exception>
    public XzCompressor(int preset = 6)
        : this(new XzCompressionOptions { Preset = preset })
    {
    }

    /// <summary>Creates a compressor with <paramref name="options"/>, which are read once, here.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">The LZMA2 options set <c>lc + lp</c> over 4, or more than three filters come before LZMA2.</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian: see the README.</exception>
    public XzCompressor(XzCompressionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        LittleEndian.Require();
        _options = options.EncoderOptions();
        _check = (int)options.Check;
        _filters = [.. options.Filters];
        if (_filters.Length > 3 || Array.IndexOf(_filters, null) >= 0)
        {
            throw new ArgumentException("At most three filters, none of them null, come before LZMA2.", nameof(options));
        }
    }

    /// <summary>
    /// The largest file an input of <paramref name="length"/> bytes compresses to:
    /// <c>lzma_stream_buffer_bound</c>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
    public static long GetMaxCompressedLength(long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return BlockBound(length) + (2 * XzFormat.StreamHeaderSize) + IndexBound;
    }

    /// <summary>The most a block's headers, padding and check take: block_buffer_encoder's <c>HEADERS_BOUND</c>.</summary>
    private const int BlockHeadersBound = (1 + 1 + (2 * 9) + 3 + 4 + 64 + 3) & ~3;

    /// <summary>The most a one-record index takes: stream_buffer_encoder's <c>INDEX_BOUND</c>.</summary>
    private const int IndexBound = (1 + 1 + (2 * 9) + 4 + 3) & ~3;

    /// <summary>LZMA2's most for <paramref name="length"/> bytes, all stored: <c>lzma2_bound</c>.</summary>
    private static long Lzma2Bound(long length) => length + (((length + LzmaEncoder.ChunkMax - 1) / LzmaEncoder.ChunkMax) * 3) + 1;

    private static long BlockBound(long length) => BlockHeadersBound + ((Lzma2Bound(length) + 3) & ~3L);

    /// <summary>Compresses <paramref name="source"/> into the start of <paramref name="destination"/>, a whole <c>.xz</c> file.</summary>
    /// <param name="source">The content.</param>
    /// <param name="destination">Where the file goes: <see cref="GetMaxCompressedLength"/> bytes always hold it.</param>
    /// <param name="bytesConsumed">The source's length, once compressed; otherwise 0.</param>
    /// <param name="bytesWritten">The file's size, once compressed; otherwise 0.</param>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> once the file is written;
    /// <see cref="OperationStatus.DestinationTooSmall"/> when it does not fit, nothing written then.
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
        int checkSize = XzFormat.CheckSizes[_check];
        if (destination.Length < 2 * XzFormat.StreamHeaderSize)
        {
            return -1;
        }

        WriteStreamFlags(destination, _check);
        Span<byte> header = destination[..XzFormat.StreamHeaderSize];
        XzFormat.HeaderMagic.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..], Crc32.HashToUInt32(header.Slice(6, 2)));
        int pos = XzFormat.StreamHeaderSize;

        ulong unpadded = 0;
        if (source.Length > 0)
        {
            int block = EncodeBlock(source, destination[pos..], checkSize, out unpadded);
            if (block < 0)
            {
                return -1;
            }

            pos += block;
        }

        // The index: none or one record, its padding, its CRC32; then the footer.
        Span<byte> index = stackalloc byte[IndexBound];
        int indexLength = 0;
        index[indexLength++] = 0;
        indexLength += WriteVli(index[indexLength..], source.Length > 0 ? 1UL : 0UL);
        if (source.Length > 0)
        {
            indexLength += WriteVli(index[indexLength..], unpadded);
            indexLength += WriteVli(index[indexLength..], (ulong)source.Length);
        }

        while (((indexLength + 4) & 3) != 0)
        {
            index[indexLength++] = 0;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(index[indexLength..], Crc32.HashToUInt32(index[..indexLength]));
        indexLength += 4;
        if (destination.Length - pos < indexLength + XzFormat.StreamHeaderSize)
        {
            return -1;
        }

        index[..indexLength].CopyTo(destination[pos..]);
        pos += indexLength;
        Span<byte> footer = destination.Slice(pos, XzFormat.StreamHeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(footer[4..], (uint)((indexLength / 4) - 1));
        footer[8] = 0;
        footer[9] = (byte)_check;
        BinaryPrimitives.WriteUInt32LittleEndian(footer, Crc32.HashToUInt32(footer.Slice(4, 6)));
        footer[10] = 0x59;
        footer[11] = 0x5A;
        return pos + XzFormat.StreamHeaderSize;
    }

    private static void WriteStreamFlags(Span<byte> header, int check)
    {
        header[6] = 0;
        header[7] = (byte)check;
    }

    /// <summary>
    /// The block, as <c>lzma_block_buffer_encode</c> writes it: its header sized for LZMA2's bound, the
    /// data through the filters and LZMA2, or the content in stored chunks, LZMA2 alone in the header,
    /// when that would not fit the bound; padding, check. The block's bytes, or -1 when they do not fit.
    /// </summary>
    private int EncodeBlock(ReadOnlySpan<byte> source, Span<byte> destination, int checkSize, out ulong unpadded)
    {
        unpadded = 0;
        long bound = Lzma2Bound(source.Length);
        int headerSize = BlockHeaderSize((ulong)bound, (ulong)source.Length, _filters);
        int available = destination.Length - checkSize;
        if (available <= headerSize)
        {
            return -1;
        }

        // The filters first, over a copy of the content, from the first to the last.
        ReadOnlySpan<byte> input = source;
        if (_filters.Length > 0)
        {
            if (_filtered.Length < source.Length)
            {
                _filtered = GC.AllocateUninitializedArray<byte>(source.Length);
            }

            Span<byte> filtered = _filtered.AsSpan(0, source.Length);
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

        // The LZMA2 data, held to the bound: past it, stored chunks are written instead.
        int dataLimit = (int)Math.Min(bound, available - headerSize);
        if (!_encoder.Start(_options, (uint)Math.Min((long)source.Length + 1, uint.MaxValue)))
        {
            throw new ArgumentException("The LZMA2 options are invalid.");
        }

        int inPos = 0;
        int outPos = 0;
        bool done = _encoder.Code(input, ref inPos, destination.Slice(headerSize, dataLimit), ref outPos, LzWindow.ActionFinish);
        ReadOnlySpan<XzFilter> filters = _filters;
        byte properties = Lzma2Encoder.PropertiesByte(_options.DictSize);
        if (!done)
        {
            headerSize = BlockHeaderSize((ulong)bound, (ulong)source.Length, []);
            if (bound > available - headerSize)
            {
                return -1;
            }

            outPos = WriteStored(source, destination.Slice(headerSize, (int)bound));
            filters = [];
            properties = 0;
        }

        int compressed = outPos;
        int padding = (4 - (compressed & 3)) & 3;
        if (headerSize + compressed + padding + checkSize > destination.Length)
        {
            return -1;
        }

        WriteBlockHeader(destination[..headerSize], (ulong)compressed, (ulong)source.Length, filters, properties);
        int pos = headerSize + compressed;
        while ((compressed & 3) != 0)
        {
            destination[pos++] = 0;
            compressed++;
        }

        XzCheckState.Compute(_check, source, destination.Slice(pos, checkSize));
        pos += checkSize;
        unpadded = (ulong)(headerSize + outPos + checkSize);
        return pos;
    }

    /// <summary>The content in stored chunks, the first resetting the dictionary: <c>block_encode_uncompressed</c>.</summary>
    private static int WriteStored(ReadOnlySpan<byte> source, Span<byte> data)
    {
        int pos = 0;
        byte control = 0x01;
        for (int inPos = 0; inPos < source.Length;)
        {
            int size = Math.Min(source.Length - inPos, LzmaEncoder.ChunkMax);
            data[pos++] = control;
            control = 0x02;
            data[pos++] = (byte)((size - 1) >> 8);
            data[pos++] = (byte)(size - 1);
            source.Slice(inPos, size).CopyTo(data[pos..]);
            inPos += size;
            pos += size;
        }

        data[pos++] = 0x00;
        return pos;
    }

    /// <summary>A block header's size, both sizes in it, the filters, then LZMA2: <c>lzma_block_header_size</c>.</summary>
    private static int BlockHeaderSize(ulong compressed, ulong uncompressed, ReadOnlySpan<XzFilter> filters)
    {
        int size = 1 + 1 + 4 + XzFormat.VliSize(compressed) + XzFormat.VliSize(uncompressed) + 3;
        foreach (XzFilter filter in filters)
        {
            size += XzFormat.VliSize(filter.Id) + XzFormat.VliSize((ulong)filter.PropertiesSize) + filter.PropertiesSize;
        }

        return (size + 3) & ~3;
    }

    private static void WriteBlockHeader(Span<byte> header, ulong compressed, ulong uncompressed, ReadOnlySpan<XzFilter> filters, byte properties)
    {
        int size = header.Length - 4;
        header[0] = (byte)(size / 4);
        header[1] = (byte)(0x40 | 0x80 | filters.Length);
        int pos = 2;
        pos += WriteVli(header[pos..], compressed);
        pos += WriteVli(header[pos..], uncompressed);
        foreach (XzFilter filter in filters)
        {
            pos += WriteVli(header[pos..], filter.Id);
            pos += WriteVli(header[pos..], (ulong)filter.PropertiesSize);
            if (filter.Id == FilterId.Delta)
            {
                header[pos++] = (byte)(filter.Value - 1);
            }
            else if (filter.Value != 0)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(header[pos..], filter.Value);
                pos += 4;
            }
        }

        header[pos++] = (byte)FilterId.Lzma2;
        header[pos++] = 1;
        header[pos++] = properties;
        header[pos..size].Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(header[size..], Crc32.HashToUInt32(header[..size]));
    }

    /// <summary>A VLI: 7 bits a byte, the high bit set on all but the last. Its size.</summary>
    private static int WriteVli(Span<byte> output, ulong value)
    {
        int i = 0;
        while (value >= 0x80)
        {
            output[i++] = (byte)(value | 0x80);
            value >>= 7;
        }

        output[i++] = (byte)value;
        return i;
    }
}
