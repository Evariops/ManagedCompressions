using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Security.Cryptography;
using ManagedCompressions.Internal;
using ManagedCompressions.Xz.Internal;

namespace ManagedCompressions.Xz;

/// <summary>
/// Decompresses <c>.xz</c> files (format 1.2.1) in fully managed code, all their streams at once.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Decompress"/> reads the whole source as a file: one stream or several, with the padding
/// the format allows between and after them, as the <c>xz</c> program reads a file
/// (<c>lzma_stream_decoder</c> with <c>LZMA_CONCATENATED</c>). It accepts and refuses what liblzma
/// 5.8.4 accepts and refuses, and <see cref="LastError"/> says which check failed. When the source ends
/// before the file does, or the destination cannot hold the content, it reports so without consuming
/// or writing anything: call again with the whole file, or with a larger destination.
/// </para>
/// <para>
/// The destination is the dictionary: nothing is allocated whatever the stream declares, and the
/// dictionary size a stream asks for does not matter. The index is verified in constant memory.
/// </para>
/// <para>
/// An instance keeps its LZMA state from one call to the next, so that a warm decompressor
/// allocates nothing. It is not thread-safe: use one per thread.
/// </para>
/// </remarks>
public sealed class XzDecompressor
{
    private readonly Lzma2Decoder _lzma2 = new();
    private readonly IndexHash _index = new();
    private readonly bool _ignoreChecks;
    private readonly bool _rejectUnsupportedChecks;

    /// <summary>Creates a decompressor that verifies every check it knows.</summary>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian: see the README.</exception>
    public XzDecompressor()
        : this(null)
    {
    }

    /// <summary>Creates a decompressor with <paramref name="options"/>, which are read once, here.</summary>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian: see the README.</exception>
    public XzDecompressor(XzDecompressionOptions? options)
    {
        LittleEndian.Require();
        _ignoreChecks = options?.IgnoreChecks ?? false;
        _rejectUnsupportedChecks = options?.RejectUnsupportedChecks ?? false;
    }

    /// <summary>
    /// Why the last call refused its source: the check that failed, where the status it returned says
    /// what to do next. <see cref="XzError.None"/> after a call that returned
    /// <see cref="OperationStatus.Done"/>.
    /// </summary>
    public XzError LastError { get; private set; }

    /// <summary>
    /// Whether the last block the last call read the header of has a branch filter: out of room in
    /// such a block, liblzma decodes on, up to 32 bytes, into the filter's buffer, where it may find the
    /// data invalid before it finds no room. For the tests.
    /// </summary>
    internal bool LastBlockHasBranchFilter { get; private set; }

    /// <summary>Decompresses the <c>.xz</c> file <paramref name="source"/> into the start of <paramref name="destination"/>.</summary>
    /// <param name="source">The file: one or more streams, and the padding after each.</param>
    /// <param name="destination">Where the content is written, the streams' one after the other.</param>
    /// <param name="bytesConsumed">The source's length, once it is decoded; otherwise 0.</param>
    /// <param name="bytesWritten">The size of the content, once it is decoded; otherwise 0.</param>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> once the file is decoded;
    /// <see cref="OperationStatus.NeedMoreData"/> when the source ends inside a stream;
    /// <see cref="OperationStatus.DestinationTooSmall"/> when the content does not fit;
    /// <see cref="OperationStatus.InvalidData"/> when the source is not a valid <c>.xz</c> file.
    /// </returns>
    public OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten)
    {
        bytesConsumed = 0;
        bytesWritten = 0;
        XzError error = DecodeFile(source, destination, out int written);
        LastError = error;
        switch (error)
        {
            case XzError.None:
                bytesConsumed = source.Length;
                bytesWritten = written;
                return OperationStatus.Done;
            case XzError.Truncated:
                return OperationStatus.NeedMoreData;
            case XzError.DestinationTooSmall:
                return OperationStatus.DestinationTooSmall;
            default:
                return OperationStatus.InvalidData;
        }
    }

    /// <summary>
    /// Reads the size of the content of the <c>.xz</c> file <paramref name="source"/> from its end: the
    /// footer and the index of each stream, from the last to the first. A claim, checked for nothing but
    /// the CRC32 of the fields it reads: decompress the file to know. Allocate from it only up to a limit
    /// of your own.
    /// </summary>
    /// <param name="source">The whole file.</param>
    /// <param name="length">The size of the content the indexes declare.</param>
    /// <returns>Whether the file's end holds valid footers and indexes, back to its first byte.</returns>
    public static bool TryGetUncompressedLength(ReadOnlySpan<byte> source, out long length)
    {
        length = 0;
        long total = 0;
        int end = source.Length;
        int streams = 0;
        while (end > 0)
        {
            // Stream padding: zeros, a multiple of four of them.
            int zeros = 0;
            while (end > 0 && source[end - 1] == 0)
            {
                end--;
                zeros++;
            }

            if (zeros % 4 != 0 || end < 2 * XzFormat.StreamHeaderSize)
            {
                return false;
            }

            ReadOnlySpan<byte> footer = source.Slice(end - XzFormat.StreamHeaderSize, XzFormat.StreamHeaderSize);
            if (footer[10] != 0x59 || footer[11] != 0x5A
                || Crc32.HashToUInt32(footer.Slice(4, 6)) != BinaryPrimitives.ReadUInt32LittleEndian(footer)
                || footer[8] != 0 || (footer[9] & 0xF0) != 0)
            {
                return false;
            }

            long backward = ((long)BinaryPrimitives.ReadUInt32LittleEndian(footer[4..]) + 1) * 4;
            int indexEnd = end - XzFormat.StreamHeaderSize;
            if (backward > indexEnd - XzFormat.StreamHeaderSize)
            {
                return false;
            }

            int indexStart = indexEnd - (int)backward;
            ReadOnlySpan<byte> index = source[indexStart..indexEnd];
            int position = 1;
            if (index[0] != 0 || XzFormat.ReadVli(index, ref position, out ulong count) != XzFormat.Vli.Ok)
            {
                return false;
            }

            ulong blocksSize = 0;
            ulong uncompressed = 0;
            for (ulong r = 0; r < count; r++)
            {
                if (XzFormat.ReadVli(index, ref position, out ulong unpadded) != XzFormat.Vli.Ok
                    || unpadded < XzFormat.UnpaddedSizeMin || unpadded > XzFormat.UnpaddedSizeMax
                    || XzFormat.ReadVli(index, ref position, out ulong size) != XzFormat.Vli.Ok)
                {
                    return false;
                }

                blocksSize += (unpadded + 3) & ~3UL;
                uncompressed += size;
                if (blocksSize > (ulong)indexStart || uncompressed > XzFormat.VliMax)
                {
                    return false;
                }
            }

            while ((position & 3) != 0 && position < index.Length - 4)
            {
                if (index[position++] != 0)
                {
                    return false;
                }
            }

            if (position != index.Length - 4 || Crc32.HashToUInt32(index[..position]) != BinaryPrimitives.ReadUInt32LittleEndian(index[position..]))
            {
                return false;
            }

            long streamStart = indexStart - (long)blocksSize - XzFormat.StreamHeaderSize;
            if (streamStart < 0)
            {
                return false;
            }

            ReadOnlySpan<byte> header = source.Slice((int)streamStart, XzFormat.StreamHeaderSize);
            if (!header[..6].SequenceEqual(XzFormat.HeaderMagic)
                || Crc32.HashToUInt32(header.Slice(6, 2)) != BinaryPrimitives.ReadUInt32LittleEndian(header[8..])
                || header[6] != footer[8] || header[7] != footer[9])
            {
                return false;
            }

            total += (long)uncompressed;
            if (total < 0)
            {
                return false;
            }

            end = (int)streamStart;
            streams++;
        }

        length = total;
        return streams > 0;
    }

    /// <summary>Decodes every stream of the file, in the order liblzma checks them; the error, if any.</summary>
    private XzError DecodeFile(ReadOnlySpan<byte> source, Span<byte> destination, out int written)
    {
        written = 0;
        int pos = 0;
        int outPos = 0;
        bool first = true;
        while (true)
        {
            // The stream header, read whole before any of it is checked.
            if (source.Length - pos < XzFormat.StreamHeaderSize)
            {
                return XzError.Truncated;
            }

            ReadOnlySpan<byte> header = source.Slice(pos, XzFormat.StreamHeaderSize);
            if (!header[..6].SequenceEqual(XzFormat.HeaderMagic))
            {
                return first ? XzError.NotXz : XzError.StreamHeaderMagic;
            }

            if (Crc32.HashToUInt32(header.Slice(6, 2)) != BinaryPrimitives.ReadUInt32LittleEndian(header[8..]))
            {
                return XzError.StreamHeaderChecksum;
            }

            if (header[6] != 0 || (header[7] & 0xF0) != 0)
            {
                return XzError.UnsupportedStreamFlags;
            }

            int check = header[7] & 0x0F;
            if (_rejectUnsupportedChecks && !XzFormat.IsCheckSupported(check))
            {
                return XzError.UnsupportedCheck;
            }

            first = false;
            pos += XzFormat.StreamHeaderSize;
            _index.Reset();

            // Blocks, until the index's indicator.
            while (true)
            {
                if (pos >= source.Length)
                {
                    return XzError.Truncated;
                }

                if (source[pos] == 0)
                {
                    break;
                }

                XzError blockError = DecodeBlock(source, ref pos, destination, ref outPos, check);
                if (blockError != XzError.None)
                {
                    return blockError;
                }
            }

            XzError indexError = DecodeIndex(source, ref pos);
            if (indexError != XzError.None)
            {
                return indexError;
            }

            // The stream footer, read whole before any of it is checked.
            if (source.Length - pos < XzFormat.StreamHeaderSize)
            {
                return XzError.Truncated;
            }

            ReadOnlySpan<byte> footer = source.Slice(pos, XzFormat.StreamHeaderSize);
            if (footer[10] != 0x59 || footer[11] != 0x5A)
            {
                return XzError.StreamFooterMagic;
            }

            if (Crc32.HashToUInt32(footer.Slice(4, 6)) != BinaryPrimitives.ReadUInt32LittleEndian(footer))
            {
                return XzError.StreamFooterChecksum;
            }

            if (footer[8] != 0 || (footer[9] & 0xF0) != 0)
            {
                return XzError.UnsupportedStreamFlags;
            }

            ulong backwardSize = ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(footer[4..]) + 1) * 4;
            if (backwardSize != XzFormat.IndexSize(_index.Blocks.Count, _index.Blocks.ListSize))
            {
                return XzError.BackwardSizeMismatch;
            }

            if ((footer[9] & 0x0F) != check)
            {
                return XzError.StreamFlagsMismatch;
            }

            pos += XzFormat.StreamHeaderSize;

            // Stream padding: zeros, a multiple of four of them, until the end or the next stream.
            int zeros = 0;
            while (pos < source.Length && source[pos] == 0)
            {
                pos++;
                zeros++;
            }

            if ((zeros & 3) != 0)
            {
                return XzError.StreamPadding;
            }

            if (pos == source.Length)
            {
                written = outPos;
                return XzError.None;
            }
        }
    }

    /// <summary>Decodes a block: its header, its data into the destination, its padding and its check.</summary>
    private XzError DecodeBlock(ReadOnlySpan<byte> source, ref int pos, Span<byte> destination, ref int outPos, int check)
    {
        // The header, read whole before any of it is checked: lzma_block_header_decode.
        int headerSize = (source[pos] + 1) * 4;
        if (source.Length - pos < headerSize)
        {
            return XzError.Truncated;
        }

        ReadOnlySpan<byte> fields = source.Slice(pos, headerSize - 4);
        if (Crc32.HashToUInt32(fields) != BinaryPrimitives.ReadUInt32LittleEndian(source[(pos + headerSize - 4)..]))
        {
            return XzError.BlockHeaderChecksum;
        }

        byte flags = fields[1];
        if ((flags & 0x3C) != 0)
        {
            return XzError.UnsupportedBlockHeader;
        }

        int checkSize = XzFormat.CheckSizes[check];
        int hp = 2;
        ulong compressedSize = ulong.MaxValue;
        ulong uncompressedSize = ulong.MaxValue;
        if ((flags & 0x40) != 0)
        {
            if (XzFormat.ReadVli(fields, ref hp, out compressedSize) != XzFormat.Vli.Ok
                || compressedSize == 0
                || compressedSize + (ulong)headerSize + (ulong)checkSize > XzFormat.UnpaddedSizeMax)
            {
                return XzError.BlockHeaderInvalid;
            }
        }

        if ((flags & 0x80) != 0 && XzFormat.ReadVli(fields, ref hp, out uncompressedSize) != XzFormat.Vli.Ok)
        {
            return XzError.BlockHeaderInvalid;
        }

        // The filter flags: an ID, the size of its properties, the properties.
        int filterCount = (flags & 3) + 1;
        Span<ulong> ids = stackalloc ulong[4];
        Span<uint> values = stackalloc uint[4];
        for (int i = 0; i < filterCount; i++)
        {
            if (XzFormat.ReadVli(fields, ref hp, out ulong id) != XzFormat.Vli.Ok
                || id >= FilterId.ReservedStart
                || XzFormat.ReadVli(fields, ref hp, out ulong propertiesSize) != XzFormat.Vli.Ok
                || (ulong)(fields.Length - hp) < propertiesSize)
            {
                return XzError.BlockHeaderInvalid;
            }

            ReadOnlySpan<byte> properties = fields.Slice(hp, (int)propertiesSize);
            hp += (int)propertiesSize;
            ids[i] = id;
            if (id == FilterId.Lzma2)
            {
                if (properties.Length != 1 || (properties[0] & 0xC0) != 0 || properties[0] > 40)
                {
                    return XzError.InvalidFilterProperties;
                }

                values[i] = XzFormat.Lzma2DictionarySize(properties[0]);
            }
            else if (FilterId.IsBranch(id))
            {
                if (properties.Length != 0 && properties.Length != 4)
                {
                    return XzError.InvalidFilterProperties;
                }

                values[i] = properties.Length == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(properties) : 0;
            }
            else if (id == FilterId.Delta)
            {
                if (properties.Length != 1)
                {
                    return XzError.InvalidFilterProperties;
                }

                values[i] = properties[0] + 1u;
            }
            else
            {
                return XzError.UnsupportedFilter;
            }
        }

        while (hp < fields.Length)
        {
            if (fields[hp++] != 0)
            {
                return XzError.UnsupportedBlockHeader;
            }
        }

        // The chain: LZMA2 last, and only there (lzma_validate_chain); then the filters' own checks.
        LastBlockHasBranchFilter = false;
        for (int i = 0; i < filterCount - 1; i++)
        {
            LastBlockHasBranchFilter |= FilterId.IsBranch(ids[i]);
            if (ids[i] == FilterId.Lzma2)
            {
                return XzError.InvalidFilterChain;
            }
        }

        if (ids[filterCount - 1] != FilterId.Lzma2)
        {
            return XzError.InvalidFilterChain;
        }

        for (int i = 0; i < filterCount - 1; i++)
        {
            if (FilterId.IsBranch(ids[i]) && (values[i] & (FilterId.Alignment(ids[i]) - 1)) != 0)
            {
                return XzError.InvalidFilterProperties;
            }
        }

        // The data, read up to its declared compressed size and written up to its declared
        // uncompressed size, as liblzma's block decoder bounds them.
        pos += headerSize;
        int dataStart = pos;
        int blockStart = outPos;
        int inputLength = source.Length - dataStart;
        if (compressedSize <= (ulong)inputLength)
        {
            inputLength = (int)compressedSize;
        }

        int outputEnd = destination.Length;
        if (uncompressedSize <= (ulong)(destination.Length - outPos))
        {
            outputEnd = outPos + (int)uncompressedSize;
        }

        int position = outPos;
        Lzma2Status status = _lzma2.Decode(
            source.Slice(dataStart, inputLength), out int consumed, destination[..outputEnd], ref position, Lzma2Decoder.RoundDictionarySize(values[filterCount - 1]));
        ulong produced = (ulong)(position - blockStart);
        switch (status)
        {
            case Lzma2Status.End:
                if ((compressedSize != ulong.MaxValue && (ulong)consumed != compressedSize)
                    || (uncompressedSize != ulong.MaxValue && produced != uncompressedSize))
                {
                    return XzError.BlockSizeMismatch;
                }

                break;
            case Lzma2Status.Corrupt:
                return XzError.CorruptData;
            default:
            {
                // liblzma's LZMA_OK: the data goes on past both declared sizes, or past one of them
                // with room or input to spare for the other, or the source or the destination ends.
                bool compressedDone = (ulong)consumed == compressedSize;
                bool uncompressedDone = produced == uncompressedSize;
                if ((compressedDone && uncompressedDone)
                    || (compressedDone && position < destination.Length)
                    || (uncompressedDone && dataStart + consumed < source.Length))
                {
                    return XzError.BlockSizeMismatch;
                }

                return dataStart + consumed == source.Length ? XzError.Truncated : XzError.DestinationTooSmall;
            }
        }

        pos = dataStart + consumed;
        outPos = position;
        Span<byte> content = destination[blockStart..outPos];

        // The filters before LZMA2, undone from the last to the first.
        for (int i = filterCount - 2; i >= 0; i--)
        {
            if (ids[i] == FilterId.Delta)
            {
                DeltaFilter.Decode(content, (int)values[i]);
            }
            else
            {
                new BranchFilter(ids[i], values[i]).Decode(content);
            }
        }

        // Block padding to a multiple of four bytes, then the check.
        for (int padding = (4 - (consumed & 3)) & 3; padding > 0; padding--)
        {
            if (pos >= source.Length)
            {
                return XzError.Truncated;
            }

            if (source[pos++] != 0)
            {
                return XzError.BlockPadding;
            }
        }

        if (checkSize > 0)
        {
            if (source.Length - pos < checkSize)
            {
                return XzError.Truncated;
            }

            if (!_ignoreChecks && !CheckMatches(check, content, source.Slice(pos, checkSize)))
            {
                return XzError.CheckMismatch;
            }

            pos += checkSize;
        }

        _index.AppendBlock((ulong)(headerSize + consumed + checkSize), produced);
        return XzError.None;
    }

    /// <summary>Whether the content matches the check that follows it; a check the format reserves matches anything.</summary>
    private static bool CheckMatches(int check, ReadOnlySpan<byte> content, ReadOnlySpan<byte> expected)
    {
        switch (check)
        {
            case 1:
                return Crc32.HashToUInt32(content) == BinaryPrimitives.ReadUInt32LittleEndian(expected);
            case 4:
                return Internal.Crc64.Append(0, content) == BinaryPrimitives.ReadUInt64LittleEndian(expected);
            case 10:
                Span<byte> digest = stackalloc byte[32];
                SHA256.HashData(content, digest);
                return digest.SequenceEqual(expected);
            default:
                return true;
        }
    }

    /// <summary>Decodes the index and verifies it against the blocks: <c>lzma_index_hash_decode</c>.</summary>
    private XzError DecodeIndex(ReadOnlySpan<byte> source, ref int pos)
    {
        int start = pos;
        pos++;
        XzFormat.Vli vli = XzFormat.ReadVli(source, ref pos, out ulong count);
        if (vli != XzFormat.Vli.Ok)
        {
            return vli == XzFormat.Vli.Truncated ? XzError.Truncated : XzError.IndexInvalid;
        }

        if (count != _index.Blocks.Count)
        {
            return XzError.IndexInvalid;
        }

        for (ulong r = 0; r < count; r++)
        {
            vli = XzFormat.ReadVli(source, ref pos, out ulong unpadded);
            if (vli != XzFormat.Vli.Ok)
            {
                return vli == XzFormat.Vli.Truncated ? XzError.Truncated : XzError.IndexInvalid;
            }

            if (unpadded < XzFormat.UnpaddedSizeMin || unpadded > XzFormat.UnpaddedSizeMax)
            {
                return XzError.IndexInvalid;
            }

            vli = XzFormat.ReadVli(source, ref pos, out ulong uncompressed);
            if (vli != XzFormat.Vli.Ok)
            {
                return vli == XzFormat.Vli.Truncated ? XzError.Truncated : XzError.IndexInvalid;
            }

            _index.AppendRecord(unpadded, uncompressed);
            if (!_index.RecordsWithinBlocks)
            {
                return XzError.IndexInvalid;
            }
        }

        // Index padding, then the comparison, which liblzma makes once a byte follows.
        ulong unpaddedSize = 1 + (ulong)XzFormat.VliSize(count) + _index.Records.ListSize + 4;
        for (int padding = (int)((4 - (unpaddedSize & 3)) & 3); padding > 0; padding--)
        {
            if (pos >= source.Length)
            {
                return XzError.Truncated;
            }

            if (source[pos++] != 0)
            {
                return XzError.IndexInvalid;
            }
        }

        if (pos >= source.Length)
        {
            return XzError.Truncated;
        }

        if (!_index.RecordsMatchBlocks())
        {
            return XzError.IndexInvalid;
        }

        // The CRC32, byte by byte as it arrives.
        uint crc = Crc32.HashToUInt32(source[start..pos]);
        for (int b = 0; b < 4; b++)
        {
            if (pos >= source.Length)
            {
                return XzError.Truncated;
            }

            if (source[pos++] != (byte)(crc >> (8 * b)))
            {
                return XzError.IndexChecksum;
            }
        }

        return XzError.None;
    }
}
