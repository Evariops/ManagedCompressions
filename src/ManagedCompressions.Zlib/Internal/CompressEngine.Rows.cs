using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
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
        public int* Positions;
        public byte* Tags;
        public byte* Heads;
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
            nuint row = (nuint)(hash >> RowTagBits);
            int at = (int)(ip - Start);
            byte* tags = Tags + (row * RowEntries);
            int* positions = Positions + (row * RowEntries);
            uint head = Heads[row];
            uint found = RowCandidates(tags, (byte)hash);

            // The place of ip, below the latest, which it replaces the oldest at.
            uint slot = (head - 1) & (RowEntries - 1);
            Heads[row] = (byte)slot;

            // Turned so that the latest entry, at the row's head, is the lowest bit.
            found = ((found | (found << RowEntries)) >> (int)head) & ((1u << RowEntries) - 1);
            int max = (int)Math.Min(MaxMatch, End - ip);
            if (found != 0 && length < max)
            {
                int maxDistance = MaxDistance;
                byte* start = Start;
                do
                {
                    int candidate = positions[(head + (uint)BitOperations.TrailingZeroCount(found)) & (RowEntries - 1)];
                    if (at - candidate > maxDistance)
                    {
                        // Those after are older still, or an earlier stream's.
                        break;
                    }

                    // The four bytes that end a match one longer: a candidate without them is passed over.
                    byte* match = start + candidate;
                    Bounds.Within(ip + length - 3, 4, start, End);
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

            tags[slot] = (byte)hash;
            positions[slot] = at;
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
            byte* heads = Heads;
            byte* tags = Tags;
            int* positions = Positions;
            for (byte* q = p; q < to; q++)
            {
                uint hash = (Unsafe.ReadUnaligned<uint>(q) * 2654435761u) >> shift;
                nuint row = (nuint)(hash >> RowTagBits);
                uint slot = (uint)(heads[row] - 1) & (RowEntries - 1);
                heads[row] = (byte)slot;
                nuint entry = (row * RowEntries) + slot;
                tags[entry] = (byte)hash;
                positions[entry] = (int)(q - start);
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

    /// <summary>
    /// The entries of a row whose tag is <paramref name="tag"/>, a bit each: the same whether the processor
    /// compares them at once or not, so that the stream does not depend on it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint RowCandidates(byte* tags, byte tag)
    {
        if (Vector128.IsHardwareAccelerated)
        {
            return Vector128.Equals(Vector128.Load(tags), Vector128.Create(tag)).ExtractMostSignificantBits();
        }

        uint candidates = 0;
        for (int i = 0; i < RowEntries; i++)
        {
            candidates |= (tags[i] == tag ? 1u : 0u) << i;
        }

        return candidates;
    }

    /// <summary>
    /// The matches from <paramref name="position"/>, each held back while the next position has a longer one
    /// (RFC 1951, section 4). Returns where it stopped: at <paramref name="stop"/> or past it by a match, or
    /// with the block full.
    /// </summary>
    private int Rows(byte* src, int position, int stop, int end)
    {
        fixed (int* positions = _rowPositions)
        fixed (byte* tags = _rowTags)
        fixed (byte* heads = _rowHeads)
        fixed (int* three = _three)
        {
            Gathered block = OpenBlock();
            MatchConfig config = Config;
            RowTables tables = new()
            {
                Positions = positions, Tags = tags, Heads = heads, Three = three,
                Start = src - _base, End = src + end, MaxDistance = _maxDistance, Shift = 32 - _rowBits - RowTagBits, Nice = config.Nice,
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
