using System;
using System.Buffers.Binary;
using System.Numerics;
using System.IO.Hashing;

namespace ManagedCompressions.Xz.Internal;

/// <summary>A block's record in the index: its unpadded and uncompressed sizes.</summary>
internal readonly record struct BlockRecord(ulong Unpadded, ulong Uncompressed);

/// <summary>
/// The fields the encoders write around the LZMA2 data, as liblzma writes them: stream header and
/// footer, block headers, stored chunks, the index; and the bounds of <c>block_buffer_encoder.c</c>.
/// </summary>
internal static class XzWriter
{
    /// <summary>The most a block's headers, padding and check take: block_buffer_encoder's <c>HEADERS_BOUND</c>.</summary>
    public const int BlockHeadersBound = (1 + 1 + (2 * XzFormat.VliBytesMax) + 3 + 4 + 64 + 3) & ~3;

    /// <summary>LZMA2's most for <paramref name="length"/> bytes, all stored: <c>lzma2_bound</c>.</summary>
    public static long Lzma2Bound(long length) => Lzma2Bound<long>(length);

    /// <inheritdoc cref="Lzma2Bound(long)"/>
    /// <remarks>For a bound that may not fit in a <see langword="long"/>.</remarks>
    public static Int128 Lzma2Bound(Int128 length) => Lzma2Bound<Int128>(length);

    /// <summary>A block's most for <paramref name="length"/> bytes: <c>lzma_block_buffer_bound64</c>.</summary>
    public static long BlockBound(long length) => BlockBound<long>(length);

    /// <inheritdoc cref="BlockBound(long)"/>
    /// <remarks>For a bound that may not fit in a <see langword="long"/>.</remarks>
    public static Int128 BlockBound(Int128 length) => BlockBound<Int128>(length);

    /// <summary>The most an index of <paramref name="records"/> records takes, each size at its longest.</summary>
    public static long IndexBound(long records) => IndexBound<long>(records);

    /// <inheritdoc cref="IndexBound(long)"/>
    /// <remarks>For a bound that may not fit in a <see langword="long"/>.</remarks>
    public static Int128 IndexBound(Int128 records) => IndexBound<Int128>(records);

    // The formulas, once for both: generic, they are not offered to an int, which would overflow.
    private static T Lzma2Bound<T>(T length)
        where T : IBinaryInteger<T>
    {
        T chunk = T.CreateTruncating(LzmaSymbolEncoder.ChunkMax);
        return length + ((length + chunk - T.One) / chunk * T.CreateTruncating(3)) + T.One;
    }

    private static T BlockBound<T>(T length)
        where T : IBinaryInteger<T>
    {
        T three = T.CreateTruncating(3);
        return T.CreateTruncating(BlockHeadersBound) + ((Lzma2Bound(length) + three) & ~three);
    }

    private static T IndexBound<T>(T records)
        where T : IBinaryInteger<T>
    {
        T three = T.CreateTruncating(3);
        return (T.CreateTruncating(1 + XzFormat.VliBytesMax + 4) + (records * T.CreateTruncating(2 * XzFormat.VliBytesMax)) + three) & ~three;
    }

    /// <summary>The stream header: magic, flags with <paramref name="check"/>, their CRC32.</summary>
    public static void WriteStreamHeader(Span<byte> header, int check)
    {
        XzFormat.HeaderMagic.CopyTo(header);
        header[6] = 0;
        header[7] = (byte)check;
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..], Crc32.HashToUInt32(header.Slice(6, 2)));
    }

    /// <summary>
    /// A block header's size, with the sizes given (none when <see cref="ulong.MaxValue"/>), the filters,
    /// then LZMA2: <c>lzma_block_header_size</c>.
    /// </summary>
    public static int BlockHeaderSize(ulong compressed, ulong uncompressed, ReadOnlySpan<XzFilter> filters)
    {
        int size = 1 + 1 + 4 + 3;
        size += compressed == ulong.MaxValue ? 0 : XzFormat.VliSize(compressed);
        size += uncompressed == ulong.MaxValue ? 0 : XzFormat.VliSize(uncompressed);
        foreach (XzFilter filter in filters)
        {
            size += XzFormat.VliSize(filter.Id) + XzFormat.VliSize((ulong)filter.PropertiesSize) + filter.PropertiesSize;
        }

        return (size + 3) & ~3;
    }

    /// <summary>
    /// A block header over the whole of <paramref name="header"/>, its padding zeros, with the sizes
    /// given (none when <see cref="ulong.MaxValue"/>): <c>lzma_block_header_encode</c>.
    /// </summary>
    public static void WriteBlockHeader(Span<byte> header, ulong compressed, ulong uncompressed, ReadOnlySpan<XzFilter> filters, byte properties)
    {
        int size = header.Length - 4;
        header[0] = (byte)(size / 4);
        header[1] = (byte)filters.Length;
        int pos = 2;
        if (compressed != ulong.MaxValue)
        {
            header[1] |= 0x40;
            pos += WriteVli(header[pos..], compressed);
        }

        if (uncompressed != ulong.MaxValue)
        {
            header[1] |= 0x80;
            pos += WriteVli(header[pos..], uncompressed);
        }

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

    /// <summary>
    /// The content in stored chunks, the first resetting the dictionary, then the end marker:
    /// <c>block_encode_uncompressed</c>. Its size, <see cref="Lzma2Bound(long)"/> of the content's.
    /// </summary>
    public static int WriteStored(ReadOnlySpan<byte> source, Span<byte> data)
    {
        int pos = 0;
        byte control = 0x01;
        for (int inPos = 0; inPos < source.Length;)
        {
            int size = Math.Min(source.Length - inPos, LzmaSymbolEncoder.ChunkMax);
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

    /// <summary>The index of <paramref name="records"/>, then the stream footer: their size.</summary>
    public static int TrailerSize(ReadOnlySpan<BlockRecord> records) => (int)IndexSize(records) + XzFormat.StreamHeaderSize;

    /// <summary>
    /// The index of <paramref name="records"/>, then the stream footer: <c>lzma_index_encoder</c>,
    /// <c>lzma_stream_footer_encode</c>. Their size; <paramref name="destination"/> holds <see cref="TrailerSize"/> bytes.
    /// </summary>
    public static int WriteTrailer(Span<byte> destination, ReadOnlySpan<BlockRecord> records, int check)
    {
        int indexSize = (int)IndexSize(records);
        Span<byte> index = destination[..indexSize];
        int pos = 0;
        index[pos++] = 0;
        pos += WriteVli(index[pos..], (ulong)records.Length);
        foreach (BlockRecord record in records)
        {
            pos += WriteVli(index[pos..], record.Unpadded);
            pos += WriteVli(index[pos..], record.Uncompressed);
        }

        index[pos..(indexSize - 4)].Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(index[(indexSize - 4)..], Crc32.HashToUInt32(index[..(indexSize - 4)]));
        Span<byte> footer = destination.Slice(indexSize, XzFormat.StreamHeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(footer[4..], (uint)((indexSize / 4) - 1));
        footer[8] = 0;
        footer[9] = (byte)check;
        BinaryPrimitives.WriteUInt32LittleEndian(footer, Crc32.HashToUInt32(footer.Slice(4, 6)));
        footer[10] = 0x59;
        footer[11] = 0x5A;
        return indexSize + XzFormat.StreamHeaderSize;
    }

    /// <summary>A VLI: 7 bits a byte, the high bit set on all but the last. Its size.</summary>
    public static int WriteVli(Span<byte> output, ulong value)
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

    private static ulong IndexSize(ReadOnlySpan<BlockRecord> records)
    {
        ulong listSize = 0;
        foreach (BlockRecord record in records)
        {
            listSize += (ulong)(XzFormat.VliSize(record.Unpadded) + XzFormat.VliSize(record.Uncompressed));
        }

        return XzFormat.IndexSize((ulong)records.Length, listSize);
    }
}
