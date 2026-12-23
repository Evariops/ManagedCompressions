using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// The search for matches: a hash of the next four bytes leads to the last position that had the same
/// hash, and each position to the one before it with that hash, as RFC 1951 (section 4) describes; the
/// levels differ in how far down the chain they look and whether they wait a byte for a longer match.
/// Levels 4 to 8 keep the last positions of a hash side by side, in a row, rather than in a chain.
/// </summary>
/// <remarks>
/// <para>
/// A row holds the last <see cref="RowEntries"/> positions whose hash picks it, and a byte more of each
/// one's hash, its tag. One vector comparison of the tags leaves the positions worth a look, where a chain
/// loads each position to find the next, most of them from another cache line. A search never sees past its
/// row, which level 9, whose chains go 512 deep, would lose 1.4 % of its ratio to.
/// </para>
/// <para>
/// A chain link is the distance to the position before, 0 past the window: two bytes per position of
/// the window. The search stops at <see cref="SearchMargin"/> bytes from the end of the data, so that
/// its reads of four and eight bytes stay inside it.
/// </para>
/// <para>
/// Each search starts at the positions before <c>stop</c>, and its matches reach as far as <c>end</c>: a
/// streaming encoder stops short of the data it has, so that a match keeps its length, and goes on at the
/// next call. The bytes from the last search to <c>stop</c> are literals: a one-shot compression, whose
/// <c>stop</c> is its end, writes its last bytes so.
/// </para>
/// </remarks>
internal sealed unsafe partial class CompressEngine
{
    /// <summary>The bytes left at the end of the input that no search starts at.</summary>
    private const int SearchMargin = 8;

    /// <summary>The farthest a match of three bytes is taken from: past it, its distance's code costs more than the literals.</summary>
    private const int FarForThree = 4096;

    /// <summary>
    /// What each level does: whether it waits a byte for a longer match, how many positions of a chain it
    /// looks at, the length past which it stops looking, the length past which it looks at a quarter as
    /// many for the byte after, the length past which it does not wait, and the longest match whose
    /// positions are all recorded in the chains: of a longer one, the last three only, and none at all
    /// for a limit of 0; and whether it also looks for matches of three bytes, through a table of the last
    /// position of each three bytes, near enough for their distance to be worth it; and whether it searches
    /// rows rather than chains, the positions it looks at then those of a row, <see cref="RowEntries"/> at most.
    /// </summary>
    private readonly record struct MatchConfig(bool Lazy, int MaxChain, int Nice, int Good, int LazyLimit, int InsertLimit, bool ThreeBytes = false, bool Rows = false);

    /// <remarks>
    /// Set on silesia.tar and GitHub's JSON records against zlib-ng at the same level, the zlib .NET ships
    /// (bench/results/x64/zlib-levels.md): from level 2 on, the size within 0.2 % of its, and the speed 0.94
    /// to 1.75 times its; level 1 writes a fifth less, more slowly than zlib-ng's level 1, fixed codes only.
    /// Levels 4 to 8 search rows since: on a sample of silesia.tar, 1.2 to 2.4 times zlib-ng's speed (x64,
    /// AVX-512), and a ratio from 0.3 % below its to 0.4 % above.
    /// </remarks>
    private static readonly MatchConfig[] Configs =
    [
        default,
        new(Lazy: false, MaxChain: 1, Nice: 24, Good: 0, LazyLimit: 0, InsertLimit: 0),
        new(Lazy: false, MaxChain: 2, Nice: 16, Good: 0, LazyLimit: 0, InsertLimit: 16),
        new(Lazy: false, MaxChain: 8, Nice: 32, Good: 0, LazyLimit: 0, InsertLimit: 32),
        new(Lazy: true, MaxChain: 8, Nice: 32, Good: 8, LazyLimit: 8, InsertLimit: 258, Rows: true),
        new(Lazy: true, MaxChain: 16, Nice: 64, Good: 8, LazyLimit: 16, InsertLimit: 258, Rows: true),
        new(Lazy: true, MaxChain: 16, Nice: 64, Good: 8, LazyLimit: 16, InsertLimit: 258, ThreeBytes: true, Rows: true),
        new(Lazy: true, MaxChain: 32, Nice: 64, Good: 8, LazyLimit: 16, InsertLimit: 258, ThreeBytes: true, Rows: true),
        new(Lazy: true, MaxChain: 64, Nice: 128, Good: 16, LazyLimit: 32, InsertLimit: 258, ThreeBytes: true, Rows: true),
        new(Lazy: true, MaxChain: 512, Nice: 258, Good: 32, LazyLimit: 258, InsertLimit: 258, ThreeBytes: true),
    ];

    /// <summary>The shortest match taken: <see cref="ZlibStrategy.Filtered"/> writes the shorter ones as literals.</summary>
    private int ShortestMatch => Strategy == ZlibStrategy.Filtered ? 6 : Config.ThreeBytes ? 3 : MinMatch;

    /// <summary>
    /// Greedy matching, from <paramref name="position"/>: the longest match found is taken at once.
    /// Returns where it stopped: at the end of the input, or with the block full.
    /// </summary>
    private int GreedyMatches(byte* src, int position, int stop, int end)
    {
        fixed (int* head = _head)
        fixed (ushort* chain = _chain)
        fixed (int* literalCounts = _literalCounts)
        fixed (int* lengthCounts = _lengthCounts)
        fixed (int* distanceCounts = _distanceCounts)
        {
            uint* buffer = Pointer(_symbolBuffer);
            int symbols = _symbols;
            int limit = Math.Min(stop, end - SearchMargin);
            int shift = _hashShift;
            int mask = _windowMask;
            int maxDistance = _maxDistance;
            int baseShift = _base;
            int maxChain = Config.MaxChain;
            int nice = Config.Nice;
            int insertLimit = Config.InsertLimit;
            int shortest = ShortestMatch;
            bool chained = maxChain > 1;
            int misses = 0;
            while (position < limit && symbols < BlockSymbols)
            {
                uint hash = Hash(src + position, shift);
                int at = position + baseShift;
                int candidate = head[hash];
                head[hash] = at;
                if (chained)
                {
                    chain[at & mask] = Link(at, candidate, maxDistance);
                }

                int best = MatchAt(src, position, end, at, candidate, chain, mask, maxDistance, baseShift, maxChain, nice, shortest - 1, out int distance);
                if (best >= shortest)
                {
                    misses = 0;
                    EmitMatch(buffer, lengthCounts, distanceCounts, ref symbols, best, distance);
                    int covered = Math.Min(position + best, limit);
                    if (insertLimit != 0)
                    {
                        for (int q = best <= insertLimit ? position + 1 : Math.Max(position + 1, covered - 3); q < covered; q++)
                        {
                            Insert(src, q, head, chain, shift, mask, maxDistance, baseShift);
                        }
                    }

                    position += best;
                }
                else
                {
                    // Where matches have long been missing, the next positions are written as literals
                    // without a search: incompressible data goes faster, at the cost of a late match.
                    int step = Math.Min(1 + (misses++ >> 6), Math.Min(limit - position, BlockSymbols - symbols));
                    for (int k = 0; k < step; k++)
                    {
                        EmitLiteral(buffer, literalCounts, ref symbols, src[position++]);
                    }
                }
            }

            position = Tail(src, position, stop, buffer, literalCounts, ref symbols);
            _symbols = symbols;
            return position;
        }
    }

    /// <summary>
    /// Lazy matching, from <paramref name="position"/>: a match is held back a byte, and dropped for a
    /// literal when the next position has a longer one (RFC 1951, section 4).
    /// </summary>
    private int LazyMatches(byte* src, int position, int stop, int end)
    {
        fixed (int* head = _head)
        fixed (int* three = _three)
        fixed (ushort* chain = _chain)
        fixed (int* literalCounts = _literalCounts)
        fixed (int* lengthCounts = _lengthCounts)
        fixed (int* distanceCounts = _distanceCounts)
        {
            uint* buffer = Pointer(_symbolBuffer);
            int symbols = _symbols;
            int limit = Math.Min(stop, end - SearchMargin);
            int shift = _hashShift;
            int mask = _windowMask;
            int maxDistance = _maxDistance;
            int baseShift = _base;
            MatchConfig config = Config;
            int shortest = ShortestMatch;

            // The match found at the byte before, held back, and whether that byte waits to be written.
            int heldLength = 0;
            int heldDistance = 0;
            bool waiting = false;
            while (position < limit && symbols < BlockSymbols - 1)
            {
                uint hash = Hash(src + position, shift);
                int at = position + baseShift;
                int candidate = head[hash];
                head[hash] = at;
                chain[at & mask] = Link(at, candidate, maxDistance);

                // Past a good match, the byte after is looked at less.
                int maxChain = heldLength >= config.Good ? config.MaxChain >> 2 : config.MaxChain;
                int length = 0;
                int distance = 0;
                if (heldLength < config.LazyLimit || !waiting)
                {
                    length = MatchAt(src, position, end, at, candidate, chain, mask, maxDistance, baseShift, Math.Max(maxChain, 1), config.Nice, Math.Max(heldLength, shortest - 1), out distance);
                }

                if (three != null)
                {
                    // The last position of the three bytes: a match the four-byte chains cannot find, near enough.
                    uint hash3 = Hash3(src + position);
                    int near = three[hash3];
                    three[hash3] = at;
                    if (length < MinMatch && (uint)(at - near - 1) < (uint)Math.Min(FarForThree, maxDistance))
                    {
                        byte* match = src + (near - baseShift);
                        if (((Unsafe.ReadUnaligned<uint>(match) ^ Unsafe.ReadUnaligned<uint>(src + position)) & 0xFFFFFF) == 0)
                        {
                            int found = MatchLength(src + position, match, Math.Min(MaxMatch, end - position));
                            if (found > length && found > heldLength)
                            {
                                length = found;
                                distance = at - near;
                            }
                        }
                    }
                }

                if (waiting && heldLength >= shortest && length <= heldLength)
                {
                    // The match before is as long: take it, from the byte before.
                    EmitMatch(buffer, lengthCounts, distanceCounts, ref symbols, heldLength, heldDistance);
                    int covered = Math.Min(position - 1 + heldLength, limit);
                    for (int q = heldLength <= config.InsertLimit ? position + 1 : Math.Max(position + 1, covered - 3); q < covered; q++)
                    {
                        Insert(src, q, head, chain, shift, mask, maxDistance, baseShift);
                        if (three != null)
                        {
                            three[Hash3(src + q)] = q + baseShift;
                        }
                    }

                    position += heldLength - 1;
                    waiting = false;
                    heldLength = 0;
                    continue;
                }

                if (waiting)
                {
                    EmitLiteral(buffer, literalCounts, ref symbols, src[position - 1]);
                }

                waiting = true;
                heldLength = length;
                heldDistance = distance;
                position++;
            }

            if (waiting)
            {
                if (heldLength >= shortest)
                {
                    // The held match may run past the limit: it was found within the input.
                    EmitMatch(buffer, lengthCounts, distanceCounts, ref symbols, heldLength, heldDistance);
                    position += heldLength - 1;
                }
                else
                {
                    EmitLiteral(buffer, literalCounts, ref symbols, src[position - 1]);
                }
            }

            position = Tail(src, position, stop, buffer, literalCounts, ref symbols);
            _symbols = symbols;
            return position;
        }
    }

    /// <summary>
    /// <see cref="LazyMatches"/> for the levels that search rows (<see cref="MatchConfig.Rows"/>): the same
    /// choices, from the candidates <see cref="RowMatchAt"/> finds rather than those of a chain.
    /// </summary>
    private int LazyRows(byte* src, int position, int stop, int end)
    {
        fixed (int* positions = _rowPositions)
        fixed (int* three = _three)
        fixed (byte* tags = _rowTags)
        fixed (byte* rowHeads = _rowHeads)
        fixed (int* literalCounts = _literalCounts)
        fixed (int* lengthCounts = _lengthCounts)
        fixed (int* distanceCounts = _distanceCounts)
        {
            uint* buffer = Pointer(_symbolBuffer);
            int symbols = _symbols;
            int limit = Math.Min(stop, end - SearchMargin);
            int shift = 32 - _rowBits - RowTagBits;
            int maxDistance = _maxDistance;
            int baseShift = _base;
            MatchConfig config = Config;
            int shortest = ShortestMatch;

            // The match found at the byte before, held back, and whether that byte waits to be written.
            int heldLength = 0;
            int heldDistance = 0;
            bool waiting = false;
            while (position < limit && symbols < BlockSymbols - 1)
            {
                uint hash = RowHash(src + position, shift);
                int at = position + baseShift;

                // Past a good match, the byte after is looked at less.
                int maxCandidates = heldLength >= config.Good ? config.MaxChain >> 2 : config.MaxChain;
                int length = 0;
                int distance = 0;
                if (heldLength < config.LazyLimit || !waiting)
                {
                    length = RowMatchAt(src, position, end, at, hash, positions, tags, rowHeads, maxDistance, baseShift, maxCandidates, config.Nice, Math.Max(heldLength, shortest - 1), out distance);
                }

                RowInsert(hash, at, positions, tags, rowHeads);

                if (three != null)
                {
                    // The last position of the three bytes: a match the four-byte chains cannot find, near enough.
                    uint hash3 = Hash3(src + position);
                    int near = three[hash3];
                    three[hash3] = at;
                    if (length < MinMatch && (uint)(at - near - 1) < (uint)Math.Min(FarForThree, maxDistance))
                    {
                        byte* match = src + (near - baseShift);
                        if (((Unsafe.ReadUnaligned<uint>(match) ^ Unsafe.ReadUnaligned<uint>(src + position)) & 0xFFFFFF) == 0)
                        {
                            int found = MatchLength(src + position, match, Math.Min(MaxMatch, end - position));
                            if (found > length && found > heldLength)
                            {
                                length = found;
                                distance = at - near;
                            }
                        }
                    }
                }

                if (waiting && heldLength >= shortest && length <= heldLength)
                {
                    // The match before is as long: take it, from the byte before.
                    EmitMatch(buffer, lengthCounts, distanceCounts, ref symbols, heldLength, heldDistance);
                    int covered = Math.Min(position - 1 + heldLength, limit);
                    for (int q = heldLength <= config.InsertLimit ? position + 1 : Math.Max(position + 1, covered - 3); q < covered; q++)
                    {
                        RowInsert(RowHash(src + q, shift), q + baseShift, positions, tags, rowHeads);
                        if (three != null)
                        {
                            three[Hash3(src + q)] = q + baseShift;
                        }
                    }

                    position += heldLength - 1;
                    waiting = false;
                    heldLength = 0;
                    continue;
                }

                if (waiting)
                {
                    EmitLiteral(buffer, literalCounts, ref symbols, src[position - 1]);
                }

                waiting = true;
                heldLength = length;
                heldDistance = distance;
                position++;
            }

            if (waiting)
            {
                if (heldLength >= shortest)
                {
                    // The held match may run past the limit: it was found within the input.
                    EmitMatch(buffer, lengthCounts, distanceCounts, ref symbols, heldLength, heldDistance);
                    position += heldLength - 1;
                }
                else
                {
                    EmitLiteral(buffer, literalCounts, ref symbols, src[position - 1]);
                }
            }

            position = Tail(src, position, stop, buffer, literalCounts, ref symbols);
            _symbols = symbols;
            return position;
        }
    }

    /// <summary>The hash of the four bytes at <paramref name="p"/> for the rows: its high bits pick the row, the last eight are the tag.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint RowHash(byte* p, int shift) => (Unsafe.ReadUnaligned<uint>(p) * 2654435761u) >> shift;

    /// <summary>Records a position in its row, in the place of the oldest: a row fills downwards, then around.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RowInsert(uint hash, int at, int* positions, byte* tags, byte* rowHeads)
    {
        nuint row = hash >> RowTagBits;
        uint slot = (uint)(rowHeads[row] - 1) & (RowEntries - 1);
        rowHeads[row] = (byte)slot;
        nuint entry = (row * RowEntries) + slot;
        tags[entry] = (byte)hash;
        positions[entry] = at;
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
    /// The longest match for the position <paramref name="at"/> among those of its row with its tag, the
    /// latest first, longer than <paramref name="atLeast"/>: its length, or 0.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int RowMatchAt(byte* src, int position, int end, int at, uint hash, int* positions, byte* tags, byte* rowHeads, int maxDistance, int baseShift, int maxCandidates, int nice, int atLeast, out int distance)
    {
        distance = 0;
        int best = atLeast;
        int max = Math.Min(MaxMatch, end - position);
        if (best >= max)
        {
            return 0;
        }

        // Turned so that the latest entry, at the row's head, is the lowest bit.
        nuint row = hash >> RowTagBits;
        uint first = rowHeads[row];
        uint candidates = RowCandidates(tags + (row * RowEntries), (byte)hash);
        candidates = ((candidates | (candidates << RowEntries)) >> (int)first) & ((1u << RowEntries) - 1);
        if (candidates == 0)
        {
            return 0;
        }

        byte* current = src + position;
        int* rowPositions = positions + (row * RowEntries);
        int found = 0;

        // The four bytes that end a match one longer than the best, or the first four while it is shorter
        // than three: a candidate without them is passed over.
        int checkAt = best >= 3 ? best - 3 : 0;
        uint tail = Unsafe.ReadUnaligned<uint>(current + checkAt);
        do
        {
            uint slot = (first + (uint)BitOperations.TrailingZeroCount(candidates)) & (RowEntries - 1);
            candidates &= candidates - 1;
            int candidate = rowPositions[slot];
            if (at - candidate > maxDistance)
            {
                // Those after are older still, or an earlier stream's.
                break;
            }

            byte* match = src + (candidate - baseShift);
            Bounds.Within(match + checkAt, 4, src, src + end);
            if (Unsafe.ReadUnaligned<uint>(match + checkAt) == tail)
            {
                int length = MatchLength(current, match, max);
                if (length > best)
                {
                    best = length;
                    found = at - candidate;
                    if (length >= nice || length == max)
                    {
                        break;
                    }

                    checkAt = best - 3;
                    tail = Unsafe.ReadUnaligned<uint>(current + checkAt);
                }
            }
        }
        while (--maxCandidates != 0 && candidates != 0);

        distance = found;
        return found == 0 ? 0 : best;
    }

    /// <summary>Literals alone (<see cref="ZlibStrategy.HuffmanOnly"/>), until the block is full or the input ends.</summary>
    private int Literals(byte* src, int position, int stop, int end)
    {
        fixed (int* literalCounts = _literalCounts)
        {
            uint* buffer = Pointer(_symbolBuffer);
            int symbols = _symbols;
            position = Tail(src, position, stop, buffer, literalCounts, ref symbols);
            _symbols = symbols;
            return position;
        }
    }

    /// <summary>
    /// Runs of a byte (<see cref="ZlibStrategy.RunLengthEncoding"/>): matches at a distance of one, of
    /// three bytes or more, and literals.
    /// </summary>
    private int Runs(byte* src, int position, int stop, int end)
    {
        fixed (int* literalCounts = _literalCounts)
        fixed (int* lengthCounts = _lengthCounts)
        fixed (int* distanceCounts = _distanceCounts)
        {
            uint* buffer = Pointer(_symbolBuffer);
            int symbols = _symbols;
            while (position < stop && symbols < BlockSymbols)
            {
                int run = 0;
                if (position > 0 && end - position >= 3 && src[position] == src[position - 1] && src[position + 1] == src[position - 1] && src[position + 2] == src[position - 1])
                {
                    byte previous = src[position - 1];
                    int max = Math.Min(MaxMatch, end - position);
                    run = new ReadOnlySpan<byte>(src + position, max).IndexOfAnyExcept(previous);
                    if (run < 0)
                    {
                        run = max;
                    }
                }

                if (run >= 3)
                {
                    EmitMatch(buffer, lengthCounts, distanceCounts, ref symbols, run, 1);
                    position += run;
                }
                else
                {
                    EmitLiteral(buffer, literalCounts, ref symbols, src[position]);
                    position++;
                }
            }

            _symbols = symbols;
            return position;
        }
    }

    /// <summary>
    /// The longest match for the position <paramref name="at"/> down the chain from
    /// <paramref name="candidate"/>, longer than <paramref name="atLeast"/>: its length, or 0.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MatchAt(byte* src, int position, int end, int at, int candidate, ushort* chain, int mask, int maxDistance, int baseShift, int maxChain, int nice, int atLeast, out int distance)
    {
        distance = 0;
        int best = atLeast;
        int max = Math.Min(MaxMatch, end - position);
        if (best >= max)
        {
            return 0;
        }

        byte* current = src + position;
        int found = 0;
        int steps = maxChain;

        // The four bytes that end a match one longer than the best, or the first three while it is shorter
        // than three: a candidate without them is passed over.
        int checkAt = best >= 3 ? best - 3 : 0;
        uint checkMask = best >= 3 ? uint.MaxValue : 0xFFFFFF;
        uint tail = Unsafe.ReadUnaligned<uint>(current + checkAt) & checkMask;
        while (at - candidate <= maxDistance)
        {
            byte* match = src + (candidate - baseShift);
            Bounds.Within(match + checkAt, 4, src, src + end);
            if ((Unsafe.ReadUnaligned<uint>(match + checkAt) & checkMask) == tail)
            {
                int length = MatchLength(current, match, max);
                // Three bytes from far back cost more than three literals: such a match is passed over.
                if (length > best && (length > 3 || at - candidate <= FarForThree))
                {
                    best = length;
                    found = at - candidate;
                    if (length >= nice || length == max)
                    {
                        break;
                    }

                    checkAt = best - 3;
                    checkMask = uint.MaxValue;
                    tail = Unsafe.ReadUnaligned<uint>(current + checkAt);
                }
            }

            if (--steps == 0)
            {
                break;
            }

            int link = chain[candidate & mask];
            if (link == 0)
            {
                break;
            }

            candidate -= link;
        }

        distance = found;
        return found == 0 ? 0 : best;
    }

    /// <summary>How many bytes from <paramref name="a"/> and <paramref name="b"/> agree, up to <paramref name="max"/>: 32 at a time, then eight.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MatchLength(byte* a, byte* b, int max)
    {
        int length = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            while (length + 32 <= max)
            {
                uint differ = ~Vector256.ExtractMostSignificantBits(Vector256.Equals(Vector256.Load(a + length), Vector256.Load(b + length)));
                if (differ != 0)
                {
                    return length + BitOperations.TrailingZeroCount(differ);
                }

                length += 32;
            }
        }

        while (length + 8 <= max)
        {
            ulong difference = Unsafe.ReadUnaligned<ulong>(a + length) ^ Unsafe.ReadUnaligned<ulong>(b + length);
            if (difference != 0)
            {
                return length + (BitOperations.TrailingZeroCount(difference) >> 3);
            }

            length += 8;
        }

        while (length < max && a[length] == b[length])
        {
            length++;
        }

        return length;
    }

    /// <summary>The hash of the four bytes at <paramref name="p"/>: Knuth's multiplicative hash, its high bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Hash(byte* p, int shift) => (Unsafe.ReadUnaligned<uint>(p) * 2654435761u) >> shift;

    /// <summary>The hash of the three bytes at <paramref name="p"/>, into <see cref="ThreeTableBits"/> bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Hash3(byte* p) => ((Unsafe.ReadUnaligned<uint>(p) & 0xFFFFFF) * 2654435761u) >> (32 - ThreeTableBits);

    /// <summary>The chain link from <paramref name="at"/> to <paramref name="before"/>: their distance, 0 past the window.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort Link(int at, int before, int maxDistance)
    {
        int distance = at - before;
        return (uint)(distance - 1) < (uint)maxDistance ? (ushort)distance : (ushort)0;
    }

    /// <summary>Records a position a match covers in its chain.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Insert(byte* src, int position, int* head, ushort* chain, int shift, int mask, int maxDistance, int baseShift)
    {
        uint hash = Hash(src + position, shift);
        int at = position + baseShift;
        chain[at & mask] = Link(at, head[hash], maxDistance);
        head[hash] = at;
    }

    /// <summary>The bytes left as literals, from <paramref name="position"/> to <paramref name="stop"/> or until the block is full.</summary>
    private static int Tail(byte* src, int position, int stop, uint* buffer, int* literalCounts, ref int symbols)
    {
        while (position < stop && symbols < BlockSymbols)
        {
            EmitLiteral(buffer, literalCounts, ref symbols, src[position++]);
        }

        return position;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EmitLiteral(uint* buffer, int* literalCounts, ref int symbols, byte literal)
    {
        Bounds.Index(symbols, BlockSymbols);
        buffer[symbols] = literal;
        literalCounts[((symbols & 3) << 8) | literal]++;
        symbols++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EmitMatch(uint* buffer, int* lengthCounts, int* distanceCounts, ref int symbols, int length, int distance)
    {
        Bounds.Index(symbols, BlockSymbols);
        buffer[symbols] = ((uint)distance << 8) | (uint)(length - 3);
        symbols++;
        lengthCounts[LengthSymbolOf(length - 3)]++;
        distanceCounts[DistanceSymbolOf(distance - 1)]++;
    }

    /// <summary>The length symbol of a length minus 3, as an index past 257.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int LengthSymbolOf(int lengthMinus3) => LengthSymbols[lengthMinus3];

    /// <summary>The distance symbol of a distance minus 1: from the position of its highest bit and the bit below.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DistanceSymbolOf(int distanceMinus1)
    {
        if (distanceMinus1 < 4)
        {
            return distanceMinus1;
        }

        int top = BitOperations.Log2((uint)distanceMinus1);
        return (top << 1) + ((distanceMinus1 >> (top - 1)) & 1);
    }
}
