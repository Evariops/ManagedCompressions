using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// The search of levels 4 to 8: rows of the last <see cref="RowEntries"/> positions of a hash, and a byte
/// more of each one's hash, its tag. One vector comparison of the tags leaves the positions worth a look,
/// where a chain loads each position to find the next, most of them from another cache line. A search never
/// sees past its row, which level 9, whose chains go 512 deep, would lose 1.4 % of its ratio to.
/// </summary>
internal sealed unsafe partial class CompressEngine
{
    /// <summary>A search that finds nothing skips a position more for every 1 &lt;&lt; RowStepLog literals since the last match.</summary>
    private const int RowStepLog = 8;

    /// <summary>The tables of a search and the input's bounds, in one place in the frame: the search's registers are for its loop.</summary>
    private struct RowTables
    {
        public uint* Rows;
        public int* Three;

        /// <summary>The position p of the tables is at Start + p.</summary>
        public byte* Start;
        public byte* End;
        public int MaxDistance;
        public int Shift;
        public int Nice;

        /// <summary>Where the last match found is.</summary>
        public byte* Match;

        /// <summary>
        /// The longest match for <paramref name="ip"/> among the positions of its row with its tag, the latest
        /// first, <paramref name="candidates"/> at most, longer than <paramref name="length"/>: its length,
        /// and where it is in <see cref="Match"/>; or <paramref name="length"/>. <paramref name="ip"/> goes
        /// into its row.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public int Search(byte* ip, int length, int candidates)
        {
            uint bytes = Unsafe.ReadUnaligned<uint>(ip);
            uint hash = (bytes * 2654435761u) >> Shift;
            uint* row = Rows + ((nuint)(hash >> RowTagBits) * RowEntries);
            uint entry = (uint)(ip - Start) + (hash << RowTagShift);
            uint found = RowCandidates(row, entry, (uint)MaxDistance);
            if (found == 0)
            {
                PushInRow(row, entry);
                return length;
            }

            int max = (int)Math.Min(MaxMatch, End - ip);
            if (length < max)
            {
                do
                {
                    // The four bytes that end a match one longer: a candidate without them is passed over.
                    byte* match = ip - (entry - row[(uint)BitOperations.TrailingZeroCount(found)]);
                    Bounds.Within(ip + length - 3, 4, Start, End);
                    if (Unsafe.ReadUnaligned<uint>(match + length - 3) == Unsafe.ReadUnaligned<uint>(ip + length - 3))
                    {
                        int longer = MatchLength(ip, match, max);
                        if (longer > length)
                        {
                            length = longer;
                            Match = match;
                            if (length >= Nice || length == max)
                            {
                                break;
                            }
                        }
                    }

                    found &= found - 1;
                }
                while (--candidates != 0 && found != 0);
            }

            PushInRow(row, entry);
            return length;
        }

        /// <summary>
        /// The match at the last position of the three bytes at <paramref name="ip"/>, of which the rows, of
        /// four, know nothing, near enough for its distance to be worth it: its length, or 0.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int SearchThree(byte* ip)
        {
            uint hash = Hash3(ip);
            int at = (int)(ip - Start);
            int near = Three[hash];
            Three[hash] = at;
            if ((uint)(at - near - 1) < (uint)Math.Min(FarForThree, MaxDistance)
                && ((Unsafe.ReadUnaligned<uint>(Start + near) ^ Unsafe.ReadUnaligned<uint>(ip)) & 0xFFFFFF) == 0)
            {
                Match = Start + near;
                return MatchLength(ip, Match, (int)Math.Min(MaxMatch, End - ip));
            }

            return 0;
        }

        /// <summary>Records the positions from <paramref name="p"/> to <paramref name="to"/>.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Insert(byte* p, byte* to)
        {
            int shift = Shift;
            byte* start = Start;
            uint* rows = Rows;
            for (byte* q = p; q < to; q++)
            {
                uint hash = (Unsafe.ReadUnaligned<uint>(q) * 2654435761u) >> shift;
                PushInRow(rows + ((nuint)(hash >> RowTagBits) * RowEntries), (uint)(q - start) + (hash << RowTagShift));
            }

            int* three = Three;
            if (three != null)
            {
                for (byte* q = p; q < to; q++)
                {
                    three[Hash3(q)] = (int)(q - start);
                }
            }
        }
    }

    /// <summary>The place of an entry's tag: above the 24 bits its position is known to.</summary>
    private const int RowTagShift = 24;

    /// <summary>The rows, from the first line of cache of their array on.</summary>
    private uint* Rows64() => (uint*)(((nuint)Pointer(_rows) + 63) & ~(nuint)63);

    /// <summary>
    /// Makes sure, before the rows are searched and filled from the position <paramref name="at"/> on, by one
    /// block at most, that none of their entries becomes 2^24 positions old, which would be taken for new.
    /// </summary>
    /// <remarks>
    /// Every 2^23 positions, the entries past the window are made a window old. A block takes at most
    /// <see cref="BlockSymbols"/> matches of <see cref="MaxMatch"/> bytes, half as many positions.
    /// </remarks>
    private void SweepRows(int at)
    {
        uint since = (uint)(at - _rowsSwept);
        if (since < 1 << (RowTagShift - 1))
        {
            return;
        }

        uint farthest = since < (1 << RowTagShift) - (uint)(2 << WindowLog) ? (uint)_maxDistance : 0;
        uint past = (uint)(at - _maxDistance - 1);
        foreach (ref uint entry in _rows.AsSpan())
        {
            uint age = ((uint)at - entry) & ((1u << RowTagShift) - 1);
            if (age > farthest)
            {
                entry = past;
            }
        }

        _rowsSwept = at;
    }

    /// <summary>Brings the positions of the rows down by <paramref name="delta"/>, their ages the same.</summary>
    private void LowerRows(int delta)
    {
        foreach (ref uint entry in _rows.AsSpan())
        {
            entry -= (uint)delta;
        }

        _rowsSwept -= delta;
    }

    /// <summary>
    /// The entries of <paramref name="row"/> with the tag of <paramref name="wanted"/>, at most
    /// <paramref name="maxDistance"/> before it, a bit each, the latest first: less an entry of the same tag,
    /// <paramref name="wanted"/> is their distance, and of another, 2^24 more at least. The same whatever the
    /// processor's vectors, so that the stream does not depend on them.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint RowCandidates(uint* row, uint wanted, uint maxDistance)
    {
        if (Vector512.IsHardwareAccelerated)
        {
            return (uint)Vector512.LessThanOrEqual(Vector512.Create(wanted) - Vector512.Load(row), Vector512.Create(maxDistance)).ExtractMostSignificantBits();
        }

        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<uint> wanted256 = Vector256.Create(wanted);
            Vector256<uint> farthest256 = Vector256.Create(maxDistance);
            return Vector256.LessThanOrEqual(wanted256 - Vector256.Load(row), farthest256).ExtractMostSignificantBits()
                | (Vector256.LessThanOrEqual(wanted256 - Vector256.Load(row + 8), farthest256).ExtractMostSignificantBits() << 8);
        }

        if (Vector128.IsHardwareAccelerated)
        {
            // Narrowed to a byte an entry first: extracting a vector's bits is several instructions on Arm.
            Vector128<uint> wanted128 = Vector128.Create(wanted);
            Vector128<uint> farthest128 = Vector128.Create(maxDistance);
            Vector128<ushort> first = Vector128.Narrow(
                Vector128.LessThanOrEqual(wanted128 - Vector128.Load(row), farthest128),
                Vector128.LessThanOrEqual(wanted128 - Vector128.Load(row + 4), farthest128));
            Vector128<ushort> last = Vector128.Narrow(
                Vector128.LessThanOrEqual(wanted128 - Vector128.Load(row + 8), farthest128),
                Vector128.LessThanOrEqual(wanted128 - Vector128.Load(row + 12), farthest128));
            return Vector128.Narrow(first, last).ExtractMostSignificantBits();
        }

        uint candidates = 0;
        for (int i = 0; i < RowEntries; i++)
        {
            candidates |= (wanted - row[i] <= maxDistance ? 1u : 0u) << i;
        }

        return candidates;
    }

    /// <summary>A new entry first in its row, the others moved by one place, the oldest out.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PushInRow(uint* row, uint entry)
    {
        if (Avx512F.IsSupported && Vector512.IsHardwareAccelerated)
        {
            Avx512F.AlignRight32(Vector512.Load(row), Vector512.Create(entry), 15).Store(row);
        }
        else if (Avx2.IsSupported)
        {
            Vector256<uint> turn = Vector256.Create(7u, 0, 1, 2, 3, 4, 5, 6);
            Vector256<uint> first = Avx2.PermuteVar8x32(Vector256.Load(row), turn);
            Vector256<uint> last = Avx2.PermuteVar8x32(Vector256.Load(row + 8), turn);
            Avx2.Blend(first, Vector256.Create(entry), 1).Store(row);
            Avx2.Blend(last, first, 1).Store(row + 8);
        }
        else
        {
            new ReadOnlySpan<uint>(row, RowEntries - 1).CopyTo(new Span<uint>(row + 1, RowEntries - 1));
            *row = entry;
        }
    }

    /// <summary>
    /// The matches from <paramref name="position"/>, each held back while the next position has a longer one
    /// (RFC 1951, section 4). Returns where it stopped: at <paramref name="stop"/> or past it by a match, or
    /// with the block full.
    /// </summary>
    private int Rows(byte* src, int position, int stop, int end)
    {
        SweepRows(_base + position);
        fixed (int* three = _three)
        {
            Gathered block = OpenBlock();
            MatchConfig config = Config;
            RowTables tables = new()
            {
                Rows = Rows64(), Three = three, Start = src - _base, End = src + end, MaxDistance = _maxDistance, Shift = 32 - _rowBits - RowTagBits, Nice = config.Nice,
            };

            // No earlier than the position: a pointer before an empty input's, null, would be past every other.
            byte* limit = src + Math.Max(position, Math.Min(stop, end - SearchMargin));
            int shortest = ShortestMatch;
            int shorter = Math.Max(3, shortest - 1);
            bool threes = three != null;
            byte* ip = src + position;
            byte* anchor = ip;

            // The search ends where the literals since the last match would leave no room for a match.
            byte* searchEnd = Earliest(limit, anchor + (BlockSymbols - block.Symbols));
            while (ip < searchEnd)
            {
                int length = tables.Search(ip, shorter, config.MaxChain);
                if (length == shorter)
                {
                    length = threes ? tables.SearchThree(ip) : 0;
                    if (length < shortest)
                    {
                        ip += 1 + ((ip - anchor) >> RowStepLog);
                        continue;
                    }
                }
                else if (threes)
                {
                    three[Hash3(ip)] = (int)(ip - tables.Start);
                }

                byte* match = tables.Match;
                byte* next = ip + 1;
                while (length < config.LazyLimit && next < searchEnd)
                {
                    int longer = tables.Search(next, length, length >= config.Good ? config.MaxChain >> 2 : config.MaxChain);
                    if (threes)
                    {
                        three[Hash3(next)] = (int)(next - tables.Start);
                    }

                    next++;
                    if (longer == length)
                    {
                        break;
                    }

                    // A longer match much further off costs more bits of distance than its bytes save.
                    if ((4 * (longer - length)) + BitOperations.Log2((uint)(ip - match)) - BitOperations.Log2((uint)(next - 1 - tables.Match)) <= 2)
                    {
                        break;
                    }

                    length = longer;
                    match = tables.Match;
                    ip = next - 1;
                }

                CopyLiterals(ref block, anchor, (int)(ip - anchor));
                block.Match(length, (int)(ip - match));
                ip += length;
                anchor = ip;
                if (ip >= limit)
                {
                    if (next < limit)
                    {
                        tables.Insert(next, limit);
                    }

                    break;
                }

                tables.Insert(next, ip);
                searchEnd = Earliest(limit, anchor + (BlockSymbols - block.Symbols));
            }

            // The literals since the last match, to the end of the input or of the block.
            position = Tail(src, (int)(anchor - src), stop, ref block);
            CloseBlock(ref block);
            return position;
        }
    }
}
