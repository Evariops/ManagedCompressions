using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// The search for matches: a hash of the next four bytes leads to the last position that had the same
/// hash, and each position to the one before it with that hash, as RFC 1951 (section 4) describes; the
/// levels differ in how far down the chain they look and whether they wait a byte for a longer match.
/// Levels 1 to 8 keep the last positions of a hash side by side rather than in a chain, in a bucket of
/// four at most (<see cref="Buckets(byte*, int, int, int)"/>) or, from level 4, in a row
/// (<see cref="Rows(byte*, int, int, int)"/>).
/// </summary>
/// <remarks>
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
    /// What each level does: how many positions it looks at for a match, the length past which it stops
    /// looking, the length past which it looks at a quarter as many for the byte after, and the length past
    /// which it does not wait a byte for a longer match; whether it also looks for matches of three bytes,
    /// through a table of the last position of each three bytes, near enough for their distance to be worth
    /// it; and whether it searches rows rather than chains, the positions it looks at then those of a row,
    /// <see cref="RowEntries"/> at most. Or, all else unused, the positions of its buckets
    /// (<see cref="Buckets(byte*, int, int, int)"/>).
    /// </summary>
    private readonly record struct MatchConfig(int MaxChain, int Nice, int Good, int LazyLimit, bool ThreeBytes = false, bool Rows = false, int Ways = 0);

    /// <remarks>
    /// Set on silesia.tar and GitHub's JSON records against zlib-ng at the same level, the zlib .NET ships
    /// (bench/results/x64/zlib-levels.md). On a sample of silesia.tar (x64, AVX-512), levels 1 to 3 write
    /// 17, 1.1 and 0.6 % less than its, level 1 of which has fixed codes only, at 0.98, 1.3 and 1.2 times its
    /// speed; levels 4 to 8, from 0.2 % more to 0.7 % less, at 1.1 to 3.9 times its speed.
    /// </remarks>
    private static readonly MatchConfig[] Configs =
    [
        default,
        default(MatchConfig) with { Ways = 1 },
        default(MatchConfig) with { Ways = 2 },
        default(MatchConfig) with { Ways = 4 },
        new(MaxChain: 8, Nice: 32, Good: 8, LazyLimit: 8, Rows: true),
        new(MaxChain: 16, Nice: 64, Good: 8, LazyLimit: 16, Rows: true),
        new(MaxChain: 16, Nice: 64, Good: 8, LazyLimit: 16, ThreeBytes: true, Rows: true),
        new(MaxChain: 32, Nice: 64, Good: 8, LazyLimit: 16, ThreeBytes: true, Rows: true),
        new(MaxChain: 64, Nice: 128, Good: 16, LazyLimit: 32, ThreeBytes: true, Rows: true),
        new(MaxChain: 512, Nice: 258, Good: 32, LazyLimit: 258, ThreeBytes: true),
    ];

    /// <summary>The shortest match taken: <see cref="ZlibStrategy.Filtered"/> writes the shorter ones as literals.</summary>
    private int ShortestMatch => Strategy == ZlibStrategy.Filtered ? 6 : Config.ThreeBytes ? 3 : MinMatch;

    /// <summary>
    /// Lazy matching, from <paramref name="position"/>: a match is held back a byte, and dropped for a
    /// literal when the next position has a longer one (RFC 1951, section 4).
    /// </summary>
    private int LazyMatches(byte* src, int position, int stop, int end)
    {
        fixed (int* head = _head)
        fixed (int* three = _three)
        fixed (ushort* chain = _chain)
        {
            Gathered block = OpenBlock();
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
            while (position < limit && block.Symbols < BlockSymbols - 1)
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
                    block.Match(heldLength, heldDistance);
                    int covered = Math.Min(position - 1 + heldLength, limit);
                    for (int q = position + 1; q < covered; q++)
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
                    block.Literal(src[position - 1]);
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
                    block.Match(heldLength, heldDistance);
                    position += heldLength - 1;
                }
                else
                {
                    block.Literal(src[position - 1]);
                }
            }

            position = Tail(src, position, stop, ref block);
            CloseBlock(ref block);
            return position;
        }
    }

    /// <summary>Literals alone (<see cref="ZlibStrategy.HuffmanOnly"/>), until the block is full or the input ends.</summary>
    private int Literals(byte* src, int position, int stop, int end)
    {
        Gathered block = OpenBlock();
        position = Tail(src, position, stop, ref block);
        CloseBlock(ref block);
        return position;
    }

    /// <summary>
    /// Runs of a byte (<see cref="ZlibStrategy.RunLengthEncoding"/>): matches at a distance of one, of
    /// three bytes or more, and literals.
    /// </summary>
    private int Runs(byte* src, int position, int stop, int end)
    {
        {
            Gathered block = OpenBlock();
            while (position < stop && block.Symbols < BlockSymbols)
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
                    block.Match(run, 1);
                    position += run;
                }
                else
                {
                    block.Literal(src[position]);
                    position++;
                }
            }

            CloseBlock(ref block);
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
    private static int Tail(byte* src, int position, int stop, ref Gathered block)
    {
        int count = Math.Min(stop - position, BlockSymbols - block.Symbols);
        if (count > 0)
        {
            block.Literals(src + position, count);
            position += count;
        }

        return position;
    }

    /// <summary>
    /// The block being gathered, its cursors in locals of the search: the literals one after the other, and
    /// for each match a word with the literals before it. Nothing is counted here: the block is, once whole,
    /// by <see cref="WriteBlock"/>, which leaves the search the registers.
    /// </summary>
    private struct Gathered
    {
        public byte* NextLiteral;

        /// <summary>The first literal after the last match.</summary>
        public byte* Run;

        public ulong* NextMatch;

        /// <summary>The symbols gathered, literals and matches: <see cref="BlockSymbols"/> at most.</summary>
        public int Symbols;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Literal(byte literal)
        {
            Bounds.Index(Symbols, BlockSymbols);
            *NextLiteral++ = literal;
            Symbols++;
        }

        public void Literals(byte* from, int count)
        {
            Bounds.Range(Symbols, count, BlockSymbols);
            new ReadOnlySpan<byte>(from, count).CopyTo(new Span<byte>(NextLiteral, count));
            NextLiteral += count;
            Symbols += count;
        }

        /// <summary>A match: the literals before it from bit 32, its distance minus 1 from bit 8, its length minus 3.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Match(int length, int distance)
        {
            Bounds.Index(Symbols, BlockSymbols);
            *NextMatch++ = ((ulong)(NextLiteral - Run) << 32) | ((uint)(distance - 1) << 8) | (uint)(length - 3);
            Run = NextLiteral;
            Symbols++;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Gathered OpenBlock()
    {
        byte* literals = Pointer(_literals) + _literalCount;
        return new Gathered { NextLiteral = literals, Run = literals - _run, NextMatch = Pointer(_matches) + _matchCount, Symbols = Symbols };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CloseBlock(ref Gathered block)
    {
        _literalCount = (int)(block.NextLiteral - Pointer(_literals));
        _run = (int)(block.NextLiteral - block.Run);
        _matchCount = (int)(block.NextMatch - Pointer(_matches));
        Debug.Assert(Symbols == block.Symbols, "a symbol is a literal or a match");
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
