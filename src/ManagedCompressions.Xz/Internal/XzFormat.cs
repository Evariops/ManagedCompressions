using System;
using System.Security.Cryptography;

namespace ManagedCompressions.Xz.Internal;

/// <summary>The <c>.xz</c> container's constants and fields (<c>xz-file-format.txt</c> 1.2.1).</summary>
internal static class XzFormat
{
    /// <summary>A stream header's and a stream footer's size.</summary>
    public const int StreamHeaderSize = 12;

    /// <summary>The largest value of a VLI, 2^63 - 1: <c>LZMA_VLI_MAX</c>.</summary>
    public const ulong VliMax = long.MaxValue;

    /// <summary>A VLI's bytes, at most: <c>LZMA_VLI_BYTES_MAX</c>.</summary>
    public const int VliBytesMax = 9;

    /// <summary>A block's unpadded size: at least 5 (<c>UNPADDED_SIZE_MIN</c>), at most <c>UNPADDED_SIZE_MAX</c>.</summary>
    public const ulong UnpaddedSizeMin = 5;

    /// <inheritdoc cref="UnpaddedSizeMin"/>
    public const ulong UnpaddedSizeMax = VliMax & ~3UL;

    /// <summary>The magic bytes that start a stream.</summary>
    public static ReadOnlySpan<byte> HeaderMagic => [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00];

    /// <summary>The check's size for each of the 16 IDs: <c>lzma_check_size</c>.</summary>
    public static ReadOnlySpan<byte> CheckSizes => [0, 4, 4, 4, 8, 8, 8, 16, 16, 16, 32, 32, 32, 64, 64, 64];

    /// <summary>Whether the check ID has an algorithm: none, CRC32, CRC64, SHA-256.</summary>
    public static bool IsCheckSupported(int check) => check is 0 or 1 or 4 or 10;

    /// <summary>The bytes of a value as a VLI: <c>lzma_vli_size</c>.</summary>
    public static int VliSize(ulong value)
    {
        int size = 0;
        do
        {
            value >>= 7;
            size++;
        }
        while (value != 0);

        return size;
    }

    /// <summary>How reading a VLI went.</summary>
    public enum Vli
    {
        Ok,

        /// <summary>The input ended inside it.</summary>
        Truncated,

        /// <summary>Not minimal, or longer than 9 bytes.</summary>
        Invalid,
    }

    /// <summary>
    /// Reads a VLI byte by byte, as <c>lzma_vli_decode</c> does: a value of 7 bits a byte, the high bit
    /// set on every byte but the last, at most 9 bytes, the last not zero unless it is the only one.
    /// </summary>
    public static Vli ReadVli(ReadOnlySpan<byte> input, ref int position, out ulong value)
    {
        value = 0;
        for (int i = 0; ; i++)
        {
            if (position >= input.Length)
            {
                return Vli.Truncated;
            }

            byte b = input[position++];
            value |= (ulong)(b & 0x7F) << (7 * i);
            if ((b & 0x80) == 0)
            {
                return b == 0 && i > 0 ? Vli.Invalid : Vli.Ok;
            }

            if (i + 1 == VliBytesMax)
            {
                return Vli.Invalid;
            }
        }
    }

    /// <summary>An index's size from its records: indicator, count, records, CRC32, padded to 4 bytes (<c>index_size</c>).</summary>
    public static ulong IndexSize(ulong count, ulong listSize) => (1 + (ulong)VliSize(count) + listSize + 4 + 3) & ~3UL;

    /// <summary>The dictionary size of LZMA2's properties byte, which must be at most 40 with its top bits clear.</summary>
    public static uint Lzma2DictionarySize(byte properties) =>
        properties == 40 ? uint.MaxValue : (2u | (properties & 1u)) << ((properties / 2) + 11);
}

/// <summary>
/// The index's verification in constant memory, as liblzma's <c>lzma_index_hash</c> makes it: the
/// blocks as decoded and the records as the index lists them each add up to their count, the sums of
/// their sizes and of the sizes' encodings, and a SHA-256 of the pairs in order; the two must agree.
/// </summary>
internal sealed class IndexHash
{
    private readonly IncrementalHash _blocksHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly IncrementalHash _recordsHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public Sums Blocks;
    public Sums Records;

    /// <summary>What a list of blocks adds up to.</summary>
    public struct Sums
    {
        public ulong Count;
        public ulong BlocksSize;
        public ulong UncompressedSize;
        public ulong ListSize;

        public void Add(ulong unpadded, ulong uncompressed)
        {
            BlocksSize += (unpadded + 3) & ~3UL;
            UncompressedSize += uncompressed;
            ListSize += (ulong)(XzFormat.VliSize(unpadded) + XzFormat.VliSize(uncompressed));
            Count++;
        }
    }

    /// <summary>Forgets the stream before.</summary>
    public void Reset()
    {
        Blocks = default;
        Records = default;
        Span<byte> discard = stackalloc byte[32];
        _blocksHash.TryGetHashAndReset(discard, out _);
        _recordsHash.TryGetHashAndReset(discard, out _);
    }

    /// <summary>A block as decoded: <c>lzma_index_hash_append</c>.</summary>
    public void AppendBlock(ulong unpadded, ulong uncompressed)
    {
        Blocks.Add(unpadded, uncompressed);
        Append(_blocksHash, unpadded, uncompressed);
    }

    /// <summary>A record as the index lists it.</summary>
    public void AppendRecord(ulong unpadded, ulong uncompressed)
    {
        Records.Add(unpadded, uncompressed);
        Append(_recordsHash, unpadded, uncompressed);
    }

    /// <summary>Whether the records so far can still describe the blocks: no sum past theirs.</summary>
    public bool RecordsWithinBlocks =>
        Records.BlocksSize <= Blocks.BlocksSize && Records.UncompressedSize <= Blocks.UncompressedSize && Records.ListSize <= Blocks.ListSize;

    /// <summary>Whether the records describe the blocks: the same sums, the same pairs in order.</summary>
    public bool RecordsMatchBlocks()
    {
        if (Records.BlocksSize != Blocks.BlocksSize || Records.UncompressedSize != Blocks.UncompressedSize || Records.ListSize != Blocks.ListSize)
        {
            return false;
        }

        Span<byte> blocks = stackalloc byte[32];
        Span<byte> records = stackalloc byte[32];
        _blocksHash.TryGetHashAndReset(blocks, out _);
        _recordsHash.TryGetHashAndReset(records, out _);
        return blocks.SequenceEqual(records);
    }

    private static void Append(IncrementalHash hash, ulong unpadded, ulong uncompressed)
    {
        Span<byte> pair = stackalloc byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(pair, unpadded);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(pair[8..], uncompressed);
        hash.AppendData(pair);
    }
}
