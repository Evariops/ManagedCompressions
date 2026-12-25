using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// The search of levels 1 to 3: a table whose buckets hold the last one, two or four positions of a hash
/// side by side, read at once and pushed down by the position searched. A chain loads each position to
/// find the next, most from another cache line; a bucket is one load and one store, whatever it holds.
/// </summary>
/// <remarks>
/// The literals are not looked at one by one: those before a match are copied together once it is found,
/// so that a position without a match costs its hash, its bucket and a comparison.
/// </remarks>
internal sealed unsafe partial class CompressEngine
{
    /// <summary>The length from which a match is taken without a look at the bucket's older positions.</summary>
    private const int BucketNice = 32;

    /// <summary>The length from which <see cref="IBucket.Lazy"/> does not look at the next position for a longer match.</summary>
    private const int BucketLazyLimit = 16;

    /// <summary>The bytes without a match, as a power of two, that add one to the step from a position to the next.</summary>
    private const int BucketStepLog = 6;

    /// <summary>What a level's buckets are, as a type argument of the search.</summary>
    private interface IBucket
    {
        /// <summary>The positions of a bucket, as a power of two.</summary>
        static abstract int Log { get; }

        /// <summary>
        /// The positions a match covers that go into the table: its last ones, which the next matches are
        /// the likeliest to be found from.
        /// </summary>
        static abstract int Inserted { get; }

        /// <summary>Whether a match waits for the next position's, taken if it is longer (RFC 1951, section 4).</summary>
        static abstract bool Lazy { get; }

        /// <summary>The hash of the bytes at a position, eight of them given: the top 32 - <paramref name="shift"/> bits of 32.</summary>
        static abstract uint Hash(ulong bytes, int shift);
    }

    /// <summary>
    /// Level 1: one position, of the next six bytes. Matches of four and five bytes, which save the fewest
    /// bits and take as long as others, are found only by chance, and there are fewer to write.
    /// </summary>
    private readonly struct OnePosition : IBucket
    {
        public static int Log => 0;

        public static int Inserted => 4;

        public static bool Lazy => false;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Hash(ulong bytes, int shift) => (uint)(((bytes << 16) * 0x9E3779B185EBCA87UL) >> 32) >> shift;
    }

    private readonly struct TwoPositions : IBucket
    {
        public static int Log => 1;

        public static int Inserted => 16;

        public static bool Lazy => false;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Hash(ulong bytes, int shift) => ((uint)bytes * 2654435761u) >> shift;
    }

    private readonly struct FourPositions : IBucket
    {
        public static int Log => 2;

        public static int Inserted => 16;

        public static bool Lazy => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Hash(ulong bytes, int shift) => ((uint)bytes * 2654435761u) >> shift;
    }

    private int Buckets(byte* src, int position, int stop, int end) => Config.Ways switch
    {
        1 => Buckets<OnePosition>(src, position, stop, end),
        2 => Buckets<TwoPositions>(src, position, stop, end),
        _ => Buckets<FourPositions>(src, position, stop, end),
    };

    /// <summary>
    /// The matches from <paramref name="position"/>, each the longest of its bucket. Returns where it
    /// stopped: at <paramref name="stop"/> or past it by a match, or with the block full.
    /// </summary>
    private int Buckets<TBucket>(byte* src, int position, int stop, int end)
        where TBucket : IBucket
    {
        fixed (int* table = _head)
        {
            Gathered block = OpenBlock();

            // The position p of the tables is at start + p; those below lowest are of the streams before.
            var window = new BucketWindow { Start = src - _base, End = src + end, Lowest = (uint)_base, MaxDistance = (uint)_maxDistance };

            // No earlier than the position: a pointer before an empty input's, null, would be past every other.
            byte* limit = src + Math.Max(position, Math.Min(stop, end - SearchMargin));
            int shift = _hashShift + TBucket.Log;
            int shorter = ShortestMatch - 1;

            byte* ip = src + position;
            byte* anchor = ip;

            // The search ends where the literals since the last match would leave no room for a match.
            byte* searchEnd = Earliest(limit, anchor + (BlockSymbols - block.Symbols));
            while (ip < searchEnd)
            {
                byte* match = null;
                int length = SearchBucket<TBucket>(table, shift, ip, in window, shorter, ref match);
                if (length == shorter)
                {
                    ip += 1 + ((ip - anchor) >> BucketStepLog);
                    continue;
                }

                byte* next = ip + 1;
                if (TBucket.Lazy)
                {
                    while (length < BucketLazyLimit && next < searchEnd && length < window.End - next)
                    {
                        int longer = SearchBucket<TBucket>(table, shift, next, in window, length, ref match);
                        next++;
                        if (longer == length)
                        {
                            break;
                        }

                        length = longer;
                        ip = next - 1;
                    }
                }

                int distance = (int)(ip - match);
                byte* after = ip + length;
                while (ip > anchor && match > src && length < MaxMatch && ip[-1] == match[-1])
                {
                    ip--;
                    match--;
                    length++;
                }

                CopyLiterals(ref block, anchor, (int)(ip - anchor));
                block.Match(length, distance);
                ip = after;
                anchor = after;
                if (ip >= limit)
                {
                    break;
                }

                for (byte* covered = next > ip - TBucket.Inserted ? next : ip - TBucket.Inserted; covered < ip; covered++)
                {
                    int* bucket = BucketAt<TBucket>(table, shift, Unsafe.ReadUnaligned<ulong>(covered));
                    Push<TBucket>(bucket, (uint)(covered - window.Start));
                }

                searchEnd = Earliest(limit, anchor + (BlockSymbols - block.Symbols));
            }

            // The literals since the last match, to the end of the input or of the block.
            position = Tail(src, (int)(anchor - src), stop, ref block);
            CloseBlock(ref block);
            return position;
        }
    }

    /// <summary>Records the positions of <paramref name="src"/> up to <paramref name="limit"/>.</summary>
    private void RecordInBuckets(byte* src, int limit)
    {
        switch (Config.Ways)
        {
            case 1:
                RecordInBuckets<OnePosition>(src, limit);
                break;
            case 2:
                RecordInBuckets<TwoPositions>(src, limit);
                break;
            default:
                RecordInBuckets<FourPositions>(src, limit);
                break;
        }
    }

    private void RecordInBuckets<TBucket>(byte* src, int limit)
        where TBucket : IBucket
    {
        fixed (int* table = _head)
        {
            int shift = _hashShift + TBucket.Log;
            for (int p = 0; p < limit; p++)
            {
                Push<TBucket>(BucketAt<TBucket>(table, shift, Unsafe.ReadUnaligned<ulong>(src + p)), (uint)(p + _base));
            }
        }
    }

    /// <summary>Where the matches may lie: the input, and what a table's position is from its bytes.</summary>
    private struct BucketWindow
    {
        public byte* Start;
        public byte* End;
        public uint Lowest;
        public uint MaxDistance;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte* Earliest(byte* a, byte* b) => (byte*)Math.Min((nuint)a, (nuint)b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int* BucketAt<TBucket>(int* table, int shift, ulong bytes)
        where TBucket : IBucket => table + ((nuint)TBucket.Hash(bytes, shift) << TBucket.Log);

    /// <summary>Puts a position first in its bucket, whose oldest goes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Push<TBucket>(int* bucket, uint position)
        where TBucket : IBucket
    {
        if (TBucket.Log == 0)
        {
            *bucket = (int)position;
        }
        else if (TBucket.Log == 1)
        {
            Unsafe.WriteUnaligned(bucket, (Unsafe.ReadUnaligned<ulong>(bucket) << 32) | position);
        }
        else
        {
            Pushed(Vector128.Load((uint*)bucket), position).Store((uint*)bucket);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> Pushed(Vector128<uint> bucket, uint position) =>
        Vector128.Shuffle(bucket, Vector128.Create(0u, 0, 1, 2)).WithElement(0, position);

    /// <summary>
    /// The longest match for <paramref name="ip"/> in its bucket, the latest first, longer than
    /// <paramref name="length"/>: its length, and where it is in <paramref name="match"/>; or
    /// <paramref name="length"/>. <paramref name="ip"/> goes into the bucket.
    /// </summary>
    /// <remarks>
    /// A position of an earlier stream stands for the source's start, whose bytes can be compared: in a small
    /// input, half the entries are such, and a branch on it was the costliest instruction of the search. The
    /// maximum is a vector's, for all the bucket at once, as that of integers is a branch in a loop.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SearchBucket<TBucket>(int* table, int shift, byte* ip, in BucketWindow window, int length, ref byte* match)
        where TBucket : IBucket
    {
        // The search stops eight bytes before the input's end.
        ulong eight = Unsafe.ReadUnaligned<ulong>(ip);
        uint bytes = (uint)eight;
        uint current = (uint)(ip - window.Start);
        int* bucket = BucketAt<TBucket>(table, shift, eight);
        if (TBucket.Log == 0)
        {
            uint candidate = Vector128.Max(Vector128.CreateScalarUnsafe((uint)*bucket), Vector128.CreateScalarUnsafe(window.Lowest)).ToScalar();
            *bucket = (int)current;
            return Candidate(candidate, bytes, ip, current, in window, length, tail: false, ref match);
        }

        // The length no older position is looked at for: long enough, or the most there is room for.
        int enough = (int)Math.Min(BucketNice, window.End - ip);
        if (TBucket.Log == 1)
        {
            ulong pair = Unsafe.ReadUnaligned<ulong>(bucket);
            Unsafe.WriteUnaligned(bucket, (pair << 32) | current);
            pair = Vector128.Max(Vector128.CreateScalarUnsafe(pair).AsUInt32(), Vector128.Create(window.Lowest)).AsUInt64().ToScalar();
            length = Candidate((uint)pair, bytes, ip, current, in window, length, tail: TBucket.Lazy, ref match);
            return length >= enough ? length : Candidate((uint)(pair >> 32), bytes, ip, current, in window, length, tail: true, ref match);
        }

        Vector128<uint> four = Vector128.Load((uint*)bucket);
        Pushed(four, current).Store((uint*)bucket);
        four = Vector128.Max(four, Vector128.Create(window.Lowest));
        ulong latest = four.AsUInt64().ToScalar();
        ulong oldest = four.AsUInt64().GetElement(1);
        length = Candidate((uint)latest, bytes, ip, current, in window, length, tail: TBucket.Lazy, ref match);
        if (length >= enough)
        {
            return length;
        }

        length = Candidate((uint)(latest >> 32), bytes, ip, current, in window, length, tail: true, ref match);
        if (length >= enough)
        {
            return length;
        }

        length = Candidate((uint)oldest, bytes, ip, current, in window, length, tail: true, ref match);
        return length >= enough ? length : Candidate((uint)(oldest >> 32), bytes, ip, current, in window, length, tail: true, ref match);
    }

    /// <summary>The length of the match at the position <paramref name="candidate"/> when it is longer than <paramref name="length"/>.</summary>
    /// <remarks>
    /// With <paramref name="tail"/>, the four bytes that end a match one longer are compared first, which
    /// most candidates no longer than the match found lack. It is worth nothing before a match is found.
    /// Its bytes are compared before its distance is: most candidates differ, and the distance alone, about
    /// as often past the window as in it, is a branch no processor predicts. A distance of 0, of the source's
    /// start to itself, is past the window too.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Candidate(uint candidate, uint bytes, byte* ip, uint current, in BucketWindow window, int length, bool tail, ref byte* match)
    {
        byte* at = window.Start + candidate;

        // SAFETY: a match one longer than length ends within the input at ip, and before that at its candidate.
        Bounds.Within(ip + length - 3, 4, window.Start + window.Lowest, window.End);
        Bounds.Within(at + length - 3, 4, window.Start + window.Lowest, window.End);
        if ((tail && Unsafe.ReadUnaligned<uint>(at + length - 3) != Unsafe.ReadUnaligned<uint>(ip + length - 3))
            || Unsafe.ReadUnaligned<uint>(at) != bytes || current - candidate - 1 >= window.MaxDistance)
        {
            return length;
        }

        int max = (int)Math.Min(MaxMatch, window.End - ip);
        int found = 4 + MatchLength(ip + 4, at + 4, max - 4);
        if (found <= length)
        {
            return length;
        }

        match = at;
        return found;
    }

    /// <summary>
    /// The literals before a match, eight at a time: the search stops eight bytes before the input's end,
    /// and the block's literals have eight bytes of room past the last.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyLiterals(ref Gathered block, byte* from, int count)
    {
        Bounds.Range(block.Symbols, count, BlockSymbols);
        byte* to = block.NextLiteral;
        Unsafe.WriteUnaligned(to, Unsafe.ReadUnaligned<ulong>(from));
        for (int i = sizeof(ulong); i < count; i += sizeof(ulong))
        {
            Unsafe.WriteUnaligned(to + i, Unsafe.ReadUnaligned<ulong>(from + i));
        }

        block.NextLiteral = to + count;
        block.Symbols += count;
    }
}
