using System;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Runtime.CompilerServices;

namespace ManagedCompressions.Xz.Internal;

/// <summary>The IDs of a block's filters, in the header's order.</summary>
[InlineArray(4)]
internal struct FilterIds
{
    private ulong _element;
}

/// <summary>What each filter's properties hold: LZMA2's dictionary size, a branch filter's start offset, a delta distance.</summary>
[InlineArray(4)]
internal struct FilterValues
{
    private uint _element;
}

/// <summary>A block header, read.</summary>
internal struct BlockHeader
{
    /// <summary>The header's size, 8 to 1024 bytes.</summary>
    public int Size;

    /// <summary>The compressed size it declares, or <see cref="ulong.MaxValue"/>.</summary>
    public ulong CompressedSize;

    /// <summary>The uncompressed size it declares, or <see cref="ulong.MaxValue"/>.</summary>
    public ulong UncompressedSize;

    /// <summary>The number of filters, 1 to 4, LZMA2 last.</summary>
    public int FilterCount;

    public FilterIds Ids;

    public FilterValues Values;

    /// <summary>LZMA2's dictionary size, as its properties declare it.</summary>
    public readonly uint DictionarySize => Values[FilterCount - 1];

    /// <summary>Whether a branch filter comes before LZMA2.</summary>
    public readonly bool HasBranchFilter
    {
        get
        {
            for (int i = 0; i < FilterCount - 1; i++)
            {
                if (FilterId.IsBranch(Ids[i]))
                {
                    return true;
                }
            }

            return false;
        }
    }
}

/// <summary>
/// The <c>.xz</c> container's headers and footers, read whole and checked in the order liblzma 5.8.4
/// checks them: <c>lzma_stream_header_decode</c>, <c>lzma_block_header_decode</c> and the filter
/// chain's checks, <c>lzma_stream_footer_decode</c> and what <c>stream_decode</c> compares.
/// </summary>
internal static class XzHeaders
{
    /// <summary>A stream header, 12 bytes: magic, flags and their CRC32. The check's ID on success.</summary>
    public static XzError ReadStreamHeader(ReadOnlySpan<byte> header, bool first, bool rejectUnsupportedChecks, out int check)
    {
        check = 0;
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

        check = header[7] & 0x0F;
        return rejectUnsupportedChecks && !XzFormat.IsCheckSupported(check) ? XzError.UnsupportedCheck : XzError.None;
    }

    /// <summary>
    /// A stream footer, 12 bytes: CRC32, backward size, flags, magic; against the size of the index
    /// read and the stream header's check.
    /// </summary>
    public static XzError ReadStreamFooter(ReadOnlySpan<byte> footer, ulong indexSize, int check)
    {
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

        if (((ulong)BinaryPrimitives.ReadUInt32LittleEndian(footer[4..]) + 1) * 4 != indexSize)
        {
            return XzError.BackwardSizeMismatch;
        }

        return (footer[9] & 0x0F) != check ? XzError.StreamFlagsMismatch : XzError.None;
    }

    /// <summary>
    /// A block header, whole (its first byte gives its size): its CRC32, flags, sizes, filter flags and
    /// padding, then the filter chain: LZMA2 last and only there, the branch filters' start offsets
    /// aligned to their instructions.
    /// </summary>
    public static XzError ReadBlockHeader(ReadOnlySpan<byte> header, int check, out BlockHeader block)
    {
        block = default;
        block.Size = header.Length;
        block.CompressedSize = ulong.MaxValue;
        block.UncompressedSize = ulong.MaxValue;
        ReadOnlySpan<byte> fields = header[..^4];
        if (Crc32.HashToUInt32(fields) != BinaryPrimitives.ReadUInt32LittleEndian(header[^4..]))
        {
            return XzError.BlockHeaderChecksum;
        }

        byte flags = fields[1];
        if ((flags & 0x3C) != 0)
        {
            return XzError.UnsupportedBlockHeader;
        }

        int position = 2;
        if ((flags & 0x40) != 0)
        {
            if (XzFormat.ReadVli(fields, ref position, out block.CompressedSize) != XzFormat.Vli.Ok
                || block.CompressedSize == 0
                || block.CompressedSize + (ulong)header.Length + XzFormat.CheckSizes[check] > XzFormat.UnpaddedSizeMax)
            {
                return XzError.BlockHeaderInvalid;
            }
        }

        if ((flags & 0x80) != 0 && XzFormat.ReadVli(fields, ref position, out block.UncompressedSize) != XzFormat.Vli.Ok)
        {
            return XzError.BlockHeaderInvalid;
        }

        // The filter flags: an ID, the size of its properties, the properties.
        block.FilterCount = (flags & 3) + 1;
        for (int i = 0; i < block.FilterCount; i++)
        {
            if (XzFormat.ReadVli(fields, ref position, out ulong id) != XzFormat.Vli.Ok
                || id >= FilterId.ReservedStart
                || XzFormat.ReadVli(fields, ref position, out ulong propertiesSize) != XzFormat.Vli.Ok
                || (ulong)(fields.Length - position) < propertiesSize)
            {
                return XzError.BlockHeaderInvalid;
            }

            ReadOnlySpan<byte> properties = fields.Slice(position, (int)propertiesSize);
            position += (int)propertiesSize;
            block.Ids[i] = id;
            if (id == FilterId.Lzma2)
            {
                if (properties.Length != 1 || (properties[0] & 0xC0) != 0 || properties[0] > 40)
                {
                    return XzError.InvalidFilterProperties;
                }

                block.Values[i] = XzFormat.Lzma2DictionarySize(properties[0]);
            }
            else if (FilterId.IsBranch(id))
            {
                if (properties.Length != 0 && properties.Length != 4)
                {
                    return XzError.InvalidFilterProperties;
                }

                block.Values[i] = properties.Length == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(properties) : 0;
            }
            else if (id == FilterId.Delta)
            {
                if (properties.Length != 1)
                {
                    return XzError.InvalidFilterProperties;
                }

                block.Values[i] = properties[0] + 1u;
            }
            else
            {
                return XzError.UnsupportedFilter;
            }
        }

        while (position < fields.Length)
        {
            if (fields[position++] != 0)
            {
                return XzError.UnsupportedBlockHeader;
            }
        }

        // The chain: LZMA2 last, and only there (lzma_validate_chain); then the filters' own checks.
        for (int i = 0; i < block.FilterCount - 1; i++)
        {
            if (block.Ids[i] == FilterId.Lzma2)
            {
                return XzError.InvalidFilterChain;
            }
        }

        if (block.Ids[block.FilterCount - 1] != FilterId.Lzma2)
        {
            return XzError.InvalidFilterChain;
        }

        for (int i = 0; i < block.FilterCount - 1; i++)
        {
            if (FilterId.IsBranch(block.Ids[i]) && (block.Values[i] & (FilterId.Alignment(block.Ids[i]) - 1)) != 0)
            {
                return XzError.InvalidFilterProperties;
            }
        }

        return XzError.None;
    }
}

/// <summary>
/// The index, read as its bytes arrive, as liblzma's <c>lzma_index_hash_decode</c> reads it: the
/// number of records, then each record, checked against the blocks as it comes, the padding, the
/// comparison once a byte follows it, and the CRC32, byte by byte.
/// </summary>
internal sealed class IndexDecoder
{
    private enum Seq
    {
        Count,
        Unpadded,
        Uncompressed,
        Padding,
        Compare,
        Crc,
        Done,
    }

    private readonly Crc32 _crc = new();
    private readonly IndexHash _hash;
    private Seq _seq;
    private ulong _vli;
    private int _vliBytes;
    private ulong _remaining;
    private ulong _count;
    private ulong _unpadded;
    private int _padding;
    private int _crcPosition;
    private uint _expectedCrc;

    public IndexDecoder(IndexHash hash) => _hash = hash;

    /// <summary>The index of the blocks so far is the one to read: its indicator, a zero, has been read.</summary>
    public void Start()
    {
        _seq = Seq.Count;
        _vli = 0;
        _vliBytes = 0;
        _crc.Reset();
        _crc.Append([0]);
    }

    /// <summary>Whether the index has been read whole, its CRC32 included.</summary>
    public bool IsDone => _seq == Seq.Done;

    /// <summary>Reads what it can of the index from <paramref name="input"/>: <see cref="XzError.None"/> until it is refused.</summary>
    public XzError Decode(ReadOnlySpan<byte> input, ref int position)
    {
        // The CRC32 covers the index from its indicator to its padding, which Run hashes up to.
        int hashed = _seq <= Seq.Compare ? position : -1;
        XzError error = Run(input, ref position, ref hashed);
        if (hashed >= 0)
        {
            _crc.Append(input[hashed..position]);
        }

        return error;
    }

    private XzError Run(ReadOnlySpan<byte> input, ref int position, ref int hashed)
    {
        while (position < input.Length)
        {
            switch (_seq)
            {
                case Seq.Count:
                case Seq.Unpadded:
                case Seq.Uncompressed:
                {
                    // A VLI, byte by byte: lzma_vli_decode with a position.
                    byte b = input[position++];
                    _vli |= (ulong)(b & 0x7F) << (7 * _vliBytes);
                    _vliBytes++;
                    if ((b & 0x80) != 0)
                    {
                        if (_vliBytes == XzFormat.VliBytesMax)
                        {
                            return XzError.IndexInvalid;
                        }

                        break;
                    }

                    if (b == 0 && _vliBytes > 1)
                    {
                        return XzError.IndexInvalid;
                    }

                    ulong value = _vli;
                    _vli = 0;
                    _vliBytes = 0;
                    if (_seq == Seq.Count)
                    {
                        if (value != _hash.Blocks.Count)
                        {
                            return XzError.IndexInvalid;
                        }

                        _count = value;
                        _remaining = value;
                        _seq = value == 0 ? Seq.Padding : Seq.Unpadded;
                        if (_seq == Seq.Padding)
                        {
                            _padding = PaddingSize();
                        }
                    }
                    else if (_seq == Seq.Unpadded)
                    {
                        if (value < XzFormat.UnpaddedSizeMin || value > XzFormat.UnpaddedSizeMax)
                        {
                            return XzError.IndexInvalid;
                        }

                        _unpadded = value;
                        _seq = Seq.Uncompressed;
                    }
                    else
                    {
                        _hash.AppendRecord(_unpadded, value);
                        if (!_hash.RecordsWithinBlocks)
                        {
                            return XzError.IndexInvalid;
                        }

                        if (--_remaining == 0)
                        {
                            _seq = Seq.Padding;
                            _padding = PaddingSize();
                        }
                        else
                        {
                            _seq = Seq.Unpadded;
                        }
                    }

                    break;
                }

                case Seq.Padding:
                    if (_padding == 0)
                    {
                        _seq = Seq.Compare;
                        break;
                    }

                    _padding--;
                    if (input[position++] != 0)
                    {
                        return XzError.IndexInvalid;
                    }

                    break;

                case Seq.Compare:
                    // Once a byte follows the padding: the records against the blocks, then the CRC32.
                    if (!_hash.RecordsMatchBlocks())
                    {
                        return XzError.IndexInvalid;
                    }

                    _crc.Append(input[hashed..position]);
                    hashed = -1;
                    _expectedCrc = _crc.GetCurrentHashAsUInt32();
                    _crcPosition = 0;
                    _seq = Seq.Crc;
                    break;

                case Seq.Crc:
                    if (input[position++] != (byte)(_expectedCrc >> (8 * _crcPosition)))
                    {
                        return XzError.IndexChecksum;
                    }

                    if (++_crcPosition == 4)
                    {
                        _seq = Seq.Done;
                        return XzError.None;
                    }

                    break;

                default:
                    return XzError.None;
            }
        }

        return XzError.None;
    }

    /// <summary>The index padding: to a multiple of four bytes, the CRC32 included.</summary>
    private int PaddingSize() => (int)((4 - ((1 + (ulong)XzFormat.VliSize(_count) + _hash.Records.ListSize + 4) & 3)) & 3);
}
