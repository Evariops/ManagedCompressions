using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Zstd.Internal;

/// <summary>
/// One state of a sequence decoding table, libzstd's <c>ZSTD_seqSymbol</c>: the FSE transition and the
/// code's meaning folded together, so that a lookup yields the value's base and how many bits to add.
/// </summary>
/// <remarks>
/// <para>
/// A 64-bit value, laid out per code for the fast loop, which loads it whole (see
/// <see cref="SeqEntry"/>): the next state on top (bits 48 to 63), where one shift extracts it, folded
/// into the add that completes the state; the base value below it (bits 16 to 47); and in the low byte
/// the count the next positions in the bitstream add up without extracting it first, the rest of the
/// entry only adding multiples of 256: the state's own bits for the two lengths, the extra bits for
/// the offset, whose other count is then the second byte.
/// </para>
/// <para>
/// <see cref="NextState"/> is an index into the whole <see cref="SequenceTableSet"/>, where every
/// state takes two entries: the table's slot included, doubled.
/// </para>
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct SeqSymbol
{
    public readonly ulong Value;

    public SeqSymbol(ulong value) => Value = value;

    /// <summary>An entry of <paramref name="code"/>, from its fields.</summary>
    public SeqSymbol(SequenceCode code, int nextState, int nbAdditionalBits, int nbBits, uint baseValue)
    {
        ulong counts = code == SequenceCode.Offset
            ? (byte)nbAdditionalBits | ((ulong)(byte)nbBits << 8)
            : (byte)nbBits | ((ulong)(byte)nbAdditionalBits << 8);
        Value = counts | ((ulong)baseValue << 16) | ((ulong)(ushort)nextState << 48);
    }

    public int NextState => (int)(Value >> 48);

    public int NbAdditionalBits(SequenceCode code) => (int)SeqEntry.ExtraBits(code, Value);

    public int NbBits(SequenceCode code) => (int)SeqEntry.NbBits(code, Value);

    public uint BaseValue(SequenceCode code) => (uint)SeqEntry.BaseValue(code, Value);
}

/// <summary>
/// The fields of a <see cref="SeqSymbol"/> loaded whole, as a <see cref="ulong"/>: one load the table
/// index folds into, then one instruction a field.
/// </summary>
/// <remarks>
/// The fields are masked to the widths they need (extra bits up to 31, state bits up to 9, a base
/// value up to 17 bits for the lengths, 31 for the offsets), not to a byte or a half: the JIT turns a
/// shift and a mask into one <c>ubfx</c> except for widths of 8, 16 and 32, which it leaves to casts
/// that cost an instruction more. The results stay 64-bit, so that no conversion adds a move.
/// </remarks>
internal static class SeqEntry
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Load(ref SeqSymbol table, nint state)
    {
        // SAFETY: a state is a table's slot plus a state of it, which a table built from a validated
        // distribution maps back into the table.
        Bounds.Index(state, SequenceTableSet.Size);
        return Unsafe.As<SeqSymbol, ulong>(ref Unsafe.Add(ref table, state));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nint NextState(ulong entry) => (nint)(entry >> 48);

    // ---- the two lengths: the state's bits in the low byte, then the extra bits

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nint LengthNbBits(ulong entry) => (nint)(entry & 0xF);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nint LengthExtraBits(ulong entry) => (nint)((entry >> 8) & 0x1F);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nuint LengthBase(ulong entry) => (nuint)((entry >> 16) & 0x1FFFF);

    // ---- the offset: the extra bits in the low byte, then the state's bits

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nint OffsetExtraBits(ulong entry) => (nint)(entry & 0x1F);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nint OffsetNbBits(ulong entry) => (nint)((entry >> 8) & 0xF);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nuint OffsetBase(ulong entry) => (nuint)((entry >> 16) & 0x7FFFFFFF);

    // ---- by code, for the paths that are not hot

    public static nint ExtraBits(SequenceCode code, ulong entry) =>
        code == SequenceCode.Offset ? OffsetExtraBits(entry) : LengthExtraBits(entry);

    public static nint NbBits(SequenceCode code, ulong entry) =>
        code == SequenceCode.Offset ? OffsetNbBits(entry) : LengthNbBits(entry);

    public static nuint BaseValue(SequenceCode code, ulong entry) =>
        code == SequenceCode.Offset ? OffsetBase(entry) : LengthBase(entry);
}

/// <summary>The three sequence codes, in the order of their slots in a <see cref="SequenceTableSet"/>.</summary>
internal enum SequenceCode
{
    LiteralLength,
    Offset,
    MatchLength,
}

/// <summary>
/// A table shared between decoders, the predefined ones and a dictionary's: built for the slot of its
/// code. A block whose three tables are those of one family (the predefined tables, a dictionary's)
/// decodes from the family's <see cref="Family"/>, the three in their slots; a block that mixes them
/// with others copies it into its decoder's <see cref="SequenceTableSet"/>.
/// </summary>
/// <remarks>
/// A dictionary's tables are rebuilt in place when its decoder takes another dictionary (see
/// <see cref="Build"/>): the sets that refer to them are told first (<see cref="SequenceTableSet.Forget"/>),
/// since they know a table by its reference.
/// </remarks>
internal sealed class SeqTable
{
    public readonly SeqSymbol[] Entries;
    public readonly SequenceCode Code;

    /// <summary>
    /// The table's log, and twice the value a state of it stands for on average (see
    /// <see cref="SequenceCodes.BuildTable"/>): fields that <see cref="Build"/> sets, not properties,
    /// whose calls would keep the sets' small methods from being inlined where they are used.
    /// </summary>
    public int TableLog;
    public nint ExpectedTimes2;

    public SeqTable(SequenceCode code, ReadOnlySpan<short> norm, int tableLog)
    {
        Code = code;
        Entries = new SeqSymbol[2 << tableLog];
        Build(norm, tableLog);
    }

    /// <summary>A table of <paramref name="code"/> for <see cref="Build"/> to build, with room for the widest.</summary>
    public SeqTable(SequenceCode code)
    {
        Code = code;
        Entries = new SeqSymbol[2 << SequenceCodes.MaxLog(code)];
    }

    /// <summary>The three tables of the family this one belongs to, each in its slot; null for none.</summary>
    public SeqSymbol[]? Family { get; private set; }

    /// <summary>
    /// libzstd's <c>ZSTD_buildFSETable</c>, into <see cref="Entries"/>: for a table no set refers to,
    /// or whose sets forgot it. Its family, if any, is refreshed by <see cref="Join"/>.
    /// </summary>
    public void Build(ReadOnlySpan<short> norm, int tableLog)
    {
        TableLog = tableLog;
        ExpectedTimes2 = SequenceCodes.BuildTable(Code, Entries, norm, tableLog);
    }

    /// <summary>
    /// Makes the three tables a family: one array that holds them in their slots, which a block that
    /// takes all three decodes from as it is, as libzstd points at a dictionary's tables. Joined
    /// again once rebuilt, they refresh the array they share.
    /// </summary>
    public static void Join(SeqTable literalLengths, SeqTable offsets, SeqTable matchLengths)
    {
        SeqSymbol[] family = literalLengths.Family ?? new SeqSymbol[SequenceTableSet.Size];
        literalLengths.JoinTo(family);
        offsets.JoinTo(family);
        matchLengths.JoinTo(family);
    }

    private void JoinTo(SeqSymbol[] family)
    {
        Entries.AsSpan(0, 2 << TableLog).CopyTo(family.AsSpan(SequenceTableSet.Slot(Code)));
        Family = family;
    }
}

/// <summary>
/// A decoder's three sequence tables in one array, each in its slot: literal lengths, then offsets,
/// then match lengths. One base serves the three lookups, and a state is an index into the whole.
/// </summary>
/// <remarks>
/// <para>
/// Every state takes two consecutive entries, alike: a state's index is twice its number, plus any
/// bit. A state then reads its <c>n</c> bits as <c>n + 1</c>, the bit after them landing on either
/// copy, with two shifts where <c>n</c> alone, which may be 0, takes three.
/// </para>
/// <para>
/// A slot holds the table its code currently decodes with when the set's own array is the one decoded
/// from: built there (FSE and RLE modes), or copied there from a shared table (predefined mode, a
/// dictionary's), which the repeat mode then keeps. A block whose three codes all take the shared
/// tables of one family decodes from the family's array instead (see <see cref="Prepare"/>), and
/// copies nothing. A shared table is copied only when a block needs it in the set's own array and the
/// slot does not hold it already.
/// </para>
/// </remarks>
internal sealed class SequenceTableSet
{
    public const int LiteralLengthSlot = 0;
    public const int OffsetSlot = LiteralLengthSlot + (2 << SequenceCodes.LiteralLengthMaxLog);
    public const int MatchLengthSlot = OffsetSlot + (2 << SequenceCodes.OffsetMaxLog);
    public const int Size = MatchLengthSlot + (2 << SequenceCodes.MatchLengthMaxLog);

    public readonly SeqSymbol[] Entries = new SeqSymbol[Size];

    // The per-code values are inline in the set: four arrays of three fewer, and their indirections.

    /// <summary>Per code: the shared table in use, null when the slot's own build is.</summary>
    private PerCode<SeqTable?> _current;

    /// <summary>Per code: the shared table the slot holds a copy of, null when it holds its own build.</summary>
    private PerCode<SeqTable?> _held;

    private PerCode<int> _tableLog;

    /// <summary>Per code: twice the value its table's states stand for on average.</summary>
    private PerCode<nint> _expectedTimes2;

    /// <summary>A value for each of the three codes, indexed by <see cref="SequenceCode"/>.</summary>
    [InlineArray(3)]
    private struct PerCode<T>
    {
        private T _element;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Slot(SequenceCode code) => code switch
    {
        SequenceCode.LiteralLength => LiteralLengthSlot,
        SequenceCode.Offset => OffsetSlot,
        _ => MatchLengthSlot,
    };

    public int TableLog(SequenceCode code) => _tableLog[(int)code];

    /// <summary>
    /// Twice the literal length plus the match length a sequence has on average, as the distributions
    /// of the current tables say: how long its copies are.
    /// </summary>
    public nint ExpectedLengthsTimes2 =>
        _expectedTimes2[(int)SequenceCode.LiteralLength] + _expectedTimes2[(int)SequenceCode.MatchLength];

    /// <summary>Twice the literal length a sequence has on average, as the current table says.</summary>
    public nint ExpectedLiteralsTimes2 => _expectedTimes2[(int)SequenceCode.LiteralLength];

    /// <summary>
    /// Lets go of every shared table: one is about to be rebuilt in place, and a reference to it here
    /// would take it for the table it was (see <see cref="Materialize"/>, <see cref="BeginFrame"/>).
    /// </summary>
    /// <remarks>
    /// The slots keep what they hold, now counted as their own builds: nothing reads them before the
    /// next frame chooses its tables, a dictionary's from <see cref="BeginFrame"/> or a block's own,
    /// since a frame without a dictionary refuses the repeat mode until a block has built a table.
    /// </remarks>
    public void Forget()
    {
        ((Span<SeqTable?>)_current).Clear();
        ((Span<SeqTable?>)_held).Clear();
    }

    /// <summary>The state every frame starts from: a dictionary's tables, if it has them.</summary>
    public void BeginFrame(SeqTable? literalLengths, SeqTable? offsets, SeqTable? matchLengths)
    {
        // Frame after frame with one dictionary, the tables are its own already, and with them their
        // logs and averages, which are set together.
        if (ReferenceEquals(_current[0], literalLengths) & ReferenceEquals(_current[1], offsets) & ReferenceEquals(_current[2], matchLengths))
        {
            return;
        }

        Select(literalLengths, SequenceCode.LiteralLength);
        Select(offsets, SequenceCode.Offset);
        Select(matchLengths, SequenceCode.MatchLength);

        void Select(SeqTable? table, SequenceCode code)
        {
            if (table is not null)
            {
                SetCurrent(code, table);
                _tableLog[(int)code] = table.TableLog;
                _expectedTimes2[(int)code] = table.ExpectedTimes2;
            }
        }
    }

    /// <summary>A shared table, copied into the slot when a block needs it there (see <see cref="Prepare"/>).</summary>
    public void Use(SeqTable table)
    {
        int code = (int)table.Code;
        SetCurrent(table.Code, table);
        _tableLog[code] = table.TableLog;
        _expectedTimes2[code] = table.ExpectedTimes2;
    }

    /// <summary>
    /// The array a block decodes its sequences from, once its three tables are chosen: the family's
    /// when the three are the shared tables of one family, the set's own otherwise, the shared tables
    /// among them copied into their slots unless there already.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public SeqSymbol[] Prepare()
    {
        SeqSymbol[]? family = _current[0]?.Family;
        if (family is not null && ReferenceEquals(_current[1]?.Family, family) && ReferenceEquals(_current[2]?.Family, family))
        {
            return family;
        }

        return PrepareOwn();
    }

    /// <summary><see cref="Prepare"/> for a block that mixes its tables: the set's own array.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private SeqSymbol[] PrepareOwn()
    {
        Materialize(SequenceCode.LiteralLength);
        Materialize(SequenceCode.Offset);
        Materialize(SequenceCode.MatchLength);
        return Entries;
    }

    /// <summary>
    /// The repeat mode of a block decoded alongside the one before it, whose tables are in
    /// <paramref name="previous"/>: that block's table of <paramref name="code"/>, shared or copied.
    /// </summary>
    public void RepeatFrom(SequenceTableSet previous, SequenceCode code)
    {
        SeqTable? shared = previous._current[(int)code];
        if (shared is not null)
        {
            Use(shared);
            return;
        }

        int slot = Slot(code);
        int tableLog = previous._tableLog[(int)code];
        previous.Entries.AsSpan(slot, 2 << tableLog).CopyTo(Entries.AsSpan(slot));
        Own(code, tableLog, previous._expectedTimes2[(int)code]);
    }

    /// <summary>libzstd's <c>ZSTD_buildFSETable</c>, into the slot.</summary>
    public void Build(SequenceCode code, ReadOnlySpan<short> norm, int tableLog)
    {
        Own(code, tableLog, SequenceCodes.BuildTable(code, Entries.AsSpan(Slot(code)), norm, tableLog));
    }

    /// <summary>libzstd's <c>ZSTD_buildSeqTable_rle</c>: one state that every sequence takes.</summary>
    public void BuildRle(SequenceCode code, int symbol)
    {
        SequenceCodes.Symbol(code, symbol, out uint baseValue, out byte bits);
        int slot = Slot(code);
        Entries[slot] = new SeqSymbol(code, slot, bits, 0, baseValue);
        Entries[slot + 1] = Entries[slot];
        Own(code, 0, (2 * (nint)baseValue) + ((nint)1 << bits) - 1);
    }

    /// <summary>
    /// The shared table a code decodes with, written only when it changes: each write of a reference
    /// is a call to the GC's write barrier, and frame after frame with one dictionary it stays the same.
    /// </summary>
    private void SetCurrent(SequenceCode code, SeqTable table)
    {
        if (!ReferenceEquals(_current[(int)code], table))
        {
            _current[(int)code] = table;
        }
    }

    private void Own(SequenceCode code, int tableLog, nint expectedTimes2)
    {
        _current[(int)code] = null;
        _held[(int)code] = null;
        _tableLog[(int)code] = tableLog;
        _expectedTimes2[(int)code] = expectedTimes2;
    }

    private void Materialize(SequenceCode code)
    {
        SeqTable? table = _current[(int)code];
        if (table is not null && !ReferenceEquals(table, _held[(int)code]))
        {
            table.Entries.AsSpan(0, 2 << table.TableLog).CopyTo(Entries.AsSpan(Slot(code)));
            _held[(int)code] = table;
        }
    }
}

/// <summary>The three sequence codes: their alphabets, their predefined distributions, their tables.</summary>
internal static class SequenceCodes
{
    public const int MaxLiteralLength = 35;
    public const int MaxMatchLength = 52;
    public const int MaxOffset = 31;
    public const int LiteralLengthMaxLog = 9;
    public const int MatchLengthMaxLog = 9;
    public const int OffsetMaxLog = 8;

    public static ReadOnlySpan<uint> LiteralLengthBase =>
    [
        0, 1, 2, 3, 4, 5, 6, 7,
        8, 9, 10, 11, 12, 13, 14, 15,
        16, 18, 20, 22, 24, 28, 32, 40,
        48, 64, 0x80, 0x100, 0x200, 0x400, 0x800, 0x1000,
        0x2000, 0x4000, 0x8000, 0x10000,
    ];

    public static ReadOnlySpan<byte> LiteralLengthBits =>
    [
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        1, 1, 1, 1, 2, 2, 3, 3,
        4, 6, 7, 8, 9, 10, 11, 12,
        13, 14, 15, 16,
    ];

    public static ReadOnlySpan<uint> MatchLengthBase =>
    [
        3, 4, 5, 6, 7, 8, 9, 10,
        11, 12, 13, 14, 15, 16, 17, 18,
        19, 20, 21, 22, 23, 24, 25, 26,
        27, 28, 29, 30, 31, 32, 33, 34,
        35, 37, 39, 41, 43, 47, 51, 59,
        67, 83, 99, 0x83, 0x103, 0x203, 0x403, 0x803,
        0x1003, 0x2003, 0x4003, 0x8003, 0x10003,
    ];

    public static ReadOnlySpan<byte> MatchLengthBits =>
    [
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        1, 1, 1, 1, 2, 2, 3, 3,
        4, 4, 5, 7, 8, 9, 10, 11,
        12, 13, 14, 15, 16,
    ];

    /// <summary>
    /// An offset code c stands for the value (1 &lt;&lt; c) + c extra bits; the base here is that minus 3,
    /// which turns a value above 3 into the offset itself. Values 1 to 3 are the repeat codes.
    /// </summary>
    public static ReadOnlySpan<uint> OffsetBase =>
    [
        0, 1, 1, 5, 0xD, 0x1D, 0x3D, 0x7D,
        0xFD, 0x1FD, 0x3FD, 0x7FD, 0xFFD, 0x1FFD, 0x3FFD, 0x7FFD,
        0xFFFD, 0x1FFFD, 0x3FFFD, 0x7FFFD, 0xFFFFD, 0x1FFFFD, 0x3FFFFD, 0x7FFFFD,
        0xFFFFFD, 0x1FFFFFD, 0x3FFFFFD, 0x7FFFFFD, 0xFFFFFFD, 0x1FFFFFFD, 0x3FFFFFFD, 0x7FFFFFFD,
    ];

    public static ReadOnlySpan<byte> OffsetBits =>
    [
        0, 1, 2, 3, 4, 5, 6, 7,
        8, 9, 10, 11, 12, 13, 14, 15,
        16, 17, 18, 19, 20, 21, 22, 23,
        24, 25, 26, 27, 28, 29, 30, 31,
    ];

    public static ReadOnlySpan<short> LiteralLengthDefaultNorm =>
    [
        4, 3, 2, 2, 2, 2, 2, 2,
        2, 2, 2, 2, 2, 1, 1, 1,
        2, 2, 2, 2, 2, 2, 2, 2,
        2, 3, 2, 1, 1, 1, 1, 1,
        -1, -1, -1, -1,
    ];

    public static ReadOnlySpan<short> MatchLengthDefaultNorm =>
    [
        1, 4, 3, 2, 2, 2, 2, 2,
        2, 1, 1, 1, 1, 1, 1, 1,
        1, 1, 1, 1, 1, 1, 1, 1,
        1, 1, 1, 1, 1, 1, 1, 1,
        1, 1, 1, 1, 1, 1, 1, 1,
        1, 1, 1, 1, 1, 1, -1, -1,
        -1, -1, -1, -1, -1,
    ];

    public static ReadOnlySpan<short> OffsetDefaultNorm =>
    [
        1, 1, 1, 1, 1, 1, 2, 2,
        2, 1, 1, 1, 1, 1, 1, 1,
        1, 1, 1, 1, 1, 1, 1, 1,
        -1, -1, -1, -1, -1,
    ];

    /// <summary>The predefined tables, built once from the default distributions.</summary>
    public static readonly SeqTable DefaultLiteralLengths;
    public static readonly SeqTable DefaultOffsets;
    public static readonly SeqTable DefaultMatchLengths;

    /// <summary>The room for a code's symbols, 53 at most, in the tables by symbol: whole vectors.</summary>
    private const int AlphabetRoom = 64;

    /// <summary>
    /// For each code, what the entries of a symbol hold that no distribution changes: the base value and
    /// the extra bits where the code's layout puts them, less the 1 that nbBits + 1 doubles by (see
    /// <see cref="BuildTable"/>).
    /// </summary>
    private static readonly ulong[] Templates = new ulong[3 * AlphabetRoom];

    /// <summary>For each code, twice the value a symbol stands for, its extra bits halfway.</summary>
    private static readonly long[] Weights = new long[3 * AlphabetRoom];

    static SequenceCodes()
    {
        foreach (SequenceCode code in (ReadOnlySpan<SequenceCode>)[SequenceCode.LiteralLength, SequenceCode.Offset, SequenceCode.MatchLength])
        {
            int extraShift = code == SequenceCode.Offset ? 0 : 8;
            int nbBitsShift = code == SequenceCode.Offset ? 8 : 0;
            for (int s = 0; s <= MaxSymbol(code); s++)
            {
                Symbol(code, s, out uint baseValue, out byte bits);
                Templates[(AlphabetRoom * (int)code) + s] = ((ulong)baseValue << 16) + ((ulong)bits << extraShift) - (1UL << nbBitsShift);
                Weights[(AlphabetRoom * (int)code) + s] = (2L * baseValue) + (1L << bits) - 1;
            }
        }

        DefaultLiteralLengths = new(SequenceCode.LiteralLength, LiteralLengthDefaultNorm, 6);
        DefaultOffsets = new(SequenceCode.Offset, OffsetDefaultNorm, 5);
        DefaultMatchLengths = new(SequenceCode.MatchLength, MatchLengthDefaultNorm, 6);
        SeqTable.Join(DefaultLiteralLengths, DefaultOffsets, DefaultMatchLengths);
    }

    /// <summary>The largest symbol of a code.</summary>
    public static int MaxSymbol(SequenceCode code) => code switch
    {
        SequenceCode.LiteralLength => MaxLiteralLength,
        SequenceCode.Offset => MaxOffset,
        _ => MaxMatchLength,
    };

    /// <summary>The largest accuracy of a code's table.</summary>
    public static int MaxLog(SequenceCode code) => code switch
    {
        SequenceCode.LiteralLength => LiteralLengthMaxLog,
        SequenceCode.Offset => OffsetMaxLog,
        _ => MatchLengthMaxLog,
    };

    /// <summary>What a symbol of a code stands for: a base value and a number of extra bits.</summary>
    public static void Symbol(SequenceCode code, int symbol, out uint baseValue, out byte bits)
    {
        switch (code)
        {
            case SequenceCode.LiteralLength:
                baseValue = LiteralLengthBase[symbol];
                bits = LiteralLengthBits[symbol];
                break;
            case SequenceCode.Offset:
                baseValue = OffsetBase[symbol];
                bits = OffsetBits[symbol];
                break;
            default:
                baseValue = MatchLengthBase[symbol];
                bits = MatchLengthBits[symbol];
                break;
        }
    }

    /// <summary>
    /// libzstd's <c>ZSTD_buildFSETable</c>: spreads the symbols of a normalized distribution over the
    /// table and folds each symbol's base value and extra bits into its states, each written twice,
    /// whose next states are indices into the <see cref="SequenceTableSet"/> slot of <paramref name="code"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The distribution comes from <see cref="Fse.ReadNCount"/>, which has validated it: every symbol
    /// is within the code's alphabet, and the counts, a symbol below one unit of probability counting
    /// one, sum to the table's size. No index here needs a bounds check.
    /// </para>
    /// <para>
    /// As libzstd's fast spread, without a branch that depends on the counts: the symbols are first
    /// laid down in order, eight copies a write, then scattered over the table. The cells k x step
    /// (modulo the size) for k from 0 run over the whole table once, and the laid-down symbols go to
    /// those below the threshold, in order: every cell is written, the index into the laid-down
    /// symbols moving only on those, and the top cells, written with whatever comes next, are then
    /// given to the symbols below one unit. With no chain from one cell to the next, four cells a
    /// step. Each state is then built whole from its symbol's base value and extra bits, and written
    /// twice in one store.
    /// </para>
    /// </remarks>
    /// <returns>
    /// Twice the value a state stands for on average, its extra bits halfway: how long a length is
    /// expected to be, which decides whether two blocks are decoded side by side.
    /// </returns>
    public static nint BuildTable(SequenceCode code, Span<SeqSymbol> entries, ReadOnlySpan<short> norm, int tableLog)
    {
        Debug.Assert(norm.Length <= MaxMatchLength + 1 && entries.Length >= 2 << tableLog);
        Debug.Assert(MaxSymbol(code) >= norm.Length - 1);

        nint tableSize = (nint)1 << tableLog;
        nint symbolCount = norm.Length;
        Span<ushort> symbolNext = stackalloc ushort[AlphabetRoom];
        Span<byte> spread = stackalloc byte[(1 << LiteralLengthMaxLog) + 8];
        Span<byte> spreadWithHoles = stackalloc byte[(1 << LiteralLengthMaxLog) + 8];
        Span<byte> symbols = stackalloc byte[1 << LiteralLengthMaxLog];
        Span<byte> lowSymbols = stackalloc byte[MaxMatchLength + 1];
        ref ushort next = ref MemoryMarshal.GetReference(symbolNext);
        ref ulong templates = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Templates), AlphabetRoom * (int)code);
        ref byte spreadStart = ref MemoryMarshal.GetReference(spread);
        ref byte cells = ref MemoryMarshal.GetReference(symbols);
        ref byte low = ref MemoryMarshal.GetReference(lowSymbols);
        ref short counts = ref MemoryMarshal.GetReference(norm);
        ref long weights = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Weights), AlphabetRoom * (int)code);

        // ---- per symbol: its first state, and its place in the laid-down order.
        nint lowCount = 0;
        nint laid = 0;
        nint weighted = 0;
        ulong copies = 0;
        for (nint s = 0; s < symbolCount; s++, copies += 0x0101010101010101UL)
        {
            // A count is -1 (below one unit) or positive: its absolute value is the symbol's first
            // state, and the number of states it takes; its sign moves the threshold, its positive
            // part is how many cells it lays down. All by arithmetic on the sign mask: Math.Abs and
            // Math.Max become branches.
            nint count = Unsafe.Add(ref counts, s);
            nint sign = count >> 63;
            nint states = (count ^ sign) - sign;
            Unsafe.Add(ref next, s) = (ushort)states;
            weighted += states * (nint)Unsafe.Add(ref weights, s);

            // Below one unit: next in the list of the top cells, by a store whose index only moves
            // for such a symbol.
            Unsafe.Add(ref low, lowCount) = (byte)s;
            lowCount -= sign;

            // Eight copies of the symbol a write: nearly every count fits in one.
            Bounds.Range(laid, sizeof(ulong), spread.Length);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref spreadStart, laid), copies);
            for (nint i = 8; i < count; i += 8)
            {
                Bounds.Range(laid + i, sizeof(ulong), spread.Length);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref spreadStart, laid + i), copies);
            }

            laid += count & ~sign;
        }

        nint highThreshold = tableSize - 1 - lowCount;
        Debug.Assert(laid == highThreshold + 1);

        // ---- the scatter, four cells a step: see the remarks. The cells of the symbols below one unit,
        // above the threshold, are holes in the step's order, at the indices their positions times the
        // step's inverse give: the laid-down symbols, moved past them, then take every index in turn.
        nint step = Fse.TableStep((int)tableSize);
        if (lowCount != 0)
        {
            WithHoles(ref spreadStart, ref MemoryMarshal.GetReference(spreadWithHoles), tableSize, step, highThreshold);
            spreadStart = ref MemoryMarshal.GetReference(spreadWithHoles);
        }

        Scatter(ref cells, ref spreadStart, tableSize, step);
        for (nint i = 0; i < lowCount; i++)
        {
            Bounds.Index(tableSize - 1 - i, tableSize);
            Unsafe.Add(ref cells, tableSize - 1 - i) = Unsafe.Add(ref low, i);
        }

        // ---- the states, in table order: a symbol's k-th cell decodes the state count + k, which
        // reads nbBits = tableLog - highbit(count + k) bits and continues in the doubled slot at
        // slot + 2 x ((count + k) << nbBits) - 2 x size. The entry is summed, not or-ed, from a
        // template that already takes the 1 off nbBits + 1, the shift that doubles.
        //
        // A counter a symbol, read, incremented and written back each cell, makes a chain through
        // memory whenever a frequent symbol comes back within a few cells: each read waits on the
        // write before. So the two halves of the table are built side by side, each with its own
        // counters, those of the second half starting where the first half leaves them: the count
        // of each symbol in the first half comes from four histograms, each taking every fourth
        // cell, in which no chain forms either.
        nint stateBase = SequenceTableSet.Slot(code) - (2 * tableSize);
        nint bitsOffset = 63 - tableLog - 1;
        nint half = tableSize >> 1;
        Span<ushort> histograms = stackalloc ushort[4 * AlphabetRoom];
        histograms.Clear();
        // SAFETY: a cell holds a symbol of the code's alphabet, below the 64 counters of a histogram.
        ref ushort h = ref MemoryMarshal.GetReference(histograms);
        for (nint u = 0; u < half; u += 4)
        {
            Unsafe.Add(ref h, Unsafe.Add(ref cells, u))++;
            Unsafe.Add(ref h, 64 + Unsafe.Add(ref cells, u + 1))++;
            Unsafe.Add(ref h, 128 + Unsafe.Add(ref cells, u + 2))++;
            Unsafe.Add(ref h, 192 + Unsafe.Add(ref cells, u + 3))++;
        }

        Span<ushort> secondNext = stackalloc ushort[AlphabetRoom];
        ref ushort next2 = ref MemoryMarshal.GetReference(secondNext);
        Debug.Assert(symbolCount <= AlphabetRoom && AlphabetRoom % Vector256<ushort>.Count == 0, "whole vectors within the counters");
        for (nuint s = 0; s < (nuint)symbolCount; s += (nuint)Vector256<ushort>.Count)
        {
            (Vector256.LoadUnsafe(ref next, s) + Vector256.LoadUnsafe(ref h, s) + Vector256.LoadUnsafe(ref h, 64 + s)
                + Vector256.LoadUnsafe(ref h, 128 + s) + Vector256.LoadUnsafe(ref h, 192 + s)).StoreUnsafe(ref next2, s);
        }

        // SAFETY: the table takes two entries a state, 4 x half of them, which the entries hold (asserted
        // above); a cell holds a symbol of the alphabet, which indexes the counters and the templates.
        ref ulong output = ref Unsafe.As<SeqSymbol, ulong>(ref MemoryMarshal.GetReference(entries));
        if (code == SequenceCode.Offset)
        {
            Entries<OffsetLayout>(ref cells, ref next, ref next2, ref templates, ref output, half, bitsOffset, stateBase);
        }
        else
        {
            Entries<LengthLayout>(ref cells, ref next, ref next2, ref templates, ref output, half, bitsOffset, stateBase);
        }
        return weighted >> tableLog;
    }

    /// <summary>
    /// The scatter of <see cref="BuildTable"/>: the symbols of <paramref name="spread"/>, one for each
    /// index of the step's order, into <paramref name="cells"/> at the positions of that order. Every
    /// index takes the next symbol (the cells of the symbols below one unit are holes in
    /// <paramref name="spread"/>, see <see cref="WithHoles"/>): four independent copies a step, each
    /// position from the one before, so that the step is the only constant the loop holds. A method of
    /// its own for its registers: inside the table's build, the JIT spilled the positions of every step
    /// and read them back, and counting the symbols taken made a chain of them, six cycles a cell.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Scatter(ref byte cells, ref byte spread, nint tableSize, nint step)
    {
        nint mask = tableSize - 1;
        nint at = 0;
        ref byte end = ref Unsafe.Add(ref spread, tableSize);
        do
        {
            // SAFETY: the table's size is a power of two from 32, so four bytes at a time end at its end;
            // a position is masked to the table.
            Bounds.Before(ref spread, sizeof(uint), ref end);
            uint four = Unsafe.ReadUnaligned<uint>(ref spread);
            nint p1 = (at + step) & mask;
            nint p2 = (p1 + step) & mask;
            nint p3 = (p2 + step) & mask;
            Unsafe.Add(ref cells, at) = (byte)four;
            Unsafe.Add(ref cells, p1) = (byte)(four >> 8);
            Unsafe.Add(ref cells, p2) = (byte)(four >> 16);
            Unsafe.Add(ref cells, p3) = (byte)(four >> 24);
            at = (p3 + step) & mask;
            spread = ref Unsafe.Add(ref spread, 4);
        }
        while (Unsafe.IsAddressLessThan(ref spread, ref end));
    }

    /// <summary>
    /// The laid-down symbols of <paramref name="spread"/> into <paramref name="withHoles"/>, with a hole
    /// at each index of the step's order whose position is above <paramref name="highThreshold"/>,
    /// a cell the symbols below one unit take afterwards: the order the scatter then fills without a
    /// test. The step is odd, so invertible modulo the table's size: position p is index p times its
    /// inverse. The holes, a few, are sorted; the runs of symbols between them are copied whole.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WithHoles(ref byte spread, ref byte withHoles, nint tableSize, nint step, nint highThreshold)
    {
        nint mask = tableSize - 1;

        // The inverse modulo 2^64 by Newton's iteration, 3 bits correct from the start, 24 after three.
        nint inverse = step;
        inverse *= 2 - (step * inverse);
        inverse *= 2 - (step * inverse);
        inverse *= 2 - (step * inverse);
        Debug.Assert(((step * inverse) & mask) == 1);

        nint holeCount = mask - highThreshold;
        Span<ushort> holes = stackalloc ushort[MaxMatchLength + 1];
        for (nint j = 0; j < holeCount; j++)
        {
            // Insertion in order: the holes are a few.
            ushort hole = (ushort)(((highThreshold + 1 + j) * inverse) & mask);
            nint at = j;
            while (at > 0 && holes[(int)at - 1] > hole)
            {
                holes[(int)at] = holes[(int)at - 1];
                at--;
            }

            holes[(int)at] = hole;
        }

        nint from = 0;
        nint to = 0;
        for (nint j = 0; j < holeCount; j++)
        {
            nint run = holes[(int)j] - to;
            // SAFETY: the holes are positions of the table, sorted, the runs between them within it.
            Bounds.Within(ref Unsafe.Add(ref withHoles, to), run, ref withHoles, ref Unsafe.Add(ref withHoles, tableSize));
            Bounds.Within(ref Unsafe.Add(ref spread, from), run, ref spread, ref Unsafe.Add(ref spread, tableSize));
            Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref withHoles, to), ref Unsafe.Add(ref spread, from), (uint)run);
            from += run;
            to += run + 1;
        }

        Bounds.Within(ref Unsafe.Add(ref withHoles, to), tableSize - to, ref withHoles, ref Unsafe.Add(ref withHoles, tableSize));
        Bounds.Within(ref Unsafe.Add(ref spread, from), tableSize - to, ref spread, ref Unsafe.Add(ref spread, tableSize));
        Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref withHoles, to), ref Unsafe.Add(ref spread, from), (uint)(tableSize - to));
    }

    /// <summary>Where an entry of a code keeps its state's bits: in the low byte for the lengths, the second for the offsets.</summary>
    private interface ILayout
    {
        static abstract int NbBitsShift { get; }
    }

    private readonly struct LengthLayout : ILayout
    {
        public static int NbBitsShift => 0;
    }

    private readonly struct OffsetLayout : ILayout
    {
        public static int NbBitsShift => 8;
    }

    /// <summary>
    /// The states of <see cref="BuildTable"/>, in table order, its two halves side by side, each with
    /// its counters (<paramref name="next"/>, <paramref name="next2"/>): a method of its own, for the
    /// registers, as <see cref="Scatter"/>, and one for each layout of the entries, whose shift is then
    /// a constant rather than a ninth argument read from the stack at every cell.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Entries<TLayout>(
        ref byte cells, ref ushort next, ref ushort next2, ref ulong templates, ref ulong output, nint half, nint bitsOffset,
        nint stateBase)
        where TLayout : ILayout
    {
        ref ulong output2 = ref Unsafe.Add(ref output, 2 * half);
        ref byte cells2 = ref Unsafe.Add(ref cells, half);
        for (nint u = 0; u < half; u++)
        {
            ulong first = Entry(ref next, ref templates, Unsafe.Add(ref cells, u), bitsOffset, stateBase);
            ulong second = Entry(ref next2, ref templates, Unsafe.Add(ref cells2, u), bitsOffset, stateBase);
            output = first;
            Unsafe.Add(ref output, 1) = first;
            output2 = second;
            Unsafe.Add(ref output2, 1) = second;
            output = ref Unsafe.Add(ref output, 2);
            output2 = ref Unsafe.Add(ref output2, 2);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static ulong Entry(ref ushort next, ref ulong templates, nint symbol, nint bitsOffset, nint stateBase)
        {
            nint nextState = Unsafe.Add(ref next, symbol);
            Unsafe.Add(ref next, symbol) = (ushort)(nextState + 1);
            nint doubling = (nint)BitOperations.LeadingZeroCount((ulong)nextState) - bitsOffset;
            nint state = (nextState << (int)doubling) + stateBase;
            return Unsafe.Add(ref templates, symbol) + ((ulong)doubling << TLayout.NbBitsShift) + ((ulong)state << 48);
        }
    }
}
