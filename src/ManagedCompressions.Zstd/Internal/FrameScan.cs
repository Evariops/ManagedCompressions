using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace ManagedCompressions.Zstd.Internal;

/// <summary>A frame found by <see cref="FrameScan"/>: where it lies in the source, and what its header declares.</summary>
/// <param name="Offset">Where the frame starts in the source.</param>
/// <param name="Length">The frame's size, checksum included.</param>
/// <param name="ContentSize">The content size the header declares; -1 when it declares none.</param>
/// <param name="Skippable">A skippable frame, which has no content.</param>
internal readonly record struct FrameSpan(int Offset, int Length, long ContentSize, bool Skippable);

/// <summary>
/// Frames that follow one another in a source, decoded by one worker one after the other: large ones each
/// on its own, small ones together, up to <see cref="FrameScan.GroupMin"/>.
/// </summary>
/// <param name="Offset">Where the first one starts in the source.</param>
/// <param name="Length">Their size in the source, that of the skippable frames between them included.</param>
/// <param name="Place">Where their contents start in the destination.</param>
/// <param name="ContentSize">The size of their contents, as their headers declare it.</param>
internal readonly record struct FrameGroup(int Offset, int Length, int Place, int ContentSize);

/// <summary>
/// The frames of a source, found without decoding them: a zstd frame's header, then its blocks' 3-byte
/// headers, which give each block's size in the source; a skippable frame's declared size. This is
/// what lets frames be decoded on several threads at once: each one's place in the source, and in the
/// destination when every frame declares its content size, is known before any is decoded.
/// </summary>
internal static class FrameScan
{
    /// <summary>
    /// The least a group holds, its source and its content together, but for the last one. A source may hold
    /// nothing but empty frames, of eight or nine bytes each: with something kept for every one, a call would
    /// allocate several times the source; it keeps some bytes for each 16 KiB instead.
    /// </summary>
    internal const int GroupMin = 16 << 10;

    /// <summary>
    /// The zstd frames of <paramref name="source"/>, in groups, each with its place in a destination of
    /// <paramref name="room"/> bytes; null when a frame does not hold together (see <see cref="TryNext"/>),
    /// does not declare its content size, or has no room for the content it declares: decoded one after the
    /// other, the frames then report the first error, or need none of this. The skippable frames, which have
    /// no content, are in no group unless they lie between two frames of one.
    /// </summary>
    public static List<FrameGroup>? Group(ReadOnlySpan<byte> source, int room)
    {
        var groups = new List<FrameGroup>();
        FrameGroup last = default;
        int place = 0;
        for (int at = 0; at < source.Length;)
        {
            if (!TryNext(source, at, out FrameSpan frame) || frame.ContentSize < 0 || frame.ContentSize > room - place)
            {
                return null;
            }

            if (!frame.Skippable)
            {
                int size = (int)frame.ContentSize;
                if (last.Length != 0 && (long)last.Length + last.ContentSize < GroupMin)
                {
                    last = last with { Length = at + frame.Length - last.Offset, ContentSize = last.ContentSize + size };
                }
                else
                {
                    if (last.Length != 0)
                    {
                        groups.Add(last);
                    }

                    last = new FrameGroup(at, frame.Length, place, size);
                }

                place += size;
            }

            at += frame.Length;
        }

        if (last.Length != 0)
        {
            groups.Add(last);
        }

        return groups;
    }

    /// <summary>
    /// The frame at <paramref name="at"/> in <paramref name="source"/>; false when it does not hold together
    /// (an unknown magic number, an invalid header, a reserved block type, a block larger than the frame
    /// allows, a frame that the source ends inside of): decoding it then reports its error, exactly as the
    /// decoder's frame-by-frame loop would.
    /// </summary>
    public static bool TryNext(ReadOnlySpan<byte> source, int at, out FrameSpan frame)
    {
        frame = default;
        ReadOnlySpan<byte> rest = source.Slice(at);
        if (rest.Length < 4)
        {
            return false;
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(rest);
        if ((magic & FrameFormat.SkippableMagicMask) == FrameFormat.SkippableMagic)
        {
            if (rest.Length < FrameFormat.SkippableHeaderSize)
            {
                return false;
            }

            ulong size = FrameFormat.SkippableHeaderSize + (ulong)BinaryPrimitives.ReadUInt32LittleEndian(rest.Slice(4));
            if (size > (ulong)rest.Length)
            {
                return false;
            }

            frame = new FrameSpan(at, (int)size, 0, Skippable: true);
            return true;
        }

        if (magic != FrameFormat.Magic || FrameHeader.Parse(rest, out FrameHeader header) != ZstdError.None)
        {
            return false;
        }

        int length = Blocks(rest, header);
        if (length < 0)
        {
            return false;
        }

        long contentSize = header.HasContentSize && header.ContentSize <= int.MaxValue ? (long)header.ContentSize : -1;
        frame = new FrameSpan(at, length, contentSize, Skippable: false);
        return true;
    }

    /// <summary>The frame's size, from its blocks' headers and its checksum; -1 when they do not hold together.</summary>
    private static int Blocks(ReadOnlySpan<byte> frame, in FrameHeader header)
    {
        int at = header.HeaderSize;
        while (true)
        {
            if (frame.Length - at < FrameFormat.BlockHeaderSize)
            {
                return -1;
            }

            int blockHeader = frame[at] | (frame[at + 1] << 8) | (frame[at + 2] << 16);
            int type = (blockHeader >> 1) & 3;
            int size = blockHeader >> 3;
            at += FrameFormat.BlockHeaderSize;
            if (type == 3 || size > header.BlockSizeMax)
            {
                return -1;
            }

            // A raw or compressed block holds its size in the source; an RLE block, one byte.
            int stored = type == 1 ? 1 : size;
            if (stored > frame.Length - at)
            {
                return -1;
            }

            at += stored;
            if ((blockHeader & 1) != 0)
            {
                break;
            }
        }

        if (header.HasChecksum)
        {
            if (frame.Length - at < FrameFormat.ChecksumSize)
            {
                return -1;
            }

            at += FrameFormat.ChecksumSize;
        }

        return at;
    }
}
