using System;
using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using ManagedCompressions.Internal;
using ManagedCompressions.Zstd.Internal;

namespace ManagedCompressions.Zstd;

/// <summary>One frame on several threads: its blocks read ahead by some, executed in order by one.</summary>
/// <remarks>
/// <para>
/// A block is decoded in two steps. Reading it, its literals (Huffman) and its sequences (FSE), takes
/// nothing from the blocks before it but tables, and those are described in the source: whoever reads a
/// block that repeats a table reads that table again where it was described. Executing it, copying its
/// literals and its matches, needs the whole content before it. So the readers read blocks as they
/// come, each on its own, into literals and records of sequences, and the thread that decodes the
/// frame executes them one after the other.
/// </para>
/// <para>
/// That thread never waits for a reader to start: it decodes a block that no reader has taken itself,
/// as it does without readers, and while a reader is still at the block it needs, it reads a later one.
/// A busy thread pool costs it nothing but the help, and the work is shared evenly between two threads
/// although a block takes longer to read than to execute.
/// </para>
/// <para>
/// The result and the errors are those of decoding the blocks one after the other. A reader that meets
/// anything wrong only marks the block: the decoding thread decodes it itself when it gets there, and
/// finds the error a frame decoded alone has. A block read without a mark has a valid bitstream, whose
/// records are the sequences a frame decoded alone executes.
/// </para>
/// <para>
/// The decoding thread sets the pace, so the readers take from it what they can. They work out the
/// offsets that repeat an earlier one, but for those that repeat an offset from before the block, which
/// they do not know (see <see cref="ResolveRecords"/>). And they add up what the block's sequences take
/// and write, so that the decoding thread proves them all within their bounds at once, then executes
/// them with no check on any (see <see cref="ExecuteProvenRecords"/>). A block it cannot prove, the last
/// of a frame whose destination has no room to spare for one, goes through the checks of
/// <see cref="ExecuteRecords{TRecords}"/>.
/// </para>
/// </remarks>
public sealed unsafe partial class ZstdDecompressor
{
    /// <summary>The smallest content, or room for one, whose frame <see cref="DecompressAsync"/> reads ahead in.</summary>
    internal const int ReadAheadMin = 512 << 10;

    /// <summary>The most readers of a frame: past three, the thread that executes the blocks sets the pace.</summary>
    internal const int MaxReaders = 3;

    /// <summary>
    /// How many records ahead the source of a match is fetched into the caches, on x64: a match far
    /// back in a large content is in memory only. Known this early because the block's sequences are
    /// already decoded, which the fused loop's are not.
    /// </summary>
    private const int PrefetchDistance = 32;

    /// <summary>
    /// What a reader takes for the first of the three offsets to repeat at the start of a block, twice
    /// and three times it standing for the others: far enough from any offset, and from each other, that
    /// one of them less a few, which some repeat codes make, is still told apart.
    /// </summary>
    private const ulong UnknownOffset = 1UL << 40;

    /// <summary>An offset that is not valid, which no output is large enough for.</summary>
    private const ulong InvalidOffset = 1UL << 62;

    /// <summary>The blocks of the frame being decoded, read ahead, if it is on several threads.</summary>
    private ReadAhead? _activeReadAhead;

    /// <summary>The readers and what they read into, kept from one frame to the next.</summary>
    private ReadAhead? _readAhead;

    /// <summary>
    /// Where the tables this decompressor holds were described, for a frame read ahead: each reader
    /// meets some of the blocks only, and may hold older ones than those its next block repeats. A
    /// section of no length when it does not know, which none it needs is.
    /// </summary>
    private BlockTables _heldTables;

    /// <summary>
    /// For the tests and the fuzzers, the readers of every frame decoded on several threads, whatever its
    /// size; -1 for as many as the size and the degree say. The decoding thread then reads the blocks no
    /// reader has taken rather than decoding them: with 0, it reads and executes every one, and nothing
    /// depends on when the thread pool starts the readers.
    /// </summary>
    internal int ForcedReaders { get; set; } = -1;

    /// <summary>The blocks this decompressor's calls executed from what a reader read, for the tests.</summary>
    internal long BlocksReadAhead { get; private set; }

    /// <summary>Where each table a block decodes with was described: the section's place in the source, in the block or in one before it.</summary>
    private struct BlockTables
    {
        /// <summary>No section: a dictionary's table, or none.</summary>
        public static readonly BlockTables None = new()
        {
            Tree = Section.None, LiteralLengths = Section.None, Offsets = Section.None, MatchLengths = Section.None,
        };

        public Section Tree;
        public Section LiteralLengths;
        public Section Offsets;
        public Section MatchLengths;
    }

    /// <summary>A block's literals or sequences section: its place in the source.</summary>
    private readonly record struct Section(int Start, int Length)
    {
        public static readonly Section None = new(-1, 0);
    }

    /// <summary>A block to read: what the decoding thread leaves for the readers, and what they leave for it.</summary>
    private sealed class ReadBlock
    {
        /// <summary>The block's content in the source.</summary>
        public int Start;
        public int Size;

        /// <summary>The tables it decodes with, its own among them.</summary>
        public BlockTables Tables;

        /// <summary>The literals, but when they are read in place, in the source at <see cref="LiteralStart"/>.</summary>
        public byte[] Literals = [];
        public int LiteralStart;
        public int LiteralCount;

        /// <summary>
        /// A record a sequence, two words each: its lengths, then its offset as an offset code gives a
        /// new one, plus 3. <see cref="PrefetchDistance"/> empty ones follow.
        /// </summary>
        public ulong[] Records = [];
        public int Sequences;

        /// <summary>The records from the first to the last whose offset is one from before the block, for the decoding thread to replace.</summary>
        public int Unresolved;

        /// <summary>The offsets to repeat after the block, perhaps from before it too.</summary>
        public ulong Rep0;
        public ulong Rep1;
        public ulong Rep2;

        /// <summary>The literals the sequences take, and what they write, those literals included.</summary>
        public long Taken;
        public long Written;

        /// <summary>How far before the block's content the farthest match starts: 0 or less if none does.</summary>
        public long Reach;

        /// <summary>The decoding thread is to decode the block itself: a reader found it wrong, or it is not worth handing over.</summary>
        public bool Refused;

        /// <summary>The reader is done with the block, or has nothing to do with it.</summary>
        private volatile bool _read;

        public bool Read
        {
            get => _read;
            set => _read = value;
        }
    }

    /// <summary>Records one after the other, as a reader writes them: no pair of blocks interleaved.</summary>
    private readonly struct SingleRecords : IRecords
    {
        public static int Stride => 2;
    }

    /// <summary>
    /// A compressed block of a frame read ahead: executed from what a reader read, or decoded here when
    /// no reader took it or its reader refused it.
    /// </summary>
    /// <returns>The size of the block's content.</returns>
    private int DecodeBlockReadAhead(
        ReadAhead ahead, ReadOnlySpan<byte> source, int blockStart, int blockSize, Span<byte> destination, int op, int blockSizeMax,
        ReadOnlySpan<byte> history)
    {
        ReadBlock block = ahead.Take(out bool read);
        Debug.Assert(block.Start == blockStart && block.Size == blockSize, "the block planned is the one the frame has here");
        int capacity = destination.Length - op;
        int written;
        if (read && !block.Refused && block.LiteralCount <= Math.Min(blockSizeMax, capacity) && (block.Sequences == 0 || capacity > 0))
        {
            BlocksReadAhead++;
            written = ExecuteReadBlock(block, source, destination, op, blockSizeMax, history);
        }
        else
        {
            HoldTables(source, block);
            written = DecodeCompressedBlock(source, blockStart, blockSize, destination, op, blockSizeMax, history);
        }

        ahead.Executed();
        return written;
    }

    /// <summary>A block's records, then the literals after its last sequence.</summary>
    private int ExecuteReadBlock(
        ReadBlock block, ReadOnlySpan<byte> source, Span<byte> destination, int op, int blockSizeMax, ReadOnlySpan<byte> history)
    {
        ReadOnlySpan<byte> literals = block.LiteralStart >= 0 ? source.Slice(block.LiteralStart) : block.Literals;
        if (block.Sequences == 0)
        {
            return FinishBlock(literals, 0, block.LiteralCount, destination, op, op, blockSizeMax, prefix: false);
        }

        ResolveFromBefore(block);
        ulong rep0 = FromBefore(block.Rep0);
        ulong rep1 = FromBefore(block.Rep1);
        ulong rep2 = FromBefore(block.Rep2);
        ref ulong records = ref MemoryMarshal.GetArrayDataReference(block.Records);
        ref byte frameStart = ref MemoryMarshal.GetReference(destination);
        ref byte firstLiteral = ref MemoryMarshal.GetReference(literals);
        int literal;
        int position;
        if (block.Reach <= op && block.Taken <= block.LiteralCount
            && block.Written <= Math.Min(blockSizeMax, (long)destination.Length - op - WildCopyOverlength))
        {
            // Every match within the frame's output, every literal one there is, and room past the last
            // sequence for what the copies write past their end.
            Bounds.Range(op, (nint)block.Written + WildCopyOverlength, destination.Length);
            literal = (int)block.Taken;
            position = op + (int)block.Written;
            ExecuteProvenRecords(
                ref records, block.Sequences, ref frameStart, ref Unsafe.Add(ref frameStart, op), ref Unsafe.Add(ref frameStart, position),
                ref firstLiteral, ref Unsafe.Add(ref firstLiteral, literal));
        }
        else
        {
            SequenceState state = default;
            state.HistoryGuard = _historyGuard;
            state.Dst = ref Unsafe.Add(ref frameStart, op);
            state.Lit = ref firstLiteral;
            ExecuteRecords<SingleRecords>(
                ref state, ref records, block.Sequences, literals, block.LiteralCount, destination, op, blockSizeMax, history);
            literal = (int)Unsafe.ByteOffset(ref firstLiteral, ref state.Lit);
            position = (int)Unsafe.ByteOffset(ref frameStart, ref state.Dst);
        }

        _rep0 = (uint)rep0;
        _rep1 = (uint)rep1;
        _rep2 = (uint)rep2;
        return FinishBlock(literals, literal, block.LiteralCount, destination, op, position, blockSizeMax, prefix: false);
    }

    /// <summary>
    /// The sequences of a block read ahead, once proven to stay within the output and the literals: each
    /// only has the shape of its copies looked at, and no offset to work out.
    /// </summary>
    /// <param name="record">The first record.</param>
    /// <param name="count">The records, one at least.</param>
    /// <param name="frameStart">The start of the frame's output, for the assertions, as the two ends.</param>
    /// <param name="dst">Where the block's content goes.</param>
    /// <param name="dstEnd">Where the content of its last sequence ends, <see cref="WildCopyOverlength"/> before the end of the room at least.</param>
    /// <param name="lit">The first literal.</param>
    /// <param name="litEnd">The end of the last one a sequence takes, <see cref="LiteralsMargin"/> before the end of their buffer at least.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExecuteProvenRecords(
        ref ulong record, nint count, ref byte frameStart, ref byte dst, ref byte dstEnd, ref byte lit, ref byte litEnd)
    {
        Debug.Assert(count > 0, "a block with sequences");
        ref ulong end = ref Unsafe.Add(ref record, SingleRecords.Stride * count);

        // Where the output will be as the record PrefetchDistance ahead executes: an address only, to
        // prefetch from. The output is pinned (DecompressAsync); were it to move, that would fetch the
        // wrong bytes and change nothing else.
        nuint ahead = (nuint)Unsafe.AsPointer(ref dst);
        if (Sse.IsSupported)
        {
            for (int i = 0; i < PrefetchDistance; i++)
            {
                ulong lengths = Unsafe.Add(ref record, SingleRecords.Stride * i);
                ahead += (nuint)(uint)lengths + (nuint)(lengths >> 32);
            }
        }

        do
        {
            // The lengths as the two halves of their word: no instruction to separate them.
            nint litLength = (nint)Unsafe.As<ulong, uint>(ref record);
            nint matchLength = (nint)Unsafe.Add(ref Unsafe.As<ulong, uint>(ref record), 1);
            nuint offset = (nuint)Unsafe.Add(ref record, 1) - 3;
            if (Sse.IsSupported)
            {
                ulong lengths = Unsafe.Add(ref record, SingleRecords.Stride * PrefetchDistance);
                ahead += (nuint)(uint)lengths;
                Sse.Prefetch0((void*)(ahead - (nuint)Unsafe.Add(ref record, (SingleRecords.Stride * PrefetchDistance) + 1)));
                ahead += (nuint)(lengths >> 32);
            }

            record = ref Unsafe.Add(ref record, SingleRecords.Stride);
            ref byte matchStart = ref Unsafe.Add(ref dst, litLength);
            ref byte match = ref Unsafe.Subtract(ref matchStart, offset);
            if ((litLength <= 32) & (matchLength <= 32) & (offset >= 16))
            {
                // Nine sequences in ten or so: copies with no loop, whose exit would mispredict.
                AssertLiteralCopy(ref frameStart, ref dstEnd, ref litEnd, ref dst, ref lit, 32);
                AssertMatchCopy(ref frameStart, ref dstEnd, ref matchStart, ref match, 32);
                Copy16(ref dst, ref lit);
                Copy16(ref Unsafe.Add(ref dst, 16), ref Unsafe.Add(ref lit, 16));
                Copy16(ref matchStart, ref match);
                Copy16(ref Unsafe.Add(ref matchStart, 16), ref Unsafe.Add(ref match, 16));
            }
            else
            {
                AssertLiteralCopy(ref frameStart, ref dstEnd, ref litEnd, ref dst, ref lit, Wide(litLength, 16));
                WildCopy16(ref dst, ref lit, litLength);
                if (offset >= 16)
                {
                    AssertMatchCopy(ref frameStart, ref dstEnd, ref matchStart, ref match, Wide(matchLength, 16));
                    WildCopy16(ref matchStart, ref match, matchLength);
                }
                else
                {
                    AssertMatchCopy(ref frameStart, ref dstEnd, ref matchStart, ref match, matchLength + 15);
                    OverlapCopy(ref matchStart, ref match, offset, matchLength);
                }
            }

            dst = ref Unsafe.Add(ref matchStart, matchLength);
            lit = ref Unsafe.Add(ref lit, litLength);
        }
        while (Unsafe.IsAddressLessThan(ref record, ref end));

        Debug.Assert(Unsafe.AreSame(ref dst, ref dstEnd) && Unsafe.AreSame(ref lit, ref litEnd), "what the reader added up");
    }

    /// <summary>Reads a block into <paramref name="block"/>: its literals, and its sequences as records.</summary>
    /// <exception cref="ZstdException">The block, or one that describes a table it repeats, is not valid.</exception>
    private void ReadBlockAhead(ReadOnlySpan<byte> source, ReadBlock block, int blockSizeMax)
    {
        HoldTables(source, block);
        EnsureLiterals(ref block.Literals, blockSizeMax);
        int literalsSize = DecodeLiterals(
            source, block.Start, block.Size, blockSizeMax, blockSizeMax, block.Literals, out ReadOnlySpan<byte> literals, out block.LiteralCount);
        block.LiteralStart = Unsafe.AreSame(ref MemoryMarshal.GetReference(literals), ref MemoryMarshal.GetArrayDataReference(block.Literals))
            ? -1
            : (int)Unsafe.ByteOffset(ref MemoryMarshal.GetReference(source), ref MemoryMarshal.GetReference(literals));

        ReadOnlySpan<byte> sequences = source.Slice(block.Start + literalsSize, block.Size - literalsSize);
        int count = DecodeSequencesHeader(sequences, _sequenceTables, null, out int headerSize);
        block.Sequences = count;
        if (count == 0)
        {
            return;
        }

        _sequenceEntropy = true;

        // More sequences than the block has room for, a match of three bytes each at least, are refused
        // as they execute, and get no records.
        if (count > blockSizeMax / 3)
        {
            Throw.Error(ZstdError.BlockTooLarge);
        }

        int words = SingleRecords.Stride * (count + PrefetchDistance);
        if (block.Records.Length < words)
        {
            // Not cleared: a record is written before it is read.
            int most = SingleRecords.Stride * ((blockSizeMax / 3) + PrefetchDistance);
            block.Records = GC.AllocateUninitializedArray<ulong>(Math.Min(most, (int)BitOperations.RoundUpToPowerOf2((uint)words)));
        }

        block.Records.AsSpan(SingleRecords.Stride * count, SingleRecords.Stride * PrefetchDistance).Clear();
        if (!TryBeginSequences(sequences.Slice(headerSize), count, _sequenceTables, _shortBitstream, out SequenceState state)
            || !DecodeRecords(ref state, ref MemoryMarshal.GetArrayDataReference(block.Records)))
        {
            Throw.Error(ZstdError.SequenceBitstream);
        }

        ResolveRecords(block);
    }

    /// <summary>
    /// Works out the offsets of a block's records that repeat an earlier one, and adds up what the
    /// records take and write. The three offsets to repeat from before the block are not known: they
    /// go by a value of their own (<see cref="UnknownOffset"/>), which the decoding thread replaces.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ResolveRecords(ReadBlock block)
    {
        // The library runs on 64-bit platforms only (see Platform): these offsets fit.
        nuint rep0 = unchecked((nuint)UnknownOffset);
        nuint rep1 = 2 * rep0;
        nuint rep2 = 3 * rep0;
        Span<ulong> records = block.Records.AsSpan(0, SingleRecords.Stride * block.Sequences);
        int unresolved = 0;
        long position = 0;
        long taken = 0;
        long reach = 0;
        for (int i = 0; i + 1 < records.Length; i += SingleRecords.Stride)
        {
            ulong lengths = records[i];
            nuint offBase = (nuint)records[i + 1];
            position += (uint)lengths;
            taken += (uint)lengths;
            nuint offset;
            if (offBase > 3)
            {
                offset = offBase - 3;
                rep2 = rep1;
                rep1 = rep0;
                rep0 = offset;
                reach = Math.Max(reach, (long)offset - position);
            }
            else
            {
                offset = ResolveOffset(offBase - 1, (uint)lengths == 0, ref rep0, ref rep1, ref rep2);
                if (offset < UnknownOffset / 2)
                {
                    reach = Math.Max(reach, (long)offset - position);
                }
                else if (offset <= 3 * UnknownOffset)
                {
                    unresolved = (i / SingleRecords.Stride) + 1;
                }
                else
                {
                    // The first of the three less one, when it was one: refused as the block executes.
                    offset = unchecked((nuint)InvalidOffset);
                    reach = long.MaxValue;
                }

                records[i + 1] = offset + 3;
            }

            position += (long)(lengths >> 32);
        }

        block.Unresolved = unresolved;
        block.Rep0 = rep0;
        block.Rep1 = rep1;
        block.Rep2 = rep2;
        block.Taken = taken;
        block.Written = position;
        block.Reach = reach;
    }

    /// <summary>The offsets a reader left to replace, now that those from before the block are known.</summary>
    private void ResolveFromBefore(ReadBlock block)
    {
        Span<ulong> records = block.Records.AsSpan(0, SingleRecords.Stride * block.Unresolved);
        long position = 0;
        for (int i = 0; i + 1 < records.Length; i += SingleRecords.Stride)
        {
            ulong lengths = records[i];
            position += (uint)lengths;
            ulong offset = records[i + 1] - 3;
            if (offset >= UnknownOffset / 2)
            {
                offset = FromBefore(offset);
                records[i + 1] = offset + 3;
                block.Reach = Math.Max(block.Reach, (long)offset - position);
            }

            position += (long)(lengths >> 32);
        }
    }

    /// <summary>An offset as a reader worked it out, with the value of the one from before the block it stands for, if it does.</summary>
    private ulong FromBefore(ulong offset)
    {
        if (offset is < (UnknownOffset / 2) or > (3 * UnknownOffset))
        {
            return offset;
        }

        // Which of the three, and how many times one was taken from it.
        ulong which = (offset + (UnknownOffset / 2)) / UnknownOffset;
        ulong less = (which * UnknownOffset) - offset;
        ulong value = which == 1 ? _rep0 : which == 2 ? _rep1 : _rep2;
        return value > less ? value - less : InvalidOffset;
    }

    /// <summary>
    /// Makes the tables <paramref name="block"/> repeats the current ones: those this decompressor does
    /// not hold are read again where they were described, the earliest first. The tables the block
    /// describes itself are counted as held: decoding it reads them.
    /// </summary>
    /// <remarks>
    /// Blocks come in the frame's order, so a table held was described no later than the one needed,
    /// and a dictionary's, or none, is still there when a block needs it. A section may describe other
    /// tables than the one it is read again for, which the block repeats from a later section, if at
    /// all: that one, no longer held, is read again after it.
    /// </remarks>
    private void HoldTables(ReadOnlySpan<byte> source, ReadBlock block)
    {
        ref BlockTables held = ref _heldTables;
        ref BlockTables needed = ref block.Tables;
        if (needed.Tree != held.Tree && needed.Tree.Start >= 0)
        {
            if (needed.Tree.Start < block.Start)
            {
                ReadOnlySpan<byte> section = source.Slice(needed.Tree.Start, needed.Tree.Length);
                _huffman.Read(section.Slice(HuffmanHeaderSize(section[0])));
                _currentHuffman = _huffman;
                _literalEntropy = true;
            }

            held.Tree = needed.Tree;
        }

        while (true)
        {
            var next = new Section(block.Start, 0);
            Earliest(held.LiteralLengths, needed.LiteralLengths, ref next);
            Earliest(held.Offsets, needed.Offsets, ref next);
            Earliest(held.MatchLengths, needed.MatchLengths, ref next);
            if (next.Start == block.Start)
            {
                break;
            }

            _sequenceEntropy = true;
            ReadOnlySpan<byte> section = source.Slice(next.Start, next.Length);
            DecodeSequencesHeader(section, _sequenceTables, null, out _);
            DescribedTables(section, next, ref held);
        }

        held = needed;

        static void Earliest(Section held, Section needed, ref Section next)
        {
            if (needed != held && needed.Start >= 0 && needed.Start < next.Start)
            {
                next = needed;
            }
        }
    }

    /// <summary>The tables a sequences section describes, rather than repeats, now those of <paramref name="tables"/>.</summary>
    /// <returns>The number of sequences the section declares, or -1 if it is too short to.</returns>
    private static int DescribedTables(ReadOnlySpan<byte> content, Section section, ref BlockTables tables)
    {
        int count = PeekSequenceCount(content, out int countSize);
        if (count <= 0 || countSize >= content.Length)
        {
            return count;
        }

        const int Repeat = 3;
        int modes = content[countSize];
        if ((modes >> 6) != Repeat)
        {
            tables.LiteralLengths = section;
        }

        if (((modes >> 4) & 3) != Repeat)
        {
            tables.Offsets = section;
        }

        if (((modes >> 2) & 3) != Repeat)
        {
            tables.MatchLengths = section;
        }

        return count;
    }

    /// <summary>
    /// A block's sequences, all of them, into records from <paramref name="records"/>: the lengths, then
    /// the offset as <see cref="DecodeSequencePair"/> writes them.
    /// </summary>
    /// <returns>Whether the bitstream ends with the last sequence, as a valid one does.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool DecodeRecords(ref SequenceState state, ref ulong records)
    {
        ref byte bits = ref state.Bits;
        nint ptr = state.Ptr;
        nint bc = state.Consumed;
        ulong container = state.Container;
        ref SeqSymbol tables = ref state.Tables;
        nint llState = state.LiteralLengthState;
        nint mlState = state.MatchLengthState;
        nint ofState = state.OffsetState;
        ref ulong output = ref records;
        nint left = state.NbSeq;
        ulong lengths;
        ulong offBase;

        // Every sequence but the last, which reads no states.
        while (--left > 0)
        {
            ulong llEntry = SeqEntry.Load(ref tables, llState);
            ulong mlEntry = SeqEntry.Load(ref tables, mlState);
            ulong ofEntry = SeqEntry.Load(ref tables, ofState);
            if ((((llEntry | mlEntry) & 0x1F00) == 0) & (ptr >= FastLoopMinPtr))
            {
                offBase = OffBase(container << (int)bc, ofEntry);
                nint consumed = CommonNextStates(llEntry, mlEntry, ofEntry, bc, container, ref llState, ref mlState, ref ofState);
                ptr -= (consumed >> 3) & 0x1F;
                bc = consumed & 7;
                Debug.Assert(ptr >= 0, "a reload within the bitstream");
                container = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bits, ptr));
                lengths = (ulong)SeqEntry.LengthBase(llEntry) | ((ulong)SeqEntry.LengthBase(mlEntry) << 32);
            }
            else
            {
                DecodeFull(
                    llEntry, mlEntry, ofEntry, ref bits, ref ptr, ref bc, ref container, ref llState, ref mlState, ref ofState,
                    out lengths, out offBase);
            }

            Bounds.Within(ref output, 2, ref records, ref Unsafe.Add(ref records, 2 * state.NbSeq));
            output = lengths;
            Unsafe.Add(ref output, 1) = offBase;
            output = ref Unsafe.Add(ref output, 2);
        }

        state.Ptr = ptr;
        state.Consumed = bc;
        state.Container = container;
        state.LiteralLengthState = llState;
        state.MatchLengthState = mlState;
        state.OffsetState = ofState;
        Bounds.Within(ref output, 2, ref records, ref Unsafe.Add(ref records, 2 * state.NbSeq));
        DecodeLastRecord(ref state, out output, out Unsafe.Add(ref output, 1));
        return state.Ptr == 0 && state.Consumed == 64;
    }

    /// <summary>The last sequence of a block, as <see cref="DecodeSequence"/> decodes it, into a record.</summary>
    private static void DecodeLastRecord(ref SequenceState s, out ulong lengths, out ulong offBase)
    {
        ulong llEntry = SeqEntry.Load(ref s.Tables, s.LiteralLengthState);
        ulong mlEntry = SeqEntry.Load(ref s.Tables, s.MatchLengthState);
        ulong ofEntry = SeqEntry.Load(ref s.Tables, s.OffsetState);
        nint llBits = SeqEntry.LengthExtraBits(llEntry);
        nint mlBits = SeqEntry.LengthExtraBits(mlEntry);
        nint ofBits = SeqEntry.OffsetExtraBits(ofEntry);
        offBase = OffBase(s.Container << (int)s.Consumed, ofEntry);
        s.Consumed += ofBits;
        nuint matchLength = SeqEntry.LengthBase(mlEntry) + ReadBits(s.Container, s.Consumed, mlBits);
        s.Consumed += mlBits;
        if (llBits + mlBits + ofBits >= 57 - (SequenceCodes.LiteralLengthMaxLog + SequenceCodes.MatchLengthMaxLog + SequenceCodes.OffsetMaxLog))
        {
            Reload(ref s.Bits, ref s.Ptr, ref s.Consumed, ref s.Container);
        }

        nuint litLength = SeqEntry.LengthBase(llEntry) + ReadBits(s.Container, s.Consumed, llBits);
        s.Consumed += llBits;
        lengths = (ulong)litLength | ((ulong)matchLength << 32);
    }

    /// <summary>
    /// The blocks of a frame between the thread that decodes it and its readers: a ring of blocks,
    /// planned by the decoding thread as it goes, taken by the readers in order.
    /// </summary>
    private sealed class ReadAhead
    {
        /// <summary>
        /// The blocks in flight, whatever the readers: enough that they always have one to take while the
        /// decoding thread executes, few enough that their literals and records stay in the caches.
        /// </summary>
        private const int Blocks = 16;

        /// <summary>
        /// The least work, in nanoseconds or so, there must be in reading the blocks planned at once to
        /// wake a reader up for: with less, the threads take longer to pass the blocks on. Those of a
        /// content made of long matches never have as much, and decode at several GB/s as it is.
        /// </summary>
        private const int FirstReaderWork = 8 << 10;

        /// <summary>The work past that for which another reader is woken up.</summary>
        private const int NextReaderWork = 32 << 10;

        /// <summary>The work of reading a sequence, a byte of compressed literals being 1.</summary>
        private const int SequenceWork = 6;

        private readonly ReadBlock[] _blocks = new ReadBlock[Blocks];
        private readonly Reader[] _readers;

        /// <summary>How many of <see cref="_readers"/> the frame is to have, and has: they start with the first blocks worth one.</summary>
        private int _wanted;
        private int _started;

        /// <summary>The decoding thread's own reader, for the blocks it reads while it waits: it meets later blocks than the decompressor does.</summary>
        private readonly ZstdDecompressor _own;

        /// <summary>
        /// Where idle readers wait for a block to be planned or the frame to be over, which are only
        /// changed holding it: no wake-up is missed, however many readers there are.
        /// </summary>
        private readonly object _planGate = new();

        /// <summary>Where the decoding thread waits for a block to be read, which its reader tells holding it.</summary>
        private readonly object _readGate = new();

        // ---- the frame
        private byte* _source;
        private int _length;
        private int _blockSizeMax;
        private DictionaryEntropy? _entropy;

        // ---- the plan, the decoding thread's own: where the next block header is, and the tables so far
        private int _at;
        private bool _planEnded;
        private BlockTables _tables;

        // ---- counts of the frame's compressed blocks: executed <= taken <= planned <= executed + Blocks
        private int _executed;
        private int _takenCount;
        private int _plannedCount;
        private volatile bool _over;
        private bool _always;

        public ReadAhead(ZstdDecompressor owner)
        {
            _own = new ZstdDecompressor(owner);
            _readers = new Reader[MaxReaders];
            for (int i = 0; i < MaxReaders; i++)
            {
                _readers[i] = new Reader(this, new ZstdDecompressor(owner));
            }

            for (int i = 0; i < Blocks; i++)
            {
                _blocks[i] = new ReadBlock();
            }
        }

        /// <summary>
        /// Plans the first blocks of the frame at <paramref name="source"/>, for up to
        /// <paramref name="readers"/> readers. The source must stay pinned until <see cref="End"/>.
        /// <paramref name="always"/> says whether every block is read, as <see cref="ForcedReaders"/> does.
        /// </summary>
        /// <returns>Whether these blocks are worth reading: if not, no reader has started yet.</returns>
        public bool Start(byte* source, int length, in FrameHeader header, DictionaryEntropy? entropy, int readers, bool always)
        {
            _always = always;
            _source = source;
            _length = length;
            _blockSizeMax = header.BlockSizeMax;
            _at = header.HeaderSize;
            _planEnded = false;
            _tables = BlockTables.None;
            _executed = 0;
            _takenCount = 0;
            _plannedCount = 0;
            _over = false;

            // The dictionary's table of two literals an entry built here, as every reader reads it.
            entropy?.Huffman.BuildDoubleForSharing();
            _entropy = entropy;
            _own.BeginReading(entropy);
            _started = 0;
            _wanted = Math.Min(readers, MaxReaders);
            return Plan();
        }

        /// <summary>One reader fewer, before any has started: another helper has its thread.</summary>
        public void SpareOne() => _wanted--;

        /// <summary>
        /// The next block the decoding thread executes: read, or, when <paramref name="read"/> is false,
        /// to be decoded by it, no reader having taken it.
        /// </summary>
        public ReadBlock Take(out bool read)
        {
            // Half the ring at a time, so as not to wake the readers for each block.
            if (_plannedCount - _executed <= Blocks / 2)
            {
                Plan();
            }

            int index = _executed;
            if (index == _plannedCount)
            {
                // The plan goes as far as the frame holds together, by the checks its decoding makes.
                throw new UnreachableException("A compressed block that was not planned.");
            }

            ReadBlock block = _blocks[index % Blocks];
            if (!_always && Interlocked.CompareExchange(ref _takenCount, index + 1, index) == index)
            {
                read = false;
                return block;
            }

            read = true;
            while (!block.Read)
            {
                if (TryTake(out ReadBlock? later))
                {
                    ReadInto(_own, later);
                    continue;
                }

                // The reader marks the block, then takes the gate: it finds this thread waiting, or this
                // thread finds the mark.
                var spin = new SpinWait();
                while (!block.Read && !spin.NextSpinWillYield)
                {
                    spin.SpinOnce();
                }

                lock (_readGate)
                {
                    while (!block.Read)
                    {
                        Monitor.Wait(_readGate);
                    }
                }
            }

            return block;
        }

        /// <summary>The block <see cref="Take"/> gave is executed: its place in the ring is free.</summary>
        public void Executed() => _executed++;

        /// <summary>
        /// The frame is decoded, or refused: stops the readers, and waits for those that run, which then
        /// no longer read the source. To be called again when the wait is interrupted: it goes on from there.
        /// </summary>
        public void End()
        {
            lock (_planGate)
            {
                _over = true;
                Monitor.PulseAll(_planGate);
            }

            for (int i = 0; i < _started; i++)
            {
                _readers[i].End();
            }

            _started = 0;
            _source = null;
            _entropy = null;
        }

        /// <summary>
        /// Plans blocks while the ring has room: each compressed block of the frame, with where its tables
        /// are described. It ends with the frame, or at the first block that does not hold together, which
        /// the decoding thread refuses when it gets there.
        /// </summary>
        /// <returns>Whether the blocks planned are worth a reader.</returns>
        private bool Plan()
        {
            int planned = _plannedCount;
            int work = 0;
            var source = new ReadOnlySpan<byte>(_source, _length);
            while (!_planEnded && planned - _executed < Blocks)
            {
                if (_length - _at < FrameFormat.BlockHeaderSize)
                {
                    _planEnded = true;
                    break;
                }

                int header = source[_at] | (source[_at + 1] << 8) | (source[_at + 2] << 16);
                int type = (header >> 1) & 3;
                int size = header >> 3;
                int start = _at + FrameFormat.BlockHeaderSize;
                int stored = type == 1 ? 1 : size;
                if (type == 3 || size > _blockSizeMax || stored > _length - start)
                {
                    _planEnded = true;
                    break;
                }

                _planEnded = (header & 1) != 0;
                _at = start + stored;
                if (type != 2)
                {
                    continue;
                }

                ReadBlock block = _blocks[planned % Blocks];
                block.Start = start;
                block.Size = size;

                block.Refused = true;

                // One whose sections do not hold together is refused when the decoding thread gets there.
                ReadOnlySpan<byte> content = source.Slice(start, size);
                if (TryPeekLiteralsSection(content, out int literalsSize))
                {
                    int literalsType = content[0] & 3;
                    if (literalsType == 2)
                    {
                        _tables.Tree = new Section(start, literalsSize);
                    }

                    int sequences = DescribedTables(
                        content.Slice(literalsSize), new Section(start + literalsSize, size - literalsSize), ref _tables);
                    work += (literalsType >= 2 ? literalsSize : 0) + (SequenceWork * sequences);
                    block.Refused = false;
                }

                block.Tables = _tables;
                planned++;
            }

            if (planned == _plannedCount)
            {
                return false;
            }

            // The blocks planned are for readers to read, or all for the decoding thread to decode.
            int readers = _always ? MaxReaders : work < FirstReaderWork ? 0 : 1 + ((work - FirstReaderWork) / NextReaderWork);
            for (int i = _plannedCount; i < planned; i++)
            {
                ReadBlock block = _blocks[i % Blocks];
                block.Refused |= readers == 0;
                block.Read = block.Refused;
            }

            readers = Math.Min(readers, _wanted);
            int awake = Math.Min(readers, _started);
            lock (_planGate)
            {
                Volatile.Write(ref _plannedCount, planned);
                for (int i = 0; i < awake; i++)
                {
                    Monitor.Pulse(_planGate);
                }
            }

            while (_started < readers)
            {
                _readers[_started++].Start(_entropy);
            }

            return readers > 0;
        }

        /// <summary>Takes the next block to read that nobody has: none when all those planned are taken.</summary>
        /// <remarks>
        /// The blocks the decoding thread keeps for itself are passed over. It waits for no reader before
        /// it decodes one and plans another in its place: whether a block is one of them is only asked
        /// before it is taken, while it cannot have been replaced, and never after.
        /// </remarks>
        private bool TryTake([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ReadBlock? block)
        {
            int index = Volatile.Read(ref _takenCount);
            while (index < Volatile.Read(ref _plannedCount))
            {
                block = _blocks[index % Blocks];
                bool toRead = !block.Read;
                int seen = Interlocked.CompareExchange(ref _takenCount, index + 1, index);
                if (seen != index)
                {
                    index = seen;
                    continue;
                }

                if (toRead)
                {
                    return true;
                }

                index++;
            }

            block = null;
            return false;
        }

        /// <summary>Reads a block taken, and tells the decoding thread.</summary>
        private void ReadInto(ZstdDecompressor reader, ReadBlock block)
        {
            try
            {
                reader.ReadBlockAhead(new ReadOnlySpan<byte>(_source, _length), block, _blockSizeMax);
            }
            catch (Exception)
            {
                // Invalid data, or no memory for its records: the decoding thread decodes the block
                // itself, and reports what it meets. The reader may hold any part of its tables.
                block.Refused = true;
                reader._heldTables = default;
            }

            block.Read = true;
            lock (_readGate)
            {
                Monitor.Pulse(_readGate);
            }
        }

        /// <summary>A reader's work: the blocks it takes, one at a time, until the frame is over.</summary>
        private void ReadBlocks(ZstdDecompressor reader)
        {
            while (!_over)
            {
                if (TryTake(out ReadBlock? block))
                {
                    ReadInto(reader, block);
                    continue;
                }

                var spin = new SpinWait();
                while (Idle && !spin.NextSpinWillYield)
                {
                    spin.SpinOnce();
                }

                lock (_planGate)
                {
                    while (Idle)
                    {
                        Monitor.Wait(_planGate);
                    }
                }
            }
        }

        /// <summary>Whether a reader has nothing to do: every block planned is taken, and the frame is not over.</summary>
        private bool Idle => !_over && Volatile.Read(ref _takenCount) >= Volatile.Read(ref _plannedCount);

        /// <summary>
        /// One reader, a work item of the thread pool, with a decompressor of its own. One the pool has
        /// not started by the end of the frame is reclaimed, and never waited for.
        /// </summary>
        private sealed class Reader(ReadAhead ahead, ZstdDecompressor decompressor) : IThreadPoolWorkItem
        {
            private const int Pending = 0;
            private const int Running = 1;
            private const int Reclaimed = 2;

            private readonly ManualResetEventSlim _done = new(initialState: false);
            private int _state = Reclaimed;

            public void Start(DictionaryEntropy? entropy)
            {
                decompressor.BeginReading(entropy);
                _done.Reset();
                Volatile.Write(ref _state, Pending);
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
            }

            public void End()
            {
                if (Interlocked.CompareExchange(ref _state, Reclaimed, Pending) == Running)
                {
                    _done.Wait();
                }
            }

            void IThreadPoolWorkItem.Execute()
            {
                if (Interlocked.CompareExchange(ref _state, Running, Pending) != Pending)
                {
                    return;
                }

                try
                {
                    ahead.ReadBlocks(decompressor);
                }
                finally
                {
                    _done.Set();
                }
            }
        }
    }

    /// <summary>The state a decompressor starts a frame from, one that may meet some of its blocks only.</summary>
    private void BeginReading(DictionaryEntropy? entropy)
    {
        BeginFrame(entropy);
        _heldTables = BlockTables.None;
    }
}
