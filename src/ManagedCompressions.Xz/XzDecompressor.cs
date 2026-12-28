using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO.Hashing;
using System.Security.Cryptography;
using System.Threading;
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
/// 5.8.5 accepts and refuses, and <see cref="LastError"/> says which check failed. When the source ends
/// before the file does, or the destination cannot hold the content, it reports so with nothing
/// consumed or written counted (the destination may hold a part of the content): call again with the
/// whole file, or with a larger destination.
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
public sealed partial class XzDecompressor
{
    private readonly Lzma2Decoder _lzma2 = new();
    private readonly IndexHash _index = new();
    private readonly IndexDecoder _indexDecoder;
    private readonly bool _ignoreChecks;
    private readonly bool _rejectUnsupportedChecks;

    /// <summary>Creates a decompressor that verifies every check it knows.</summary>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public XzDecompressor()
        : this(null)
    {
    }

    /// <summary>Creates a decompressor with <paramref name="options"/>, which are read once, here.</summary>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public XzDecompressor(XzDecompressionOptions? options)
        : this(options?.IgnoreChecks ?? false, options?.RejectUnsupportedChecks ?? false)
    {
    }

    internal XzDecompressor(bool ignoreChecks, bool rejectUnsupportedChecks)
    {
        Platform.Require();
        _indexDecoder = new IndexDecoder(_index);
        _ignoreChecks = ignoreChecks;
        _rejectUnsupportedChecks = rejectUnsupportedChecks;
    }

    /// <summary>
    /// Why the last call refused its source: the check that failed, where the status it returned says
    /// what to do next. <see cref="XzError.None"/> after a call that returned
    /// <see cref="OperationStatus.Done"/>.
    /// </summary>
    public XzError LastError { get; private set; }

    /// <summary>
    /// Whether the last block whose header the last call read has a branch filter: out of room in
    /// such a block, liblzma decodes on, up to 32 bytes, into the filter's buffer, where it may find the
    /// data invalid before it finds no room. For the tests.
    /// </summary>
    internal bool LastBlockHasBranchFilter { get; private set; }

    /// <summary>
    /// Where the last block the last call reached starts in its source, and the check of its stream:
    /// for the tests, which hand liblzma's block decoder that block.
    /// </summary>
    internal int LastBlockStart { get; private set; }

    /// <inheritdoc cref="LastBlockStart"/>
    internal int LastBlockCheck { get; private set; }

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
        XzError error = DecodeFile(source, destination, out int written, null, default);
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

    /// <summary>
    /// Decodes every stream of the file, in the order liblzma checks them; the error, if any. With
    /// <paramref name="jobs"/>, the blocks a worker can decode alone are left to them, listed there.
    /// <paramref name="cancellationToken"/> is looked at before each block.
    /// </summary>
    private XzError DecodeFile(ReadOnlySpan<byte> source, Span<byte> destination, out int written, List<BlockJob>? jobs, CancellationToken cancellationToken)
    {
        XzError error = DecodeStreams(source, destination, out written, jobs, cancellationToken);
        if (error != XzError.None)
        {
            // A refused file lets go of the index's SHA-256 states, native handles; a file decoded keeps
            // them for the next, so that a warm decompressor allocates nothing.
            _index.Release();
        }

        return error;
    }

    /// <summary>For the tests: whether a SHA-256 state, a native handle, is held.</summary>
    internal bool HoldsNativeState => _index.HoldsNativeState;

    /// <summary>The streams of the file, one after the other, and the padding after each: <see cref="DecodeFile"/>'s work.</summary>
    private XzError DecodeStreams(ReadOnlySpan<byte> source, Span<byte> destination, out int written, List<BlockJob>? jobs, CancellationToken cancellationToken)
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

            XzError error = XzHeaders.ReadStreamHeader(source.Slice(pos, XzFormat.StreamHeaderSize), first, _rejectUnsupportedChecks, out int check);
            if (error != XzError.None)
            {
                return error;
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

                cancellationToken.ThrowIfCancellationRequested();
                LastBlockStart = pos;
                LastBlockCheck = check;
                error = jobs is not null && TryPlanBlock(source, ref pos, destination.Length, ref outPos, check, jobs)
                    ? XzError.None
                    : DecodeBlock(source, ref pos, destination, ref outPos, check);
                if (error != XzError.None)
                {
                    return error;
                }
            }

            pos++;
            _indexDecoder.Start();
            error = _indexDecoder.Decode(source, ref pos);
            if (error != XzError.None)
            {
                return error;
            }

            if (!_indexDecoder.IsDone)
            {
                return XzError.Truncated;
            }

            // The stream footer, read whole before any of it is checked.
            if (source.Length - pos < XzFormat.StreamHeaderSize)
            {
                return XzError.Truncated;
            }

            error = XzHeaders.ReadStreamFooter(
                source.Slice(pos, XzFormat.StreamHeaderSize), XzFormat.IndexSize(_index.Blocks.Count, _index.Blocks.ListSize), check);
            if (error != XzError.None)
            {
                return error;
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

    /// <summary>
    /// One block whose header declares both its sizes, from its header to its check, decoded into
    /// <paramref name="content"/>, which its declared content fills: a block <see cref="XzDecoder"/>
    /// leaves to a worker.
    /// </summary>
    internal XzError DecodeLoneBlock(ReadOnlySpan<byte> block, Span<byte> content, int check)
    {
        _index.Reset();
        int pos = 0;
        int outPos = 0;
        return DecodeBlock(block, ref pos, content, ref outPos, check);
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

        XzError error = XzHeaders.ReadBlockHeader(source.Slice(pos, headerSize), check, out BlockHeader block);
        LastBlockHasBranchFilter = block.HasBranchFilter;
        if (error != XzError.None)
        {
            return error;
        }

        // The data, read up to its declared compressed size and written up to its declared
        // uncompressed size, as liblzma's block decoder bounds them.
        int checkSize = XzFormat.CheckSizes[check];
        pos += headerSize;
        int dataStart = pos;
        int blockStart = outPos;
        int inputLength = source.Length - dataStart;
        if (block.CompressedSize <= (ulong)inputLength)
        {
            inputLength = (int)block.CompressedSize;
        }

        int outputEnd = destination.Length;
        if (block.UncompressedSize <= (ulong)(destination.Length - outPos))
        {
            outputEnd = outPos + (int)block.UncompressedSize;
        }

        int position = outPos;
        Lzma2Status status = _lzma2.Decode(
            source.Slice(dataStart, inputLength), out int consumed, destination[..outputEnd], ref position, Lzma2Decoder.RoundDictionarySize(block.DictionarySize));
        ulong produced = (ulong)(position - blockStart);
        switch (status)
        {
            case Lzma2Status.End:
                if ((block.CompressedSize != ulong.MaxValue && (ulong)consumed != block.CompressedSize)
                    || (block.UncompressedSize != ulong.MaxValue && produced != block.UncompressedSize))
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
                bool compressedDone = (ulong)consumed == block.CompressedSize;
                bool uncompressedDone = produced == block.UncompressedSize;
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
        for (int i = block.FilterCount - 2; i >= 0; i--)
        {
            if (block.Ids[i] == FilterId.Delta)
            {
                DeltaFilter.Decode(content, (int)block.Values[i]);
            }
            else
            {
                new BranchFilter(block.Ids[i], block.Values[i]).Decode(content);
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

            if (!_ignoreChecks && !XzCheckState.Matches(check, content, source.Slice(pos, checkSize)))
            {
                return XzError.CheckMismatch;
            }

            pos += checkSize;
        }

        _index.AppendBlock((ulong)(headerSize + consumed + checkSize), produced);
        return XzError.None;
    }
}
