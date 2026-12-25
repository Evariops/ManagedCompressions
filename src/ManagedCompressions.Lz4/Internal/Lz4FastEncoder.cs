using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using ManagedCompressions.Internal;
using static ManagedCompressions.Lz4.Internal.Lz4Common;

namespace ManagedCompressions.Lz4.Internal;

/// <summary>
/// lz4's fast compressor, <c>LZ4_compress_fast</c> without a dictionary: one hash table of the last
/// position of each hash, a step that grows the longer nothing matches, and every match taken
/// greedily. It writes the bytes lz4 1.12.0 writes, at every acceleration.
/// </summary>
/// <remarks>
/// <para>
/// lz4 clears its 16 KiB table before every block. This one does so from 1 KiB on
/// (<see cref="ClearAbove"/>); below, it keeps its table from block to block and numbers positions on
/// from where the last block ended: an entry left by an earlier block lies below the current block's
/// first position, and reads as that first position, which is what a cleared entry reads as in lz4.
/// Only when the numbering passes 1 GiB is that table cleared.
/// </para>
/// <para>
/// Inputs under 64 KiB plus 11 bytes hash four bytes to 13 bits, as lz4's 16-bit table does; larger
/// ones hash five bytes to 12 bits, as its 32-bit table does. Both share the one table of 8192
/// entries, since any entry from another block reads as the block's start.
/// </para>
/// </remarks>
internal sealed unsafe class Lz4FastEncoder
{
    private const int SkipTrigger = 6;
    private const int Limit64K = (64 * 1024) + (MatchFindLimit - 1);
    /// <summary>lz4's 16-bit table: 13 bits of a four-byte hash (LZ4_HASHLOG + 1).</summary>
    private const int SmallHashLog = 13;

    /// <summary>lz4's 32-bit table on a 64-bit machine: 12 bits of a five-byte hash (LZ4_HASHLOG).</summary>
    private const int LargeHashLog = 12;

    private const int TableSize = 1 << (SmallHashLog > LargeHashLog ? SmallHashLog : LargeHashLog);

    /// <summary>Where the numbering restarts from zero, the table cleared.</summary>
    private const uint ResetAbove = 1u << 30;

    /// <summary>
    /// Below this, a block keeps the tagged table rather than clearing one: 16 KiB cleared costs more
    /// than such a block saves. A larger block probes enough of the table for a cleared one, all in the
    /// cache once cleared, to pay for its clearing: silesia in blocks of 2 KiB ran at 0.77x of lz4
    /// tagged, 0.93x cleared; in blocks of 256 bytes, 1.25x tagged and 0.94x cleared.
    /// </summary>
    private const int ClearAbove = 1024;

    /// <summary>The table blocks of every size share, its entries tagged by the numbering.</summary>
    private readonly uint[] _table = GC.AllocateArray<uint>(TableSize, pinned: true);

    /// <summary>lz4's own 16-bit table, cleared before each block between <see cref="ClearAbove"/> and 64 KiB.</summary>
    private readonly ushort[] _table16 = GC.AllocateArray<ushort>(TableSize, pinned: true);

    /// <summary>
    /// The search's cold values, behind a pointer the JIT cannot promote to registers: a stackalloc
    /// would do the same, but keeps the method from tiering, and from its profile.
    /// </summary>
    private readonly Cold[] _cold = GC.AllocateArray<Cold>(1, pinned: true);

    /// <summary>The number of the next block's first position.</summary>
    private uint _nextIndex;

    /// <summary>
    /// Compresses <paramref name="length"/> bytes into <paramref name="destination"/>, which holds
    /// <paramref name="capacity"/> bytes; the bytes written, or 0 when they do not fit.
    /// </summary>
    public int Compress(byte* source, int length, byte* destination, int capacity, int acceleration)
    {
        if ((uint)length > MaxInputSize)
        {
            return 0;
        }

        if (length == 0)
        {
            if (capacity <= 0)
            {
                return 0;
            }

            *destination = 0;
            return 1;
        }

        bool limited = capacity < CompressBound(length);

        // The cold state pinned for the call, as the tables are: the loop is static and holds nothing but
        // pointers, so that once the arguments are read nothing else keeps this encoder, nor its arrays,
        // alive. A compressor the caller does not keep (new Lz4Compressor().Compress(...)) would otherwise
        // be collected during the loop, and its state written after the memory went to another array.
        fixed (Cold* cold = _cold)
        {
            if (length >= ClearAbove)
            {
                // A cleared table numbered from the block's start, lz4's own: no entry to clamp.
                if (length < Limit64K)
                {
                    fixed (ushort* table = _table16)
                    {
                        Unsafe.InitBlockUnaligned(table, 0, (1 << SmallHashLog) * sizeof(ushort));
                        return limited
                            ? Compress<Small16, Limited>(cold, (uint*)table, 0, source, source, length, destination, capacity, acceleration)
                            : Compress<Small16, Unlimited>(cold, (uint*)table, 0, source, source, length, destination, capacity, acceleration);
                    }
                }

                fixed (uint* table = _table)
                {
                    Unsafe.InitBlockUnaligned(table, 0, (1 << LargeHashLog) * sizeof(uint));

                    // Its entries lie below the block's length: a tagged block after it starts above.
                    _nextIndex = Math.Max(_nextIndex, (uint)length);
                    return limited
                        ? Compress<Large32, Limited>(cold, table, 0, source, source, length, destination, capacity, acceleration)
                        : Compress<Large32, Unlimited>(cold, table, 0, source, source, length, destination, capacity, acceleration);
                }
            }

            if (_nextIndex > ResetAbove)
            {
                Array.Clear(_table);
                _nextIndex = 0;
            }

            uint startIndex = _nextIndex;
            _nextIndex += (uint)length;
            fixed (uint* table = _table)
            {
                return limited
                    ? Compress<SmallTagged, Limited>(cold, table, startIndex, source, source, length, destination, capacity, acceleration)
                    : Compress<SmallTagged, Unlimited>(cold, table, startIndex, source, source, length, destination, capacity, acceleration);
            }
        }
    }

    /// <summary>
    /// A block of at least 64 KiB plus 11 bytes on lz4's own 32-bit table of 4096 entries,
    /// <paramref name="table"/>, cleared by the caller and numbered from zero: what lz4 computes for
    /// such a block from a cleared table, as <see cref="Lz4FastStream"/> starts each independent block.
    /// The caller keeps <paramref name="table"/> and <paramref name="cold"/> pinned and alive.
    /// </summary>
    internal static int CompressLarge(Cold* cold, uint* table, byte* source, int length, byte* destination, int capacity, int acceleration)
    {
        Debug.Assert(length >= Limit64K && (uint)length <= MaxInputSize, "a block for the 32-bit table");
        Debug.Assert(new ReadOnlySpan<uint>(table, 1 << LargeHashLog).IndexOfAnyExcept(0u) < 0, "a cleared table");
        return capacity < CompressBound(length)
            ? Compress<Large32, Limited>(cold, table, 0, source, source, length, destination, capacity, acceleration)
            : Compress<Large32, Unlimited>(cold, table, 0, source, source, length, destination, capacity, acceleration);
    }

    /// <summary>
    /// A block under 64 KiB plus 11 bytes on lz4's 16-bit table of 8192 entries, <paramref name="table"/>:
    /// cleared by the caller and numbered from zero, or, with <paramref name="tagged"/>, numbered on from
    /// <paramref name="startIndex"/>, past every entry it holds, the last position within 16 bits. The
    /// caller keeps <paramref name="table"/> and <paramref name="cold"/> pinned and alive.
    /// </summary>
    internal static int CompressSmall(Cold* cold, uint* table, uint startIndex, bool tagged, byte* source, int length, byte* destination, int capacity, int acceleration)
    {
        Debug.Assert(length > 0 && length < Limit64K, "a block for the 16-bit table");
        Debug.Assert(tagged ? startIndex + (uint)length <= ushort.MaxValue : startIndex == 0, "positions of 16 bits");
        if (tagged)
        {
            return capacity < CompressBound(length)
                ? Compress<Tagged16, Limited>(cold, table, startIndex, source, source, length, destination, capacity, acceleration)
                : Compress<Tagged16, Unlimited>(cold, table, startIndex, source, source, length, destination, capacity, acceleration);
        }

        return capacity < CompressBound(length)
            ? Compress<Small16, Limited>(cold, table, 0, source, source, length, destination, capacity, acceleration)
            : Compress<Small16, Unlimited>(cold, table, 0, source, source, length, destination, capacity, acceleration);
    }

    /// <summary>
    /// A linked block on lz4's 32-bit table of 4096 entries, <paramref name="table"/>, with
    /// <paramref name="prefix"/> bytes of history right before <paramref name="source"/>, numbered on
    /// from <paramref name="startIndex"/>: lz4's prefix mode, when every entry within 64 KiB lies in the
    /// history or the block (no <c>dictIssue</c>). An entry further back is never read. The caller keeps
    /// <paramref name="table"/> and <paramref name="cold"/> pinned and alive.
    /// </summary>
    internal static int CompressPrefix(Cold* cold, uint* table, uint startIndex, uint prefix, byte* source, int length, byte* destination, int capacity, int acceleration)
    {
        Debug.Assert(length > 0 && (uint)length <= MaxInputSize, "a block lz4 compresses");
        Debug.Assert(prefix >= MaxDistance || prefix >= startIndex, "every entry within reach in the history");
        return capacity < CompressBound(length)
            ? Compress<Linked32, Limited>(cold, table, startIndex, source - prefix, source, length, destination, capacity, acceleration)
            : Compress<Linked32, Unlimited>(cold, table, startIndex, source - prefix, source, length, destination, capacity, acceleration);
    }

    /// <summary>Asserts that a candidate within reach lies in the history or the block, before <paramref name="ip"/>.</summary>
    [Conditional("DEBUG")]
    private static void AssertReachable(bool reachable, byte* match, int size, byte* low, byte* ip, byte* end)
    {
        if (reachable)
        {
            Debug.Assert(match >= low && match < ip, "a candidate in the history or the block, before its position");
            Bounds.Within(match, size, low, end);
        }
    }

    /// <summary>
    /// What the search loop does not touch, behind a pointer, in memory the JIT does not promote (stack
    /// allocated): in registers, these pushed the loop's own out.
    /// </summary>
    internal struct Cold
    {
        public byte* Anchor;
        public byte* Op;
        public byte* Low;
        public byte* End;
        public byte* OutputLimit;
        public int Acceleration;
    }

    /// <summary>
    /// <c>LZ4_compress_generic_validated</c>, for a single block without a dictionary. The bytes read
    /// at a position serve both its hash, computed while the position before it is compared, as lz4 does,
    /// and the compare with its candidate: one load a position.
    /// </summary>
    private static int Compress<TTable, TLimit>(Cold* cold, uint* table, uint startIndex, byte* low, byte* source, int inputSize, byte* dest, int capacity, int acceleration)
        where TTable : struct, ITable
        where TLimit : struct, ILimit
    {
        cold->Anchor = source;
        cold->Op = dest;
        cold->Low = low;
        cold->End = source + inputSize;
        cold->OutputLimit = dest + capacity;
        cold->Acceleration = acceleration;

        byte* ip = source;
        byte* @base = source - startIndex;
        byte* mflimitPlusOne = source + inputSize - MatchFindLimit + 1;
        ulong seq;
        nuint h;

        if (inputSize < MinLength)
        {
            goto LastLiteralsLabel;
        }

        TTable.Put(table, TTable.Hash(Read64(ip)), startIndex);
        ip++;
        seq = Read64(ip);
        h = TTable.Hash(seq);

        while (true)
        {
            byte* match;

            // Find a match, the step growing by one every 64 misses (times the acceleration). The
            // table is read for a position before it is written with it, and written before the
            // next position is read, as lz4 does.
            {
                byte* next = ip + 1;
                nuint searchMatchNb = (nuint)cold->Acceleration << SkipTrigger;
                while (true)
                {
                    // lz4 leaves without testing a position whose next would pass the limit.
                    if (next > mflimitPlusOne)
                    {
                        goto LastLiteralsLabel;
                    }

                    nuint matchIndex = TTable.Get(table, h);
                    nuint current = (nuint)(ip - @base);
                    TTable.Put(table, h, current);
                    ulong nextSeq = Read64(next);
                    h = TTable.Hash(nextSeq);
                    if (TTable.Tagged)
                    {
                        // An entry from an earlier block reads as this block's first position, as a
                        // cleared entry does in lz4.
                        matchIndex = matchIndex < startIndex ? startIndex : matchIndex;
                    }

                    match = @base + (nint)matchIndex;
                    AssertReachable(!TTable.CheckDistance || TTable.BytesFirst || current - matchIndex < MaxDistance + 1, match, MinMatch, cold->Low, ip, cold->End);
                    if (TTable.BytesFirst
                        ? Read32(match) == (uint)seq && current - matchIndex < MaxDistance + 1
                        : (!TTable.CheckDistance || current - matchIndex < MaxDistance + 1) && Read32(match) == (uint)seq)
                    {
                        break;
                    }

                    ip = next;
                    next += searchMatchNb >> SkipTrigger;
                    searchMatchNb++;
                    seq = nextSeq;
                }
            }

            byte* anchor = cold->Anchor;
            byte* op = cold->Op;
            byte* token;

            // Catch up: extend the match backwards over the literals. Whether any byte matches is a branch no
            // processor predicts, but in the smallest blocks, where few do: elsewhere eight bytes are compared
            // at once, and ip and match stay where the search found them, so that the next position does not
            // wait for the count.
            long back = 0;
            {
                byte* lowLimit = cold->Low;
                if (TTable.Tagged)
                {
                    if (match > lowLimit && ip[-1] == match[-1])
                    {
                        do
                        {
                            ip--;
                            match--;
                        }
                        while (ip > anchor && match > lowLimit && ip[-1] == match[-1]);
                    }
                }
                else if (match - lowLimit >= sizeof(ulong))
                {
                    Bounds.Within(ip - sizeof(ulong), sizeof(ulong), lowLimit, cold->End);
                    Bounds.Within(match - sizeof(ulong), sizeof(ulong), lowLimit, cold->End);
                    back = BitOperations.LeadingZeroCount(Read64(ip - sizeof(ulong)) ^ Read64(match - sizeof(ulong))) >> 3;

                    // The literals at most.
                    long room = (long)(ip - anchor) - back;
                    back += room & (room >> 63);
                    if (back == sizeof(ulong))
                    {
                        back = CountBack(ip, match, anchor, lowLimit, back);
                    }
                }
                else
                {
                    back = CountBack(ip, match, anchor, lowLimit, 0);
                }
            }

            // The literals.
            {
                uint litLength = (uint)(ip - back - anchor);
                token = op++;
                if (TLimit.Enabled && op + litLength + (2 + 1 + LastLiterals) + (litLength / 255) > cold->OutputLimit)
                {
                    return 0;
                }

                if (litLength >= RunMask)
                {
                    uint len = litLength - RunMask;
                    *token = RunMask << 4;
                    for (; len >= 255; len -= 255)
                    {
                        *op++ = 255;
                    }

                    *op++ = (byte)len;
                }
                else
                {
                    *token = (byte)(litLength << 4);
                }

                // SAFETY: the room was checked above, or the destination holds the bound, which lz4 proves
                // holds a wide copy's excess: as for every write below. The bound also holds the sixteen
                // bytes, 28 at least being left of it here: its own 16, and 12 for the input's last bytes;
                // a smaller destination is checked for them.
                if (litLength <= 16 && anchor <= cold->End - 16 && (!TLimit.Enabled || op <= cold->OutputLimit - 16))
                {
                    Bounds.Within(op, Vector128<byte>.Count, dest, cold->OutputLimit);
                    Vector128.Store(Vector128.Load(anchor), op);
                }
                else
                {
                    Bounds.Within(op, (nint)Math.Max((litLength + 7) & ~7u, 8u), dest, cold->OutputLimit);
                    WildCopy8(op, anchor, op + litLength);
                }

                op += litLength;
            }

        NextMatch:
            Bounds.Within(op, sizeof(ushort), dest, cold->OutputLimit);
            Write16(op, (ushort)(ip - match));
            op += 2;

            {
                // The bytes behind the position found count too.
                uint matchCode = Count(ip + MinMatch, match + MinMatch, cold->End - LastLiterals);
                ip += matchCode + MinMatch;
                matchCode += (uint)back;
                if (TLimit.Enabled && op + (1 + LastLiterals) + ((matchCode + 240) / 255) > cold->OutputLimit)
                {
                    return 0;
                }

                if (matchCode >= MatchLengthMask)
                {
                    *token += MatchLengthMask;
                    matchCode -= MatchLengthMask;
                    Bounds.Within(op, sizeof(uint), dest, cold->OutputLimit);
                    Write32(op, 0xFFFFFFFF);
                    while (matchCode >= 4 * 255)
                    {
                        op += 4;
                        Bounds.Within(op, sizeof(uint), dest, cold->OutputLimit);
                        Write32(op, 0xFFFFFFFF);
                        matchCode -= 4 * 255;
                    }

                    op += matchCode / 255;
                    Bounds.Within(op, 1, dest, cold->OutputLimit);
                    *op++ = (byte)(matchCode % 255);
                }
                else
                {
                    *token += (byte)matchCode;
                }
            }

            cold->Anchor = ip;
            cold->Op = op;
            if (ip >= mflimitPlusOne)
            {
                break;
            }

            // A match right away, with no literal between. First the position after the previous
            // occurrence of ip - 1, when it matches eight bytes: lz4 1.11 takes it to break the chains of
            // short matches the table alone yields on periodic data. ip - 1 fills the table meanwhile.
            {
                ulong next = Read64(ip);
                h = TTable.Hash(next);
                nuint current = (nuint)(ip - @base);
                nuint hPrev = TTable.Hash(Read64(ip - 1));
                nuint prevIndex = TTable.Get(table, hPrev);
                TTable.Put(table, hPrev, current - 1);
                if (TTable.Tagged)
                {
                    prevIndex = prevIndex < startIndex ? startIndex : prevIndex;
                }

                nuint matchIndex = prevIndex + 1;
                AssertReachable(!TTable.CheckDistance || TTable.BytesFirst || matchIndex + MaxDistance >= current, @base + matchIndex, sizeof(ulong), cold->Low, ip, cold->End);
                if (TTable.BytesFirst
                    ? Read64(@base + matchIndex) != next || matchIndex + MaxDistance < current
                    : (TTable.CheckDistance && matchIndex + MaxDistance < current) || Read64(@base + matchIndex) != next)
                {
                    matchIndex = TTable.Get(table, h);
                    if (TTable.Tagged)
                    {
                        matchIndex = matchIndex < startIndex ? startIndex : matchIndex;
                    }
                }

                match = @base + matchIndex;
                TTable.Put(table, h, current);
                AssertReachable(!TTable.CheckDistance || TTable.BytesFirst || current - matchIndex < MaxDistance + 1, match, MinMatch, cold->Low, ip, cold->End);
                if (TTable.BytesFirst
                    ? Read32(match) == (uint)next && current - matchIndex < MaxDistance + 1
                    : (!TTable.CheckDistance || current - matchIndex < MaxDistance + 1) && Read32(match) == (uint)next)
                {
                    token = op++;
                    *token = 0;
                    back = 0;
                    goto NextMatch;
                }
            }

            seq = Read64(++ip);
            h = TTable.Hash(seq);
        }

    LastLiteralsLabel:
        {
            byte* anchor = cold->Anchor;
            byte* op = cold->Op;
            nuint lastRun = (nuint)(cold->End - anchor);
            if (TLimit.Enabled && op + lastRun + 1 + ((lastRun + 255 - RunMask) / 255) > cold->OutputLimit)
            {
                return 0;
            }

            AssertLastLiterals(op, lastRun, dest, cold->OutputLimit);
            op = WriteLastLiterals(op, anchor, lastRun);
            return (int)(op - dest);
        }
    }

    /// <summary>
    /// The bytes before <paramref name="ip"/>, back to <paramref name="anchor"/>, that match those before
    /// <paramref name="match"/>, back to <paramref name="low"/>, when the first <paramref name="back"/> do.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long CountBack(byte* ip, byte* match, byte* anchor, byte* low, long back)
    {
        while (match - back > low && ip - back > anchor && ip[-back - 1] == match[-back - 1])
        {
            back++;
        }

        return back;
    }

    private interface ITable
    {
        /// <summary>Whether entries from earlier blocks remain, to be read as the block's start.</summary>
        static abstract bool Tagged { get; }

        /// <summary>Whether a candidate may be further than 64 KiB.</summary>
        static abstract bool CheckDistance { get; }

        /// <summary>
        /// Whether every entry lies in the block, however far: its bytes, which seldom match, are then
        /// compared before its distance, which a branch foretells badly.
        /// </summary>
        static abstract bool BytesFirst { get; }

        /// <summary>The hash of the first bytes, by one product whose high bits they alone make.</summary>
        static abstract nuint Hash(ulong sequence);

        /// <summary>An entry, as wide as an address so that no extension stands between them.</summary>
        static abstract nuint Get(uint* table, nuint hash);

        static abstract void Put(uint* table, nuint hash, nuint index);
    }

    /// <summary>lz4's 16-bit table: four bytes hashed to 13 bits, every position within 64 KiB, cleared before the block.</summary>
    private struct Small16 : ITable
    {
        public static bool Tagged => false;

        public static bool CheckDistance => false;

        public static bool BytesFirst => false;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nuint Hash(ulong sequence) => (nuint)((sequence * (2654435761UL << 32)) >> (64 - SmallHashLog));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nuint Get(uint* table, nuint hash) => ((ushort*)table)[hash];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Put(uint* table, nuint hash, nuint index) => ((ushort*)table)[hash] = (ushort)index;
    }

    /// <summary>The same table, its entries left by the blocks before, for a frame's blocks too small to clear one.</summary>
    private struct Tagged16 : ITable
    {
        public static bool Tagged => true;

        public static bool CheckDistance => false;

        public static bool BytesFirst => false;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nuint Hash(ulong sequence) => (nuint)((sequence * (2654435761UL << 32)) >> (64 - SmallHashLog));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nuint Get(uint* table, nuint hash) => ((ushort*)table)[hash];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Put(uint* table, nuint hash, nuint index) => ((ushort*)table)[hash] = (ushort)index;
    }

    /// <summary>The same hash into the tagged 32-bit table, for blocks too small to clear one.</summary>
    private struct SmallTagged : ITable
    {
        public static bool Tagged => true;

        public static bool CheckDistance => false;

        public static bool BytesFirst => false;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nuint Hash(ulong sequence) => (nuint)((sequence * (2654435761UL << 32)) >> (64 - SmallHashLog));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nuint Get(uint* table, nuint hash) => table[hash];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Put(uint* table, nuint hash, nuint index) => table[hash] = (uint)index;
    }

    /// <summary>lz4's 32-bit table on a 64-bit machine: five bytes hashed to 12 bits, cleared before the block.</summary>
    private struct Large32 : ITable
    {
        public static bool Tagged => false;

        public static bool CheckDistance => true;

        public static bool BytesFirst => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nuint Hash(ulong sequence) => (nuint)((sequence * unchecked(889523592379UL << 24)) >> (64 - LargeHashLog));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nuint Get(uint* table, nuint hash) => table[hash];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Put(uint* table, nuint hash, nuint index) => table[hash] = (uint)index;
    }

    /// <summary>The same table, its entries left by the blocks before, which may lie out of reach.</summary>
    private struct Linked32 : ITable
    {
        public static bool Tagged => false;

        public static bool CheckDistance => true;

        public static bool BytesFirst => false;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nuint Hash(ulong sequence) => (nuint)((sequence * unchecked(889523592379UL << 24)) >> (64 - LargeHashLog));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nuint Get(uint* table, nuint hash) => table[hash];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Put(uint* table, nuint hash, nuint index) => table[hash] = (uint)index;
    }
}

/// <summary>Whether an encoder checks the room left in its destination: lz4's <c>limitedOutput</c>.</summary>
internal interface ILimit
{
    static abstract bool Enabled { get; }
}

/// <summary>The destination holds the bound: nothing to check.</summary>
internal struct Unlimited : ILimit
{
    public static bool Enabled => false;
}

/// <summary>The destination may be smaller than the bound: every write checked, 0 when it does not fit.</summary>
internal struct Limited : ILimit
{
    public static bool Enabled => true;
}
