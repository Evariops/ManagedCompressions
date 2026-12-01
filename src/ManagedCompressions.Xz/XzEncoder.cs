using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO.Hashing;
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
/// An encoder keeps its window, hash tables and buffers from one stream to the next: once warm, it
/// allocates nothing. It is not thread-safe.
/// </para>
/// </remarks>
public sealed class XzEncoder
{
    private enum Stage
    {
        StreamHeader,
        BlockInit,
        BlockHeader,
        BlockEncode,
        BlockEnd,
        Trailer,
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
    private readonly List<(ulong Unpadded, ulong Uncompressed)> _records = [];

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
        _filterList = [.. options.Filters];
        if (_filterList.Length > 3 || Array.IndexOf(_filterList, null) >= 0)
        {
            throw new ArgumentException("At most three filters, none of them null, come before LZMA2.", nameof(options));
        }

        Reset();
    }

    /// <summary>Whether a branch filter comes before LZMA2: liblzma refuses <c>LZMA_SYNC_FLUSH</c> then.</summary>
    internal bool HasBranchFilter => Array.Exists(_filterList, f => f.Id != FilterId.Delta);

    /// <summary>The memory the encoder holds on to, roughly.</summary>
    internal long RetainedBytes => _lzma2.RetainedBytes + _pending.Length;

    /// <summary>Forgets the stream in progress: the next call begins a new one.</summary>
    public void Reset()
    {
        _stage = Stage.StreamHeader;
        _action = ActionRun;
        _records.Clear();
        WriteStreamHeader();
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
    /// <c>LZMA_SYNC_FLUSH</c>. With a branch filter, which liblzma refuses this flush for, it ends the
    /// block, as <see cref="FlushBlock"/> does.
    /// </summary>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> once all of it is written; <see cref="OperationStatus.DestinationTooSmall"/>
    /// when the destination filled first: flush again.
    /// </returns>
    /// <exception cref="InvalidOperationException">Another action is in progress, which must end first.</exception>
    public OperationStatus Flush(Span<byte> destination, out int bytesWritten) =>
        Code([], destination, out _, out bytesWritten, HasBranchFilter ? ActionFullFlush : ActionSyncFlush);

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
                {
                    int count = Math.Min(_pendingLength - _pendingPos, destination.Length - outPos);
                    _pending.AsSpan(_pendingPos, count).CopyTo(destination[outPos..]);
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
                        Stage.StreamHeader => Stage.BlockInit,
                        Stage.BlockHeader => Stage.BlockEncode,
                        _ => Stage.BlockInit,
                    };
                    break;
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
        int size = 1 + 1 + 4 + 3;
        foreach (XzFilter filter in _filterList)
        {
            size += XzFormat.VliSize(filter.Id) + XzFormat.VliSize((ulong)filter.PropertiesSize) + filter.PropertiesSize;
        }

        _headerSize = (size + 3) & ~3;
        Span<byte> header = _pending.AsSpan(0, _headerSize);
        int fields = _headerSize - 4;
        header[0] = (byte)(fields / 4);
        header[1] = (byte)_filterList.Length;
        int pos = 2;
        foreach (XzFilter filter in _filterList)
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
        header[pos++] = Lzma2Encoder.PropertiesByte(_options.DictSize);
        header[pos..fields].Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(header[fields..], Crc32.HashToUInt32(header[..fields]));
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
        _records.Add(((ulong)_headerSize + _compressedSize + (ulong)checkSize, _uncompressedSize));
    }

    private void WriteStreamHeader()
    {
        Span<byte> header = _pending.AsSpan(0, XzFormat.StreamHeaderSize);
        XzFormat.HeaderMagic.CopyTo(header);
        header[6] = 0;
        header[7] = (byte)_check;
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..], Crc32.HashToUInt32(header.Slice(6, 2)));
        _pendingPos = 0;
        _pendingLength = XzFormat.StreamHeaderSize;
    }

    /// <summary>The index of the blocks written, then the stream footer: <c>lzma_index_encoder</c>, <c>lzma_stream_footer_encode</c>.</summary>
    private void WriteTrailer()
    {
        int listSize = 0;
        foreach ((ulong unpadded, ulong uncompressed) in _records)
        {
            listSize += XzFormat.VliSize(unpadded) + XzFormat.VliSize(uncompressed);
        }

        int indexSize = (int)XzFormat.IndexSize((ulong)_records.Count, (ulong)listSize);
        int total = indexSize + XzFormat.StreamHeaderSize;
        if (_pending.Length < total)
        {
            _pending = new byte[Math.Max(total, _pending.Length * 2)];
        }

        Span<byte> index = _pending.AsSpan(0, indexSize);
        int pos = 0;
        index[pos++] = 0;
        pos += WriteVli(index[pos..], (ulong)_records.Count);
        foreach ((ulong unpadded, ulong uncompressed) in _records)
        {
            pos += WriteVli(index[pos..], unpadded);
            pos += WriteVli(index[pos..], uncompressed);
        }

        index[pos..(indexSize - 4)].Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(index[(indexSize - 4)..], Crc32.HashToUInt32(index[..(indexSize - 4)]));
        Span<byte> footer = _pending.AsSpan(indexSize, XzFormat.StreamHeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(footer[4..], (uint)((indexSize / 4) - 1));
        footer[8] = 0;
        footer[9] = (byte)_check;
        BinaryPrimitives.WriteUInt32LittleEndian(footer, Crc32.HashToUInt32(footer.Slice(4, 6)));
        footer[10] = 0x59;
        footer[11] = 0x5A;
        _pendingPos = 0;
        _pendingLength = total;
    }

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
