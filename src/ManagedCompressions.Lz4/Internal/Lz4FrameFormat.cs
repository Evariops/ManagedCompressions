using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;

namespace ManagedCompressions.Lz4.Internal;

/// <summary>The LZ4 frame format's constants and descriptor, as <c>doc/lz4_Frame_format.md</c> 1.6.5 and <c>lz4frame.c</c> define them.</summary>
internal static class Lz4FrameFormat
{
    public const uint Magic = 0x184D2204;

    /// <summary>A skippable frame's magic number, its low four bits masked: 0x184D2A50 to 0x184D2A5F.</summary>
    public const uint SkippableMagic = 0x184D2A50;

    public const uint SkippableMask = 0xFFFFFFF0;

    public const uint LegacyMagic = 0x184C2102;

    public const int MagicSize = 4;

    /// <summary>Magic number, FLG, BD and HC: what an LZ4 frame's header holds at least (<c>minFHSize</c>).</summary>
    public const int MinHeaderSize = 7;

    /// <summary>With the content size and the dictionary identifier (<c>maxFHSize</c>).</summary>
    public const int MaxHeaderSize = 19;

    public const int BlockHeaderSize = 4;

    public const int ChecksumSize = 4;

    public const uint UncompressedFlag = 0x80000000;

    /// <summary>A legacy frame's blocks decode to 8 MiB each, the last to less.</summary>
    public const int LegacyBlockSize = 8 << 20;

    /// <summary>The largest compressed legacy block, <c>LZ4_COMPRESSBOUND(LEGACY_BLOCKSIZE)</c>: past it, the four bytes start the next frame.</summary>
    public const int LegacyMaxCompressedSize = LegacyBlockSize + (LegacyBlockSize / 255) + 16;

    /// <summary>The content of 64 KiB a linked block may reach back into.</summary>
    public const int HistorySize = 64 * 1024;

    // FLG's bits.
    public const int FlagIndependent = 1 << 5;
    public const int FlagBlockChecksum = 1 << 4;
    public const int FlagContentSize = 1 << 3;
    public const int FlagContentChecksum = 1 << 2;
    public const int FlagReserved = 1 << 1;
    public const int FlagDictionaryId = 1;

    /// <summary>The block maximum size of a descriptor's code, 4 to 7: <c>LZ4F_getBlockSize</c>.</summary>
    public static int BlockSize(int id) => 1 << (8 + (2 * id));

    /// <summary>The length of the header FLG announces: magic number, descriptor and checksum.</summary>
    public static int HeaderLength(byte flg) =>
        MinHeaderSize + ((flg & FlagContentSize) != 0 ? 8 : 0) + ((flg & FlagDictionaryId) != 0 ? 4 : 0);

    /// <summary>
    /// The second byte of the XXH32 of the descriptor, its checksum excluded: <c>LZ4F_headerChecksum</c>.
    /// A descriptor holds 2 to 14 bytes, below XXH32's stripes of 16: its short path, written out.
    /// </summary>
    public static byte HeaderChecksum(ReadOnlySpan<byte> descriptor)
    {
        Debug.Assert(descriptor.Length < 16, "a descriptor is shorter than a stripe");
        const uint Prime1 = 0x9E3779B1;
        const uint Prime2 = 0x85EBCA77;
        const uint Prime3 = 0xC2B2AE3D;
        const uint Prime4 = 0x27D4EB2F;
        const uint Prime5 = 0x165667B1;
        uint h = Prime5 + (uint)descriptor.Length;
        int i = 0;
        for (; i + 4 <= descriptor.Length; i += 4)
        {
            h += BinaryPrimitives.ReadUInt32LittleEndian(descriptor[i..]) * Prime3;
            h = BitOperations.RotateLeft(h, 17) * Prime4;
        }

        for (; i < descriptor.Length; i++)
        {
            h += descriptor[i] * Prime5;
            h = BitOperations.RotateLeft(h, 11) * Prime1;
        }

        h ^= h >> 15;
        h *= Prime2;
        h ^= h >> 13;
        h *= Prime3;
        h ^= h >> 16;
        return (byte)(h >> 8);
    }

    /// <summary>What <c>LZ4F_decodeHeader</c> checks of FLG once it holds the minimal header: the reserved bit, then the version.</summary>
    public static Lz4Error CheckFlags(byte flg) =>
        (flg & FlagReserved) != 0 ? Lz4Error.ReservedFlagSet
        : (flg >> 6) != 1 ? Lz4Error.HeaderVersionWrong
        : Lz4Error.None;

    /// <summary>
    /// The rest of <c>LZ4F_decodeHeader</c>, on the whole header (magic number included), whose FLG
    /// passed <see cref="CheckFlags"/>: BD's reserved bit, its block size, its low reserved bits, then
    /// the header's checksum.
    /// </summary>
    public static Lz4Error Decode(ReadOnlySpan<byte> header, out Lz4FrameInfo info)
    {
        info = default;
        byte flg = header[4];
        byte bd = header[5];
        int blockSizeId = (bd >> 4) & 7;
        if ((bd & 0x80) != 0)
        {
            return Lz4Error.ReservedFlagSet;
        }

        if (blockSizeId < 4)
        {
            return Lz4Error.MaxBlockSizeInvalid;
        }

        if ((bd & 0x0F) != 0)
        {
            return Lz4Error.ReservedFlagSet;
        }

        int length = HeaderLength(flg);
        if (HeaderChecksum(header[4..(length - 1)]) != header[length - 1])
        {
            return Lz4Error.HeaderChecksumInvalid;
        }

        ulong? contentSize = (flg & FlagContentSize) != 0 ? BinaryPrimitives.ReadUInt64LittleEndian(header[6..]) : null;
        uint? dictionaryId = (flg & FlagDictionaryId) != 0 ? BinaryPrimitives.ReadUInt32LittleEndian(header[(length - 5)..]) : null;
        info = new Lz4FrameInfo(
            Lz4FrameKind.Frame,
            length,
            (Lz4BlockSize)blockSizeId,
            (flg & FlagIndependent) != 0,
            (flg & FlagBlockChecksum) != 0,
            (flg & FlagContentChecksum) != 0,
            contentSize,
            dictionaryId);
        return Lz4Error.None;
    }
}
