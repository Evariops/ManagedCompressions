using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;

namespace ManagedCompressions.Zstd.Internal;

/// <summary>
/// The tag of a table's entry, as a type argument of the match finders: bits that depend on the bytes a
/// candidate is compared by only, added to its index.
/// </summary>
internal interface IEntryTags
{
    /// <summary>The tag of eight bytes, from their product by <see cref="Hash8.Multiplier"/>.</summary>
    static abstract uint Long(ulong product);

    /// <summary>The tag of four bytes.</summary>
    static abstract uint Short(uint bytes);
}

/// <summary>An entry is the index alone, as libzstd's.</summary>
internal readonly struct NoEntryTags : IEntryTags
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Long(ulong product) => 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Short(uint bytes) => 0;
}

/// <summary>
/// An entry is the index plus a tag in the top byte, modulo 2^32: the search knows from the entry alone,
/// but once in 256, that the candidate's bytes are others.
/// </summary>
/// <remarks>
/// <para>
/// In a large window nearly every entry holds a candidate, and nearly none matches; libzstd reads the
/// bytes of each to know, wherever they are in the window: in the third level of cache, or in memory.
/// Those reads, and the branches that waited for them, took half of level 3's match finding.
/// </para>
/// <para>
/// An entry less the one a search finds, <c>(current + tag) - (index + tag')</c>, is the distance when
/// the tags are the same, and otherwise the distance plus a multiple of 2^24. So one compare with the
/// farthest distance the window allows tests both the window and the tag, as long as no entry is 2^24
/// bytes behind: before some is, the entries out of the window are replaced (<see cref="Sweep"/>).
/// </para>
/// <para>
/// A candidate refused by its tag has other bytes, which the search would have refused: the matches are
/// libzstd's. The short tag is of the four bytes compared, not of the five to seven hashed, which a
/// match may differ by; and its multiplier is not that of <see cref="Hash4"/>, whose top bits, the
/// table's index, are the same for every candidate found there.
/// </para>
/// </remarks>
internal readonly unsafe struct EntryTags : IEntryTags
{
    /// <summary>The distances an entry tells apart, and the lowest bit of the tags.</summary>
    public const uint Range = 1u << 24;

    /// <summary>The largest window whose entries may be tagged: a sweep every half range at most.</summary>
    public const int MaxWindowLog = 23;

    /// <summary>Where an entry's tag begins.</summary>
    public const int Shift = 24;

    private const uint TagMask = ~(Range - 1);

    /// <summary>
    /// Whether a frame of these parameters may tag its entries, those of the fast strategies or of the rows: on
    /// x64, where it was measured. The fast strategy's one table is small, and so near the candidates of a
    /// window up to 64 KiB that their bytes are compared as soon as their tags.
    /// </summary>
    public static bool Fit(in CompressionParameters parameters) =>
        X86Base.IsSupported && parameters.WindowLog <= MaxWindowLog
        && (parameters.Strategy == Strategy.DoubleFast || (parameters.Strategy == Strategy.Fast && parameters.WindowLog > 16) || FitRows(parameters));

    /// <summary>Whether the rows of these parameters may be <see cref="PackedRowSearch{THash, TRow, TDictionary}"/>'s: with the vectors to compare them.</summary>
    private static bool FitRows(in CompressionParameters parameters) =>
        Avx2.IsSupported && parameters.UsesRowMatchFinder;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Long(ulong product) => (uint)product & TagMask;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Short(uint bytes) => (bytes * 2246822519u) & TagMask;

    /// <summary>
    /// The entries of the <paramref name="size"/> first (a multiple of a vector's) whose index is below
    /// <paramref name="lowest"/> replaced by the one just below it, every entry being less than
    /// <see cref="Range"/> behind <paramref name="current"/>.
    /// </summary>
    public static void Sweep(uint* table, int size, uint current, uint lowest)
    {
        Vector<uint> positions = new(current);
        Vector<uint> farthest = new(current - lowest);
        Vector<uint> below = new(lowest - 1);
        for (int i = 0; i < size; i += Vector<uint>.Count)
        {
            Vector<uint> entries = Vector.Load(table + i);
            Vector<uint> distances = (positions - entries) & new Vector<uint>(~TagMask);
            Vector.ConditionalSelect(Vector.GreaterThan(distances, farthest), below, entries).Store(table + i);
        }
    }

    /// <summary>The indices of the <paramref name="size"/> first entries moved down by <paramref name="correction"/>, their tags kept.</summary>
    public static void Reduce(uint* table, int size, uint correction)
    {
        Vector<uint> corrections = new(correction);
        for (int i = 0; i < size; i += Vector<uint>.Count)
        {
            (Vector.Load(table + i) - corrections).Store(table + i);
        }
    }
}
