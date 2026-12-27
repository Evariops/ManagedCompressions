using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// The compressor's engine: it finds the matches of its input in a window of <c>2^windowLog</c> bytes,
/// gathers them with the literals into blocks of <see cref="BlockSymbols"/> symbols, and writes each
/// block in whichever of the three forms of RFC 1951 is the shortest, inside the zlib or gzip wrapper
/// or bare.
/// </summary>
/// <remarks>
/// <para>
/// The tables hold positions shifted by <see cref="_base"/>, which each stream moves
/// past the positions of the stream before by more than the window: an entry left from an earlier stream
/// is then always too far back to be taken, and the tables are never cleared between streams, only when
/// the positions would overflow. A stream compressed after others is therefore the stream a new engine
/// writes.
/// </para>
/// <para>
/// A block's form is chosen on its exact size in bits: a dynamic block's codes and header, the fixed
/// codes, or stored, which always fits since its bytes are the input's. Each block therefore takes at most
/// its input and 5 bytes per 65,535, which <see cref="ZlibCompressor.GetMaxCompressedLength"/> counts.
/// </para>
/// </remarks>
internal sealed unsafe partial class CompressEngine
{
    /// <summary>The symbols a block gathers before it is written: matches or literals.</summary>
    public const int BlockSymbols = 1 << 14;

    /// <summary>The fewest bytes a match takes: the hash reads four.</summary>
    private const int MinMatch = 4;

    /// <summary>DEFLATE's longest match.</summary>
    private const int MaxMatch = 258;

    /// <summary>The buckets, for the levels that search them; empty at the others.</summary>
    private readonly int[] _head;

    /// <summary>The positions a row holds (<see cref="MatchConfig.Rows"/>).</summary>
    private const int RowEntries = 16;

    /// <summary>The bits of a position's tag, the hash bits after those that pick its row.</summary>
    private const int RowTagBits = 8;

    /// <summary>
    /// The rows, for the levels that search them, which have no buckets; empty at the others: <see cref="RowEntries"/> entries each, a position and its tag in one word, the latest first.
    /// Pinned, from the first line of cache on: a row is one line.
    /// </summary>
    private readonly uint[] _rows = [];

    /// <summary>The rows of seven bytes, half as many of twice as many entries, for level 9; empty at the others.</summary>
    private readonly uint[] _longRows = [];

    /// <summary>
    /// The size of a source in one call up to which level 9 does without the rows of seven bytes: the
    /// positions of so few bytes rarely fill a row of four, and it is as fast again by half.
    /// </summary>
    private const int LongRowsFrom = 1 << 13;
    private readonly int _rowBits;

    /// <summary>The position the rows were last swept at (<see cref="SweepRows"/>).</summary>
    private int _rowsSwept;

    /// <summary>The last position of each three bytes, for the levels that look for matches of three; null at the others.</summary>
    private readonly int[]? _three;

    /// <summary>The bits of the hash of three bytes.</summary>
    private const int ThreeTableBits = 14;
    private readonly int _hashShift;

    /// <summary>The farthest distance taken: one less than the window.</summary>
    private readonly int _maxDistance;

    /// <summary>What a position in the current input is shifted by in the tables.</summary>
    private int _base;

    /// <summary>
    /// The block being gathered, pinned: its literals one after the other, and a word a match
    /// (<see cref="Gathered.Match"/>), the literals before it among its bits. Sixteen bytes past the literals
    /// take the excess of <see cref="CopyLiterals16"/>'s last store.
    /// </summary>
    private readonly byte[] _literals = GC.AllocateUninitializedArray<byte>(BlockSymbols + Vector128<byte>.Count, pinned: true);
    private readonly ulong[] _matches = GC.AllocateUninitializedArray<ulong>(BlockSymbols, pinned: true);
    private int _literalCount;
    private int _matchCount;

    /// <summary>The literals after the last match.</summary>
    private int _run;

    private int Symbols => _literalCount + _matchCount;

    public CompressEngine(ZlibCompressionOptions options, ZlibFormat format)
        : this(options.Level, options.WindowLog, options.EffectiveMemoryLevel, options.Strategy, format)
    {
    }

    /// <summary>An engine that writes what <paramref name="other"/> writes.</summary>
    public CompressEngine(CompressEngine other)
        : this(other.Level, other.WindowLog, other.MemoryLevel, other.Strategy, other.Format)
    {
    }

    private CompressEngine(int level, int windowLog, int memoryLevel, ZlibStrategy strategy, ZlibFormat format)
    {
        Format = format;
        Level = level;
        WindowLog = windowLog;
        MemoryLevel = memoryLevel;
        Strategy = strategy;
        Config = Configs[Level];
        int hashBits = Math.Min(MemoryLevel + 7, 16);
        _rowBits = Math.Min(MemoryLevel + 4, 12);
        if (Config.Rows)
        {
            _rows = AllocateRows(1 << _rowBits, lines: 1);
            _longRows = Config.Deep ? AllocateRows(1 << (_rowBits - 1), lines: 2) : [];
        }

        _head = Config.Ways != 0 ? new int[1 << hashBits] : [];
        _quick = Config.Quick ? new ushort[1 << Math.Min(MemoryLevel + 6, QuickMaxBits)] : [];
        _hashShift = 32 - hashBits;
        _three = Config.ThreeBytes ? new int[1 << ThreeTableBits] : null;
        _maxDistance = (1 << WindowLog) - 1;
        PositionLimit = int.MaxValue - (2 << WindowLog);
        _base = FirstBase;
        ClearQuick(int.MaxValue);
    }

    public ZlibFormat Format { get; }

    public int Level { get; }

    public int WindowLog { get; }

    public int MemoryLevel { get; }

    public ZlibStrategy Strategy { get; }

    private MatchConfig Config { get; }

    /// <summary>The first shift: a position of 0 in the tables, which they start with, is then too far back.</summary>
    private int FirstBase => (1 << WindowLog) + 1;

    /// <summary>
    /// The bound of the positions in the tables during a one-shot compression: what the stream after adds
    /// to <see cref="_base"/>, the window and a byte, then still fits in an <see cref="int"/>. The tests
    /// lower it, for a source to get there in kilobytes instead of 2 GiB.
    /// </summary>
    internal int PositionLimit { get; set; }

    /// <summary>
    /// Compresses <paramref name="source"/> into one whole stream at the start of
    /// <paramref name="destination"/>: its size, or -1 when it does not fit.
    /// </summary>
    public int CompressAll(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        MakeRoom(source.Length);
        int written;
        fixed (byte* src = &MemoryMarshal.GetReference(source))
        fixed (byte* dst = &MemoryMarshal.GetReference(destination))
        {
            var o = new BitOutput(dst, dst + destination.Length);
            ClearQuick(source.Length);
            written = Compress(src, source.Length, ref o) ? (int)(o.Next - dst) : -1;
        }

        // A source near 2 GiB that did not fit was not searched to its end, where the positions would have
        // been brought down on the way (WriteBlocks): they end past an int, which leaves no room for the next.
        _base = (int)Math.Min((long)_base + source.Length + (1 << WindowLog) + 1, int.MaxValue);
        GC.KeepAlive(this);
        return written;
    }

    /// <summary>
    /// The positions of <paramref name="length"/> bytes follow the last stream's by more than the window:
    /// the tables are cleared when they would overflow.
    /// </summary>
    private void MakeRoom(int length)
    {
        if (_base <= PositionLimit - length)
        {
            return;
        }

        Array.Clear(_head);
        Array.Clear(_rows);
        Array.Clear(_longRows);
        _rowsSwept = 0;
        if (_three is not null)
        {
            Array.Clear(_three);
        }

        _base = FirstBase;
    }

    private bool Compress(byte* src, int length, ref BitOutput o)
    {
        if (!WriteHeader(ref o))
        {
            return false;
        }

        if (Level == 0)
        {
            if (!WriteStored(ref o, src, length, final: true))
            {
                return false;
            }
        }
        else if (!WriteBlocks(ref o, src, 0, length, last: true))
        {
            return false;
        }

        o.Align();
        var content = new ReadOnlySpan<byte>(src, length);
        return WriteTrailer(ref o, Checksum(InitialCheck, content), (uint)length);
    }

    /// <summary>The checksum of no content, in the stream's format.</summary>
    public uint InitialCheck => Format == ZlibFormat.Zlib ? Adler32.Initial : Crc32.Initial;

    /// <summary><paramref name="check"/> continued over <paramref name="piece"/>: a zlib stream's Adler-32, a gzip stream's CRC-32; raw DEFLATE has none.</summary>
    public uint Checksum(uint check, ReadOnlySpan<byte> piece) => Format switch
    {
        ZlibFormat.Zlib => Adler32.Update(check, piece),
        ZlibFormat.Gzip => Crc32.Update(check, piece),
        _ => check,
    };

    /// <summary>
    /// The blocks of the bytes from <paramref name="position"/> to <paramref name="length"/>, whose matches
    /// reach back to <paramref name="src"/>, the last block final when <paramref name="last"/> is. False when
    /// they do not fit.
    /// </summary>
    private bool WriteBlocks(ref BitOutput o, byte* src, int position, int length, bool last)
    {
        for (;;)
        {
            int start = position;
            ClearBlock();
            int stop;
            do
            {
                // A source near int.MaxValue bytes long takes the positions to PositionLimit: they are
                // brought down there, and the block goes on where the search stopped: right at the limit,
                // or past it by a match.
                if ((long)position + _base >= PositionLimit)
                {
                    Rebase(position + _base);
                }

                stop = (int)Math.Min(length, (long)PositionLimit - _base);
                position = Gather(src, position, stop, length, Config.Deep && length > LongRowsFrom);
            }
            while (position >= stop && stop < length);

            bool end = position == length;
            if (!WriteBlock(ref o, src + start, position - start, end && last))
            {
                return false;
            }

            if (end)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// The symbols of the block from <paramref name="position"/>, as the strategy and the level find them:
    /// where they stopped. At level 0, none: the bytes up to <paramref name="stop"/> are the block, which
    /// <see cref="EmitBlock"/> stores, as zlib's level 0 does. With <paramref name="deep"/>, the rows of
    /// seven bytes serve.
    /// </summary>
    private int Gather(byte* src, int position, int stop, int end, bool deep) => Level == 0 ? stop : Strategy switch
    {
        ZlibStrategy.HuffmanOnly => Literals(src, position, stop, end),
        ZlibStrategy.RunLengthEncoding => Runs(src, position, stop, end),
        _ when Config.Quick => Quick(src, position, stop, end),
        _ when Config.Ways != 0 => Buckets(src, position, stop, end),
        _ when deep => Rows<FourAndSevenBytes>(src, position, stop, end),
        _ => Rows<FourBytes>(src, position, stop, end),
    };

    /// <summary>The zlib header (CMF, FLG) or the gzip header; nothing for raw DEFLATE.</summary>
    private bool WriteHeader(ref BitOutput o)
    {
        if (Format == ZlibFormat.Zlib)
        {
            // CINFO the window, CM 8; FLEVEL from the level (RFC 1950, 2.2), FCHECK to a multiple of 31.
            int cmf = ((WindowLog - 8) << 4) | 8;
            int level = Level < 2 ? 0 : Level < 6 ? 1 : Level == 6 ? 2 : 3;
            int flg = level << 6;
            flg |= 31 - (((cmf << 8) | flg) % 31);
            return o.TryWriteBytes([(byte)cmf, (byte)flg]);
        }

        if (Format == ZlibFormat.Gzip)
        {
            // ID1 ID2 CM FLG, no MTIME, XFL from the level (RFC 1952, 2.3.1), OS unknown.
            byte xfl = Level == 9 ? (byte)2 : Level == 1 ? (byte)4 : (byte)0;
            return o.TryWriteBytes([0x1F, 0x8B, 8, 0, 0, 0, 0, 0, xfl, 255]);
        }

        return true;
    }

    /// <summary>zlib's Adler-32, big-endian; gzip's CRC-32 and size modulo 2^32, little-endian.</summary>
    private bool WriteTrailer(ref BitOutput o, uint check, uint size)
    {
        Span<byte> trailer = stackalloc byte[8];
        switch (Format)
        {
            case ZlibFormat.Zlib:
                BinaryPrimitives.WriteUInt32BigEndian(trailer, check);
                return o.TryWriteBytes(trailer[..4]);
            case ZlibFormat.Gzip:
                BinaryPrimitives.WriteUInt32LittleEndian(trailer, check);
                BinaryPrimitives.WriteUInt32LittleEndian(trailer[4..], size);
                return o.TryWriteBytes(trailer);
            default:
                return true;
        }
    }

    private void ClearBlock()
    {
        _literalCount = 0;
        _matchCount = 0;
        _run = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static T* Pointer<T>(T[] array)
        where T : unmanaged =>
        (T*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(array));

    /// <summary>
    /// The output, written a bit at a time below the bits already there, in a 64-bit buffer stored eight
    /// bytes at a time while eight bytes of room remain, and a byte at a time near the end.
    /// </summary>
    private struct BitOutput(byte* start, byte* end)
    {
        public byte* Next = start;
        public readonly byte* End = end;
        public ulong Bits;
        public int Count;

        /// <summary>
        /// Writes <paramref name="count"/> bits, 56 at most, after those begun, below 8: eight bytes stored
        /// while they fit; near the end, a byte at a time, each checked: the room is the block's exact cost,
        /// which <see cref="WriteBlock"/> checked against the bits it counted.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write(ulong value, int count)
        {
            Bits |= value << Count;
            Count += count;
            if (End - Next >= sizeof(ulong))
            {
                Unsafe.WriteUnaligned(Next, Bits);
                Next += Count >> 3;
                Bits >>= Count & 56;
                Count &= 7;
                return;
            }

            while (Count >= 8)
            {
                Invariant.Require(Next < End);
                *Next++ = (byte)Bits;
                Bits >>= 8;
                Count -= 8;
            }
        }

        /// <summary>Whole bytes, after the bits written: at a byte boundary.</summary>
        public bool TryWriteBytes(ReadOnlySpan<byte> bytes)
        {
            Debug.Assert(Count == 0, "bytes at a byte boundary");
            if (End - Next < bytes.Length)
            {
                return false;
            }

            bytes.CopyTo(new Span<byte>(Next, bytes.Length));
            Next += bytes.Length;
            return true;
        }

        /// <summary>Writes the bits of the buffer up to the next byte boundary, each byte checked against the end.</summary>
        public void Align()
        {
            while (Count > 0)
            {
                Invariant.Require(Next < End);
                *Next++ = (byte)Bits;
                Bits >>= 8;
                Count -= 8;
            }

            Bits = 0;
            Count = 0;
        }
    }
}
