using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// The search for matches: a hash of the next four bytes leads to the last positions that had the same
/// hash, side by side rather than in a chain as RFC 1951 (section 4) describes: in a bucket of two or four
/// (<see cref="Buckets(byte*, int, int, int)"/>) or, from level 4, in a row
/// (<see cref="Rows{TDepth}(byte*, int, int, int)"/>). The levels differ in how many they look at and whether
/// they wait a byte or two for a longer match. Level 1 has one position a hash, and a loop of its own
/// (<see cref="Quick"/>).
/// </summary>
/// <remarks>
/// <para>
/// The search stops at <see cref="SearchMargin"/> bytes from the end of the data, so that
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
    /// it; and whether it searches rows of seven bytes too, and waits a second byte. Or, all else unused, the
    /// positions of its buckets (<see cref="Buckets(byte*, int, int, int)"/>), or that it is the quickest
    /// (<see cref="Quick"/>).
    /// </summary>
    private readonly record struct MatchConfig(int Candidates, int Nice, int Good, int LazyLimit, bool ThreeBytes = false, bool Deep = false, int Ways = 0, bool Quick = false)
    {
        /// <summary>Whether the level searches rows (<see cref="Rows{TDepth}(byte*, int, int, int)"/>).</summary>
        public bool Rows => Candidates != 0;
    }

    /// <remarks>
    /// Set on silesia.tar and GitHub's JSON records against zlib-ng at the same level, the zlib .NET ships
    /// (bench/results/x64/zlib-levels.md). On a sample of silesia.tar (x64, AVX-512), levels 1 to 3 write
    /// 16, 1.1 and 0.6 % less than its, level 1 of which has fixed codes only, at 1.5 times its speed; levels
    /// 4 to 9, from 0.2 % more to 0.7 % less, at 1.5 to 2.7 times its speed.
    /// </remarks>
    private static readonly MatchConfig[] Configs =
    [
        default,
        default(MatchConfig) with { Quick = true },
        default(MatchConfig) with { Ways = 2 },
        default(MatchConfig) with { Ways = 4 },
        new(Candidates: 8, Nice: 32, Good: 8, LazyLimit: 8),
        new(Candidates: 16, Nice: 64, Good: 8, LazyLimit: 16),
        new(Candidates: 16, Nice: 64, Good: 8, LazyLimit: 16, ThreeBytes: true),
        new(Candidates: 32, Nice: 64, Good: 8, LazyLimit: 16, ThreeBytes: true),
        new(Candidates: 64, Nice: 128, Good: 16, LazyLimit: 32, ThreeBytes: true),
        new(Candidates: 64, Nice: 258, Good: 32, LazyLimit: 258, ThreeBytes: true, Deep: true),
    ];

    /// <summary>The shortest match taken: <see cref="ZlibStrategy.Filtered"/> writes the shorter ones as literals.</summary>
    private int ShortestMatch => Strategy == ZlibStrategy.Filtered ? 6 : Config.ThreeBytes ? 3 : MinMatch;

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

    /// <summary>The hash of the three bytes at <paramref name="p"/>, into <see cref="ThreeTableBits"/> bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Hash3(byte* p) => ((Unsafe.ReadUnaligned<uint>(p) & 0xFFFFFF) * 2654435761u) >> (32 - ThreeTableBits);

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

    /// <summary>
    /// The distance symbol of a distance minus 1, two for each position of its highest bit, by the bit below; and
    /// the <paramref name="extraBits"/> under these two. 0 is taken for a number of two bits as 1 is, which
    /// makes the symbols of both, 0 and 1, and spares a branch.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int DistanceSymbolOf(uint distanceMinus1, out int extraBits)
    {
        extraBits = BitOperations.Log2(distanceMinus1 | 2) - 1;
        return (extraBits << 1) + (int)(distanceMinus1 >> extraBits);
    }
}
