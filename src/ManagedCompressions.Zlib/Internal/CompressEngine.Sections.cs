using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// The engine compressing one section of a stream cut into sections, each of which another engine may
/// compress at the same time: <see cref="ZlibCompressor.CompressAsync"/>.
/// </summary>
/// <remarks>
/// A section's matches reach back into the content before it, whose positions are recorded in the tables
/// first, so that a cut costs next to nothing in size. Every section but the last ends as a sync flush
/// does, on a byte, so that the sections one after the other are one stream.
/// </remarks>
internal sealed unsafe partial class CompressEngine
{
    /// <summary>
    /// The content of a section, but the last: the same whatever the processors, which the stream then
    /// does not depend on.
    /// </summary>
    public const int SectionSize = 1 << 18;

    /// <summary>The bytes before a section its matches may reach: the window.</summary>
    public int HistorySize => 1 << WindowLog;

    /// <summary>
    /// The most a section takes. The last, the bound of a raw stream of its content. The others,
    /// <see cref="SectionSize"/> bytes, 128 more: 5 for each block of stored bytes, 17 at most since each
    /// but the last covers 16,383 bytes, and 5 for the empty block that ends the section.
    /// </summary>
    public static int SectionCapacity(int length, bool last) =>
        last ? (int)ZlibCompressor.MaxCompressedLength(length, ZlibFormat.Deflate) : length + (length >> 11);

    /// <summary>
    /// Compresses the bytes of <paramref name="source"/> past the first <paramref name="history"/>, which
    /// come before them in the content, into the blocks of a section at the start of
    /// <paramref name="destination"/>, which has <see cref="SectionCapacity"/> bytes: their size.
    /// </summary>
    public int CompressSection(ReadOnlySpan<byte> source, int history, Span<byte> destination, bool last)
    {
        Debug.Assert(Level > 0, "level 0 has nothing to share out");
        MakeRoom(source.Length);
        int written;
        fixed (byte* src = &MemoryMarshal.GetReference(source))
        fixed (byte* dst = &MemoryMarshal.GetReference(destination))
        {
            var o = new BitOutput(dst, dst + destination.Length);
            Record(src, history, source.Length);
            Invariant.Require(WriteBlocks(ref o, src, history, source.Length, last));
            if (last)
            {
                o.Align();
            }
            else
            {
                WriteSyncMarker(ref o);
            }

            written = (int)(o.Next - dst);
        }

        _base += source.Length + (1 << WindowLog) + 1;
        GC.KeepAlive(this);
        return written;
    }

    /// <summary>The header of the stream at the start of <paramref name="destination"/>: its size, or -1 when it does not fit.</summary>
    public int WriteHeader(Span<byte> destination)
    {
        fixed (byte* dst = &MemoryMarshal.GetReference(destination))
        {
            var o = new BitOutput(dst, dst + destination.Length);
            return WriteHeader(ref o) ? (int)(o.Next - dst) : -1;
        }
    }

    /// <summary>
    /// The trailer of a stream of <paramref name="size"/> bytes whose checksum is <paramref name="check"/>,
    /// at the start of <paramref name="destination"/>: its size, or -1 when it does not fit.
    /// </summary>
    public int WriteTrailer(Span<byte> destination, uint check, uint size)
    {
        fixed (byte* dst = &MemoryMarshal.GetReference(destination))
        {
            var o = new BitOutput(dst, dst + destination.Length);
            return WriteTrailer(ref o, check, size) ? (int)(o.Next - dst) : -1;
        }
    }

    /// <summary>
    /// Records in the tables the first <paramref name="history"/> positions of <paramref name="src"/>, as
    /// a search that took no match there would, up to the last that <paramref name="end"/> leaves room to read.
    /// </summary>
    private void Record(byte* src, int history, int end)
    {
        if (Strategy is ZlibStrategy.HuffmanOnly or ZlibStrategy.RunLengthEncoding)
        {
            return;
        }

        int limit = Math.Min(history, end - SearchMargin);
        int baseShift = _base;
        fixed (int* three = _three)
        {
            if (Config.Ways != 0)
            {
                RecordInBuckets(src, limit);
            }
            else if (Config.Rows)
            {
                fixed (int* positions = _rowPositions)
                fixed (byte* tags = _rowTags)
                fixed (byte* rowHeads = _rowHeads)
                {
                    RowTables tables = new()
                    {
                        Positions = positions, Tags = tags, Heads = rowHeads, Start = src - baseShift, Shift = 32 - _rowBits - RowTagBits,
                    };
                    tables.Insert(src, src + limit);
                }
            }
            else
            {
                fixed (int* head = _head)
                fixed (ushort* chain = _chain)
                {
                    for (int q = 0; q < limit; q++)
                    {
                        Insert(src, q, head, chain, _hashShift, _windowMask, _maxDistance, baseShift);
                    }
                }
            }

            if (three != null)
            {
                // The matches of three bytes are near: only the last positions can serve.
                for (int q = Math.Max(0, history - FarForThree); q < limit; q++)
                {
                    three[Hash3(src + q)] = q + baseShift;
                }
            }
        }
    }
}
