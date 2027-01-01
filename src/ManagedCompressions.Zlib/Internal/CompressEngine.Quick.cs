using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// The search of level 1: a table of the last position of each hash of six bytes, looked at from a position
/// to the next until a match, whose bytes are then skipped.
/// </summary>
/// <remarks>
/// <para>
/// Whether a position has a match is a branch no processor predicts well, and all that waits on it is lost
/// when it is wrong. So the position after the one looked at is always a step ahead: its bytes are read and
/// hashed while the current one's candidate comes from the cache.
/// </para>
/// <para>
/// The table holds the low 16 bits of the positions: 16 KiB at most for a short input and 32 for others, which
/// leaves room in the L1 cache.
/// A distance is a difference of two of them, cut to the window by a mask. The entries are thus candidates
/// without a check: whatever a position past the window has become, or the start of the stream that an empty
/// entry stands for, lies in the window, where its bytes are compared.
/// </para>
/// </remarks>
internal sealed unsafe partial class CompressEngine
{
    /// <summary>The bytes level 1 hashes and compares: matches of four and five save the fewest bits, and take as long as others.</summary>
    private const int QuickMatch = 6;

    /// <summary>The bits of the bytes a hash does not take, at the top of eight.</summary>
    private const int QuickUnused = 64 - (8 * QuickMatch);

    /// <summary>The most bits of a hash of level 1, and the fewest, for the smallest inputs.</summary>
    private const int QuickMaxBits = 14;
    private const int QuickMinBits = 8;

    /// <summary>
    /// The longest input that is short, and the most bits of its hashes: a table that fills the L1 cache costs it
    /// more time than the matches it finds save bytes.
    /// </summary>
    private const int QuickShort = 1 << 14;
    private const int QuickShortBits = 13;

    /// <summary>The bytes without a match, as a power of two, that add one to the step from a position to the next.</summary>
    private const int QuickStepLog = 6;

    /// <summary>The bytes before the input's end where no search starts: the literals are copied 16 at a time.</summary>
    private const int QuickMargin = 16;

    /// <summary>Level 1's table: the low 16 bits of the last position of each hash; empty at the other levels.</summary>
    private readonly ushort[] _quick;

    /// <summary>The bits of the hashes that index <see cref="_quick"/>; none before the first search of a stream that arrives in pieces.</summary>
    private int _quickBits;

    /// <summary>What shifts a hash's product down to an index of <see cref="_quick"/>.</summary>
    private int QuickShift => 64 - _quickBits;

    /// <summary>The bits of the hashes for <paramref name="length"/> bytes of input: a small one does not pay for a table it would not fill, two to four entries a byte.</summary>
    private int QuickBitsFor(int length)
    {
        int most = Math.Min(length <= QuickShort ? QuickShortBits : QuickMaxBits, BitOperations.Log2((uint)_quick.Length));
        return Math.Min(Math.Max(BitOperations.Log2((uint)length | 1) + 2, QuickMinBits), most);
    }

    /// <summary>
    /// Empties level 1's table, in the size for <paramref name="length"/> bytes of input: every entry is the
    /// stream's first position, at <see cref="_base"/>, so that the stream does not depend on those the engine
    /// wrote before.
    /// </summary>
    private void ClearQuick(int length)
    {
        if (_quick.Length == 0)
        {
            return;
        }

        _quickBits = QuickBitsFor(length);
        _quick.AsSpan(0, 1 << _quickBits).Fill((ushort)_base);
    }

    /// <summary>
    /// Before a search of a stream that arrives in pieces: a table for the input there is, the
    /// <paramref name="end"/> bytes from <paramref name="src"/>. A flushed stream that goes on may need a larger
    /// one than it began with: the positions before <paramref name="position"/>, searched already, go into it.
    /// </summary>
    private void FitQuick(byte* src, int position, int end)
    {
        if (_quick.Length != 0 && QuickBitsFor(end) > _quickBits)
        {
            ClearQuick(end);
            RecordQuick(src, Math.Min(position, end - SearchMargin));
        }
    }

    /// <summary>
    /// The matches from <paramref name="position"/>. Returns where it stopped: at <paramref name="stop"/> or
    /// past it by a match, or with the block full.
    /// </summary>
    private int Quick(byte* src, int position, int stop, int end)
    {
        fixed (ushort* table = _quick)
        {
            Gathered block = OpenBlock();

            // The position p of the table is at start + p.
            byte* start = src - _base;
            uint window = (uint)_maxDistance;
            int shift = QuickShift;
            byte* limit = src + Math.Max(position, Math.Min(stop, end - QuickMargin));
            byte* ip = src + position;
            byte* anchor = ip;
            while (ip < limit)
            {
                // The search ends where the literals since the last match would leave no room for a match.
                byte* searchEnd = Earliest(limit, anchor + (BlockSymbols - block.Symbols));
                byte* ahead = ip + 1;
                if (ahead >= searchEnd)
                {
                    break;
                }

                nint step = 1;
                byte* stepUp = ip + (1 << QuickStepLog);
                ulong bytes = Unsafe.ReadUnaligned<ulong>(ip);
                ulong bytesAhead = Unsafe.ReadUnaligned<ulong>(ahead);
                nuint hash = QuickHash(bytes, shift);
                nuint hashAhead = QuickHash(bytesAhead, shift);
                uint distance;
                while (true)
                {
                    uint current = (uint)(ip - start);
                    distance = (current - table[hash]) & window;
                    table[hash] = (ushort)current;

                    // SAFETY: the entry is a position of this stream no later than ip, or its start, and the
                    // window before ip is in the buffer: the distance, that to the entry or less, stays in both.
                    Bounds.Within(ip - distance, sizeof(ulong), src, src + end);
                    if ((bytes ^ Unsafe.ReadUnaligned<ulong>(ip - distance)) << QuickUnused == 0 && distance != 0)
                    {
                        break;
                    }

                    ip = ahead;
                    ahead += step;
                    if (ahead >= searchEnd)
                    {
                        goto Done;
                    }

                    bytes = bytesAhead;
                    hash = hashAhead;
                    bytesAhead = Unsafe.ReadUnaligned<ulong>(ahead);
                    hashAhead = QuickHash(bytesAhead, shift);
                    if (ip >= stepUp)
                    {
                        step++;
                        stepUp += 1 << QuickStepLog;
                    }
                }

                byte* match = ip - distance;
                int length = QuickMatch + MatchLength(ip + QuickMatch, match + QuickMatch, (int)Math.Min(MaxMatch, src + end - ip) - QuickMatch);
                byte* after = ip + length;

                // The bytes before first: they seldom agree, where a match right after another is as frequent as not.
                while (match > src && ip[-1] == match[-1] && ip > anchor && length < MaxMatch)
                {
                    ip--;
                    match--;
                    length++;
                }

                CopyLiterals16(ref block, anchor, (int)(ip - anchor));
                block.Match(length, (int)distance);
                ip = after;
                anchor = after;
                if (ip >= limit)
                {
                    break;
                }

                // The last two positions the match covers, which the next matches are the likeliest to be found from.
                table[QuickHash(Unsafe.ReadUnaligned<ulong>(ip - 2), shift)] = (ushort)(ip - 2 - start);
                table[QuickHash(Unsafe.ReadUnaligned<ulong>(ip - 1), shift)] = (ushort)(ip - 1 - start);
            }

        Done:
            // The literals since the last match, to the end of the input or of the block.
            position = Tail(src, (int)(anchor - src), stop, ref block);
            CloseBlock(ref block);
            return position;
        }
    }

    /// <summary>Records the positions of <paramref name="src"/> up to <paramref name="limit"/> in level 1's table.</summary>
    private void RecordQuick(byte* src, int limit)
    {
        int shift = QuickShift;
        int first = _base;
        fixed (ushort* table = _quick)
        {
            for (int p = 0; p < limit; p++)
            {
                table[QuickHash(Unsafe.ReadUnaligned<ulong>(src + p), shift)] = (ushort)(p + first);
            }
        }
    }

    /// <summary>The hash of the first six bytes of eight: the product of the bytes, the others shifted out of it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nuint QuickHash(ulong bytes, int shift) => (nuint)((bytes * unchecked(0x9E3779B185EBCA87UL << QuickUnused)) >> shift);

    /// <summary>
    /// The literals before a match, 16 at a time: the search stops 16 bytes before the input's end, and the
    /// block's literals have 16 bytes of room past the last.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyLiterals16(ref Gathered block, byte* from, int count)
    {
        Bounds.Range(block.Symbols, count, BlockSymbols);
        byte* to = block.NextLiteral;
        Vector128.Store(Vector128.Load(from), to);
        for (nint i = 16; i < count; i += 16)
        {
            Vector128.Store(Vector128.Load(from + i), to + i);
        }

        block.NextLiteral = to + count;
        block.Symbols += count;
    }
}
