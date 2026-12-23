using System;
using System.Diagnostics;
using ManagedCompressions.Zstd.Internal;

namespace ManagedCompressions.Zstd;

/// <summary>The upkeep of the double-fast strategy's tagged entries (<see cref="EntryTags"/>): none 2^24 bytes behind the block searched.</summary>
public sealed unsafe partial class ZstdCompressor
{
    /// <summary>Whether the last frame left tagged entries in the tables.</summary>
    private bool _entriesTagged;

    /// <summary>The entries tagged in each table, from the first; the others are to be filled before a frame uses them.</summary>
    private int _taggedHashSize;
    private int _taggedChainSize;

    /// <summary>The lowest index a tagged entry may hold.</summary>
    private uint _oldestEntry;

    /// <summary>
    /// The tables of a frame that starts at <paramref name="start"/>: where they hold no tagged entries, or
    /// some that would soon be too far behind, all of them are set just below it, out of its reach.
    /// </summary>
    private void BeginEntryTags(bool tagged, uint* hashTable, int hashSize, uint* chainTable, int chainSize, uint start, bool restart)
    {
        if (tagged && (restart || !_entriesTagged || hashSize > _taggedHashSize || chainSize > _taggedChainSize || start - _oldestEntry > EntryTags.Range / 4))
        {
            _oldestEntry = start - 1;
            new Span<uint>(hashTable, hashSize).Fill(_oldestEntry);
            new Span<uint>(chainTable, chainSize).Fill(_oldestEntry);
            _taggedHashSize = hashSize;
            _taggedChainSize = chainSize;
        }

        _entriesTagged = tagged;
    }

    /// <summary>Before a block of <paramref name="size"/> bytes at the index <paramref name="current"/>: the entries out of the window replaced when one could fall too far behind.</summary>
    private void SweepEntryTags(uint current, uint size)
    {
        if (_matchState.Tagged && current + size - _oldestEntry >= EntryTags.Range)
        {
            DropEntriesBelow(_matchState.LowLimit, current);
        }
    }

    private void DropEntriesBelow(uint lowest, uint current)
    {
        Debug.Assert(current - _oldestEntry < EntryTags.Range, "every entry's distance is known");
        EntryTags.Sweep(_matchState.HashTable, _taggedHashSize, current, lowest);
        EntryTags.Sweep(_matchState.ChainTable, _taggedChainSize, current, lowest);
        _oldestEntry = lowest - 1;
    }

    /// <summary>libzstd's <c>ZSTD_reduceIndex</c> for tagged entries, the block at <paramref name="current"/> about to be searched.</summary>
    private void ReduceTaggedEntries(uint current, uint correction)
    {
        // First those it would take below the window's start, which libzstd squashes to 0.
        DropEntriesBelow(Math.Max(_matchState.LowLimit, correction + WindowStartIndex), current);
        EntryTags.Reduce(_matchState.HashTable, _taggedHashSize, correction);
        EntryTags.Reduce(_matchState.ChainTable, _taggedChainSize, correction);
        _oldestEntry -= correction;
    }
}
