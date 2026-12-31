using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// The search of levels 4 to 8: rows of the last <see cref="RowEntries"/> positions of a hash, and a byte
/// more of each one's hash, its tag. One vector comparison of the tags leaves the positions worth a look,
/// where a chain loads each position to find the next, most of them from another cache line.
/// </summary>
/// <remarks>
/// A search never sees past its row, and in rows of four bytes the matches of four bytes crowd out the longer
/// ones further off. Level 9 therefore has rows of seven bytes too, twice as long, searched first: what the
/// rows of four then add is near, as a short match has to be to be worth its distance.
/// </remarks>
internal sealed unsafe partial class CompressEngine
{
    /// <summary>A search that finds nothing skips a position more for every 1 &lt;&lt; RowStepLog literals since the last match.</summary>
    private const int RowStepLog = 8;

    /// <summary>
    /// The positions of a match from which on those that would not stay in their rows are looked for: with
    /// fewer, there are none or too few to be worth it.
    /// </summary>
    private const int LongInsert = 64;

    /// <summary>Whether a level searches rows of seven bytes too, as a type argument of the search.</summary>
    private interface IDepth
    {
        static abstract bool Deep { get; }
    }

    private readonly struct FourBytes : IDepth
    {
        public static bool Deep => false;
    }

    private readonly struct FourAndSevenBytes : IDepth
    {
        public static bool Deep => true;
    }

    /// <summary>The tables of a search and the input's bounds, in one place in the frame: the search's registers are for its loop.</summary>
    private struct RowTables
    {
        public uint* Rows;

        /// <summary>The rows of seven bytes, of twice <see cref="RowEntries"/>; null when they do not serve.</summary>
        public uint* LongRows;
        public int* Three;

        /// <summary>The position p of the tables is at Start + p.</summary>
        public byte* Start;
        public byte* End;
        public int MaxDistance;
        public int Shift;
        public int Nice;

        /// <summary>Where the last match found is.</summary>
        public byte* Match;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Search<TDepth>(byte* ip, int length, int candidates)
            where TDepth : IDepth =>
            Search(ip, TDepth.Deep ? SearchLong(ip, length) : length, candidates);

        /// <summary>As <see cref="Search(byte*, int, int)"/>, in the rows of seven bytes, all of whose candidates are looked at.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private int SearchLong(byte* ip, int length)
        {
            uint* row = LongRow(ip, LongRows, Shift, out uint tag);
            uint entry = (uint)(ip - Start) + tag;
            uint maxDistance = (uint)MaxDistance;
            uint found = RowCandidates(row, entry, maxDistance) | (RowCandidates(row + RowEntries, entry, maxDistance) << RowEntries);
            int max = (int)Math.Min(MaxMatch, End - ip);
            while (found != 0 && length < max)
            {
                byte* match = ip - (entry - row[(uint)BitOperations.TrailingZeroCount(found)]);
                found &= found - 1;
                Bounds.Within(ip + length - 3, 4, Start, End);
                if (Unsafe.ReadUnaligned<uint>(match + length - 3) == Unsafe.ReadUnaligned<uint>(ip + length - 3))
                {
                    int longer = MatchLength(ip, match, max);
                    if (longer > length)
                    {
                        length = longer;
                        Match = match;
                    }
                }
            }

            PushInRow(row, entry, twice: true);
            return length;
        }

        /// <summary>The row of the seven bytes at <paramref name="p"/>, among half as many as of four bytes, and their tag in its place.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint* LongRow(byte* p, uint* rows, int shift, out uint tag)
        {
            ulong hash = ((Unsafe.ReadUnaligned<ulong>(p) << 8) * 0x9E3779B185EBCA87UL) >> (33 + shift);
            tag = (uint)hash << RowTagShift;
            return rows + ((nuint)(hash >> RowTagBits) * (2 * RowEntries));
        }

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
                PushInRow(row, entry, twice: false);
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

            PushInRow(row, entry, twice: false);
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

        /// <summary>
        /// Records the positions from <paramref name="p"/> to <paramref name="to"/>, eight bytes at least before
        /// the input's end, of a match at <paramref name="distance"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Insert(byte* p, byte* to, nint distance)
        {
            if (to - p > LongInsert)
            {
                InsertLong(p, to, distance);
                return;
            }

            int shift = Shift;
            byte* start = Start;
            uint* rows = Rows;
            for (byte* q = p; q < to; q++)
            {
                uint hash = (Unsafe.ReadUnaligned<uint>(q) * 2654435761u) >> shift;
                PushInRow(rows + ((nuint)(hash >> RowTagBits) * RowEntries), (uint)(q - start) + (hash << RowTagShift), twice: false);
            }

            uint* longRows = LongRows;
            if (longRows != null)
            {
                for (byte* q = p; q < to; q++)
                {
                    uint* row = LongRow(q, longRows, shift, out uint tag);
                    PushInRow(row, (uint)(q - start) + tag, twice: true);
                }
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

        /// <summary>As <see cref="Insert"/>, the positions that would not stay in their rows left out.</summary>
        /// <remarks>
        /// A match repeats the bytes a distance before: a position whose bytes come back in it as often as a
        /// row has entries would be out of its row by the end, and is not put there. Nor are the first positions
        /// of a long run of one byte, all of which go to the same row, each push waiting for the one before.
        /// </remarks>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void InsertLong(byte* p, byte* to, nint distance)
        {
            int shift = Shift;
            byte* start = Start;
            uint* rows = Rows;
            for (byte* q = Latest(p, to, sizeof(uint), RowEntries * distance); q < to;)
            {
                q = LatestInRun(q, to, sizeof(uint), RowEntries);
                for (byte* part = Earliest(to, q + RowEntries); q < part; q++)
                {
                    uint hash = (Unsafe.ReadUnaligned<uint>(q) * 2654435761u) >> shift;
                    PushInRow(rows + ((nuint)(hash >> RowTagBits) * RowEntries), (uint)(q - start) + (hash << RowTagShift), twice: false);
                }
            }

            uint* longRows = LongRows;
            if (longRows != null)
            {
                for (byte* q = Latest(p, to, 7, 2 * RowEntries * distance); q < to;)
                {
                    q = LatestInRun(q, to, 7, 2 * RowEntries);
                    for (byte* part = Earliest(to, q + (2 * RowEntries)); q < part; q++)
                    {
                        uint* row = LongRow(q, longRows, shift, out uint tag);
                        PushInRow(row, (uint)(q - start) + tag, twice: true);
                    }
                }
            }

            int* three = Three;
            if (three != null)
            {
                for (byte* q = Latest(p, to, 3, distance); q < to; q++)
                {
                    three[Hash3(q)] = (int)(q - start);
                }
            }
        }

        /// <summary>
        /// The first position from <paramref name="p"/> on whose <paramref name="bytes"/> do not come back
        /// <paramref name="span"/> further on, before <paramref name="to"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte* Latest(byte* p, byte* to, int bytes, nint span)
        {
            nint skipped = (nint)(to - p) - (bytes - 1) - span;
            return skipped > 0 ? p + skipped : p;
        }

        /// <summary>
        /// As <see cref="Latest"/>, in the run of one byte at <paramref name="p"/>: the first position whose
        /// <paramref name="bytes"/> do not come back at each of the <paramref name="entries"/> that follow it.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte* LatestInRun(byte* p, byte* to, int bytes, int entries) =>
            to - p <= entries ? p : Latest(p, p + 1 + MatchLength(p + 1, p, (int)(to - p) + bytes - 2), bytes, entries);
    }

    /// <summary>The place of an entry's tag: above the 24 bits its position is known to.</summary>
    private const int RowTagShift = 24;

    /// <summary>The rows of an array, from its first line of cache on; null if it has none.</summary>
    private static uint* FirstRow(uint[] rows) => rows.Length == 0 ? null : (uint*)(((nuint)Pointer(rows) + 63) & ~(nuint)63);

    /// <summary>An array of <paramref name="rows"/> rows of <paramref name="lines"/> lines each, pinned, and a line more to begin at one.</summary>
    private static uint[] AllocateRows(int rows, int lines) => GC.AllocateArray<uint>(((rows * lines) + 1) * RowEntries, pinned: true);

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
        Sweep(_rows, (uint)at, farthest, past);
        Sweep(_longRows, (uint)at, farthest, past);
        _rowsSwept = at;
    }

    private static void Sweep(Span<uint> entries, uint at, uint farthest, uint past)
    {
        foreach (ref uint entry in entries)
        {
            // Every entry is before at: one whose age reads 0 is 2^24 positions old, or a multiple of it.
            uint age = (at - entry) & ((1u << RowTagShift) - 1);
            if (age - 1 >= farthest)
            {
                entry = past;
            }
        }
    }

    /// <summary>Brings the positions of the rows down by <paramref name="delta"/>, their ages the same.</summary>
    private void LowerRows(int delta)
    {
        foreach (ref uint entry in _rows.AsSpan())
        {
            entry -= (uint)delta;
        }

        foreach (ref uint entry in _longRows.AsSpan())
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

    /// <summary>
    /// A new entry first in its row, of two lines if <paramref name="twice"/>, the others moved by one place,
    /// the oldest out.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PushInRow(uint* row, uint entry, bool twice)
    {
        if (Avx512F.IsSupported && Vector512.IsHardwareAccelerated)
        {
            Vector512<uint> line = Vector512.Load(row);
            Avx512F.AlignRight32(line, Vector512.Create(entry), 15).Store(row);
            if (twice)
            {
                Avx512F.AlignRight32(Vector512.Load(row + 16), line, 15).Store(row + 16);
            }
        }
        else if (Avx2.IsSupported)
        {
            Vector256<uint> out8 = PushEight(row, Vector256.Create(entry));
            out8 = PushEight(row + 8, out8);
            if (twice)
            {
                out8 = PushEight(row + 16, out8);
                PushEight(row + 24, out8);
            }
        }
        else if (AdvSimd.IsSupported)
        {
            Vector128<uint> out4 = PushSixteen(row, Vector128.Create(entry));
            if (twice)
            {
                PushSixteen(row + 16, out4);
            }
        }
        else
        {
            int others = (twice ? 2 * RowEntries : RowEntries) - 1;
            new ReadOnlySpan<uint>(row, others).CopyTo(new Span<uint>(row + 1, others));
            *row = entry;
        }
    }

    /// <summary>Sixteen entries moved by one place, the last of <paramref name="before"/> at theirs: the last four as they were.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> PushSixteen(uint* entries, Vector128<uint> before)
    {
        Vector128<uint> first = Vector128.Load(entries);
        Vector128<uint> second = Vector128.Load(entries + 4);
        Vector128<uint> third = Vector128.Load(entries + 8);
        Vector128<uint> fourth = Vector128.Load(entries + 12);
        AdvSimd.ExtractVector128(before, first, 3).Store(entries);
        AdvSimd.ExtractVector128(first, second, 3).Store(entries + 4);
        AdvSimd.ExtractVector128(second, third, 3).Store(entries + 8);
        AdvSimd.ExtractVector128(third, fourth, 3).Store(entries + 12);
        return fourth;
    }

    /// <summary>Eight entries moved by one place, the first of <paramref name="before"/> at theirs: the eight as they were, the last one first.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> PushEight(uint* entries, Vector256<uint> before)
    {
        Vector256<uint> turned = Avx2.PermuteVar8x32(Vector256.Load(entries), Vector256.Create(7u, 0, 1, 2, 3, 4, 5, 6));
        Avx2.Blend(turned, before, 1).Store(entries);
        return turned;
    }

    /// <summary>
    /// The matches from <paramref name="position"/>, each held back while the next position has a longer one
    /// (RFC 1951, section 4). Returns where it stopped: at <paramref name="stop"/> or past it by a match, or
    /// with the block full.
    /// </summary>
    private int Rows<TDepth>(byte* src, int position, int stop, int end)
        where TDepth : IDepth
    {
        SweepRows(_base + position);
        fixed (int* three = _three)
        {
            Gathered block = OpenBlock();
            MatchConfig config = Config;
            RowTables tables = new()
            {
                Rows = FirstRow(_rows), LongRows = TDepth.Deep ? FirstRow(_longRows) : null, Three = three, Start = src - _base, End = src + end, MaxDistance = _maxDistance, Shift = 32 - _rowBits - RowTagBits, Nice = config.Nice,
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
                int length = tables.Search<TDepth>(ip, shorter, config.Candidates);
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
                    int longer = tables.Search<TDepth>(next, length, length >= config.Good ? config.Candidates >> 2 : config.Candidates);
                    if (threes)
                    {
                        three[Hash3(next)] = (int)(next - tables.Start);
                    }

                    next++;
                    if (longer == length || !Saves(longer - length, ip - match, next - 1 - tables.Match, 2))
                    {
                        // Level 9 looks at one position more, whose match has two literals to make up for.
                        if (!config.Deep || next >= searchEnd)
                        {
                            break;
                        }

                        longer = tables.Search<TDepth>(next, length, config.Candidates);
                        three[Hash3(next)] = (int)(next - tables.Start);
                        next++;
                        if (longer == length || !Saves(longer - length, ip - match, next - 1 - tables.Match, 6))
                        {
                            break;
                        }
                    }

                    length = longer;
                    match = tables.Match;
                    ip = next - 1;
                }

                CopyLiterals(ref block, anchor, (int)(ip - anchor));
                nint distance = (nint)(ip - match);
                block.Match(length, (int)distance);
                ip += length;
                anchor = ip;
                if (ip >= limit)
                {
                    if (next < limit)
                    {
                        tables.Insert(next, limit, distance);
                    }

                    break;
                }

                tables.Insert(next, ip, distance);
                searchEnd = Earliest(limit, anchor + (BlockSymbols - block.Symbols));
            }

            // The literals since the last match, to the end of the input or of the block.
            position = Tail(src, (int)(anchor - src), stop, ref block);
            CloseBlock(ref block);
            return position;
        }
    }

    /// <summary>
    /// Whether a match <paramref name="longer"/> bytes longer is worth its distance and the literals before it:
    /// one much further off costs more bits of distance than its bytes save, at about four each.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Saves(int longer, long distance, long newDistance, int bits) =>
        (4 * longer) + BitOperations.Log2((uint)distance) - BitOperations.Log2((uint)newDistance) > bits;
}
