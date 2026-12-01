using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ManagedCompressions.Internal;
using static ManagedCompressions.Lz4.Internal.Lz4Common;

namespace ManagedCompressions.Lz4.Internal;

/// <summary>
/// lz4's fast compressor with its state from block to block, <c>LZ4_stream_t</c>, as lz4frame drives it:
/// <c>LZ4_compress_fast_continue</c> for linked blocks (the history in a prefix, an external
/// dictionary, or an attached dictionary), <c>LZ4_compress_fast_extState_fastReset</c> for independent
/// ones, and the dictionaries' <c>LZ4_loadDict</c>, <c>LZ4_saveDict</c> and
/// <c>LZ4_attach_dictionary</c>. It writes lz4 1.11.1's bytes for the same calls, history included:
/// a table kept from block to block, numbered by <see cref="_currentOffset"/>, whose stale entries
/// are skipped where lz4 skips them.
/// </summary>
/// <remarks>
/// A port of <c>LZ4_compress_generic_validated</c> with its directives as type parameters, the output
/// always limited (lz4frame never gives the bound). <see cref="Lz4FastEncoder"/> stays the one-shot
/// compressor of <see cref="Lz4Compressor"/>, tuned for a cleared table; this one is lz4's state.
/// </remarks>
internal sealed unsafe class Lz4FastStream
{
    /// <summary>LZ4_HASHLOG: 12 bits of 32-bit entries, 13 of 16-bit ones, in 16 KiB.</summary>
    private const int HashLog = 12;
    private const int HashSizeU32 = 1 << HashLog;
    private const int TableBytes = HashSizeU32 * sizeof(uint);
    private const int SkipTrigger = 6;
    private const int Limit64K = (64 * 1024) + (MatchFindLimit - 1);
    private const int HashUnit = 8;
    private const uint Kb64 = 64 * 1024;

    /// <summary>Inputs from this size clear the table rather than reject its stale entries: <c>LZ4_CLEAR_TABLE_THRESHOLD</c>.</summary>
    private const int ClearTableThreshold = TableBytes / 16;

    /// <summary>From this size, an attached dictionary's table is copied rather than looked into: <c>LZ4_DICTCTX_COPY_THRESHOLD</c>.</summary>
    private const int DictCtxCopyThreshold = TableBytes / 8 < 4096 ? TableBytes / 8 : 4096;

    private const int AccelerationMax = 65537;

    /// <summary>
    /// Below this, <see cref="CompressFromCleared"/> leaves its table tagged rather than clearing it. A
    /// larger block probes enough of the table for a cleared one, all in the cache once cleared, to pay
    /// for its clearing: silesia in blocks of 2 KiB ran at 0.77x of lz4 tagged, 0.93x cleared. Below it,
    /// the clearing costs more than it saves: 1.20x tagged against 0.95x cleared in blocks of 256 bytes,
    /// and JSON records of 816 bytes on average run as fast either way.
    /// </summary>
    private const int TagBelow = 1024;

    internal enum TableKind : uint
    {
        Cleared = 0,
        ByPtr = 1,
        ByU32 = 2,
        ByU16 = 3,

        /// <summary>
        /// Not lz4's: the 16-bit table of <see cref="CompressFromCleared"/>, numbered on from block to
        /// block. Every other compression clears it first, as a table of another kind.
        /// </summary>
        Tagged = 4,
    }

    private readonly uint[] _tableArray = GC.AllocateArray<uint>(HashSizeU32, pinned: true);
    private readonly uint* _hashTable;

    /// <summary>The one-shot loop's cold state, for <see cref="CompressFastReset"/>'s large blocks.</summary>
    private readonly Lz4FastEncoder.Cold[] _cold = GC.AllocateArray<Lz4FastEncoder.Cold>(1, pinned: true);

    // LZ4_stream_t_internal.
    private uint _currentOffset;
    private TableKind _tableType;
    private byte* _dictionary;
    private uint _dictSize;
    private Lz4FastStream? _dictCtx;

    public Lz4FastStream()
    {
        _hashTable = (uint*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_tableArray));
    }

    /// <summary>The history's end, where a prefix-mode block starts.</summary>
    public byte* DictionaryEnd => _dictSize != 0 ? _dictionary + _dictSize : null;

    public uint DictionarySize => _dictSize;

    /// <summary><c>LZ4_initStream</c>: everything cleared.</summary>
    public void Init()
    {
        Array.Clear(_tableArray);
        _currentOffset = 0;
        _tableType = TableKind.Cleared;
        _dictionary = null;
        _dictSize = 0;
        _dictCtx = null;
    }

    /// <summary>
    /// The <c>memcpy</c> of an <c>LZ4_stream_t</c>: another state's table and history, which this one then
    /// goes on from as the other would.
    /// </summary>
    public void CopyStateFrom(Lz4FastStream other)
    {
        other._tableArray.CopyTo(_tableArray, 0);
        _currentOffset = other._currentOffset;
        _tableType = other._tableType;
        _dictionary = other._dictionary;
        _dictSize = other._dictSize;
        _dictCtx = other._dictCtx;
    }

    /// <summary><c>LZ4_resetStream_fast</c>.</summary>
    public void ResetFast() => PrepareTable(0, TableKind.ByU32);

    /// <summary><c>LZ4_attach_dictionary</c>.</summary>
    public void AttachDictionary(Lz4FastStream? dictionary)
    {
        if (dictionary is not null)
        {
            if (_currentOffset == 0)
            {
                _currentOffset = Kb64;
                _tableType = TableKind.ByU32;
            }

            if (dictionary._dictSize == 0)
            {
                dictionary = null;
            }
        }

        _dictCtx = dictionary;
    }

    /// <summary>
    /// <c>LZ4_loadDict</c>: the last 64 KiB of <paramref name="dictionary"/>, a position every three
    /// bytes (a <c>_ld_fast</c> load). The dictionary must stay where it is while it serves.
    /// </summary>
    public int LoadDict(byte* dictionary, int dictSize)
    {
        byte* p = dictionary;
        byte* dictEnd = p + dictSize;

        // LZ4_resetStream: all cleared, then the offset moved a whole window on.
        Init();
        _currentOffset += Kb64;
        _tableType = TableKind.ByU32;
        if (dictSize < HashUnit)
        {
            return 0;
        }

        if (dictEnd - p > Kb64)
        {
            p = dictEnd - Kb64;
        }

        _dictionary = p;
        _dictSize = (uint)(dictEnd - p);
        uint idx32 = _currentOffset - _dictSize;
        while (p <= dictEnd - HashUnit)
        {
            _hashTable[Hash5(Read64(p))] = idx32;
            p += 3;
            idx32 += 3;
        }

        return (int)_dictSize;
    }

    /// <summary><c>LZ4_saveDict</c>: up to 64 KiB of history moved into <paramref name="safeBuffer"/>; its size.</summary>
    public int SaveDict(byte* safeBuffer, int dictSize)
    {
        if (dictSize < 0)
        {
            dictSize = 0;
        }

        if ((uint)dictSize > Kb64)
        {
            dictSize = (int)Kb64;
        }

        if ((uint)dictSize > _dictSize)
        {
            dictSize = (int)_dictSize;
        }

        if (dictSize > 0)
        {
            byte* previousDictEnd = _dictionary + _dictSize;
            Buffer.MemoryCopy(previousDictEnd - dictSize, safeBuffer, dictSize, dictSize);
        }

        _dictionary = safeBuffer;
        _dictSize = (uint)dictSize;
        return dictSize;
    }

    /// <summary>
    /// A block under 64 KiB plus 11 bytes, as lz4 compresses it from a cleared state
    /// (<c>LZ4_initStream</c>, then <c>LZ4_compress_fast_extState_fastReset</c>). From
    /// <see cref="TagBelow"/> on, the table is cleared first. Below, it is not: positions are numbered on
    /// from the block before, and an entry below the block's first position reads as that position,
    /// which is what a cleared entry reads as; the table is cleared only when the numbering would pass
    /// 16 bits. The state a tagged block leaves is not lz4's: anything else clears the table before
    /// using it.
    /// </summary>
    public int CompressFromCleared(byte* src, int srcSize, byte* dst, int dstCapacity, int acceleration)
    {
        Debug.Assert((uint)srcSize < Limit64K, "a block for the 16-bit table");
        acceleration = ClampAcceleration(acceleration);
        int capacity = dstCapacity >= CompressBound(srcSize) ? CompressBound(srcSize) : dstCapacity;
        bool tagged = srcSize < TagBelow;
        if (!tagged || _tableType != TableKind.Tagged || _currentOffset + (uint)srcSize >= 0xFFFF)
        {
            if (_tableType != TableKind.Cleared)
            {
                Array.Clear(_tableArray);
                _tableType = TableKind.Cleared;
            }

            _currentOffset = 0;
        }

        _dictCtx = null;
        _dictionary = null;
        _dictSize = 0;
        if (!tagged)
        {
            return Generic<ByU16, NoDict, NoIssue>(src, dst, srcSize, capacity, acceleration);
        }

        int result = Generic<ByU16, NoDict, TaggedTable>(src, dst, srcSize, capacity, acceleration);
        _tableType = TableKind.Tagged;
        return result;
    }

    /// <summary><c>LZ4_compress_fast_extState_fastReset</c>, the output limited to <paramref name="dstCapacity"/>.</summary>
    public int CompressFastReset(byte* src, int srcSize, byte* dst, int dstCapacity, int acceleration)
    {
        acceleration = ClampAcceleration(acceleration);
        int capacity = dstCapacity >= CompressBound(srcSize) ? CompressBound(srcSize) : dstCapacity;
        if (srcSize < Limit64K)
        {
            // The 16-bit table: lz4's loop, which runs faster here than the one-shot one (0.998x of
            // native against 0.963x on 64 KiB blocks).
            PrepareTable(srcSize, TableKind.ByU16);
            return _currentOffset != 0
                ? Generic<ByU16, NoDict, DictSmall>(src, dst, srcSize, capacity, acceleration)
                : Generic<ByU16, NoDict, NoIssue>(src, dst, srcSize, capacity, acceleration);
        }

        PrepareTable(srcSize, TableKind.ByU32);
        if ((uint)srcSize > MaxInputSize)
        {
            return 0;
        }

        // The 32-bit table, cleared and numbered from zero by an input this large: lz4 compresses the
        // block as a single one, so the one-shot compressor's tuned loop serves, on this table. The state
        // after it is Validated's.
        Debug.Assert(_currentOffset == 0 && _dictSize == 0, "a cleared table");
        _dictSize = (uint)srcSize;
        _currentOffset = (uint)srcSize;
        _tableType = TableKind.ByU32;
        fixed (Lz4FastEncoder.Cold* cold = _cold)
        {
            int result = Lz4FastEncoder.CompressLarge(cold, _hashTable, src, srcSize, dst, capacity, acceleration);
            GC.KeepAlive(this);
            return result;
        }
    }

    /// <summary><c>LZ4_compress_fast_continue</c>.</summary>
    public int CompressContinue(byte* source, int inputSize, byte* dest, int maxOutputSize, int acceleration)
    {
        Debug.Assert(_tableType != TableKind.Tagged, "a stream reset or initialized after CompressFromCleared");
        byte* dictEnd = _dictSize != 0 ? _dictionary + _dictSize : null;

        // A new stream, no history: the table cleared from this size on.
        if (_dictSize == 0 && _dictCtx is null && inputSize >= ClearTableThreshold)
        {
            PrepareTable(inputSize, TableKind.ByU32);
        }

        RenormDictT(inputSize);
        acceleration = ClampAcceleration(acceleration);

        // A dictionary too small for a hash: forgotten, for the faster prefix mode.
        if (_dictSize < 4 && dictEnd != source && inputSize > 0 && _dictCtx is null)
        {
            _dictSize = 0;
            _dictionary = source;
            dictEnd = source;
        }

        // Input over the dictionary: only the dictionary past the input remains.
        {
            byte* sourceEnd = source + inputSize;
            if (sourceEnd > _dictionary && source < dictEnd)
            {
                _dictSize = sourceEnd < dictEnd ? (uint)(dictEnd - sourceEnd) : 0;
                if (_dictSize > Kb64)
                {
                    _dictSize = Kb64;
                }

                if (_dictSize < 4)
                {
                    _dictSize = 0;
                }

                _dictionary = dictEnd - _dictSize;
            }
        }

        if (dictEnd == source)
        {
            return IsDictSmall()
                ? Generic<ByU32, Prefix, DictSmall>(source, dest, inputSize, maxOutputSize, acceleration)
                : PrefixNoIssue(source, dest, inputSize, maxOutputSize, acceleration);
        }

        int result;
        if (_dictCtx is not null)
        {
            if (inputSize >= DictCtxCopyThreshold)
            {
                // A large input: the dictionary's tables copied into this state, one table to look into.
                Lz4FastStream dictCtx = _dictCtx;
                dictCtx._tableArray.CopyTo(_tableArray, 0);
                _currentOffset = dictCtx._currentOffset;
                _tableType = dictCtx._tableType;
                _dictionary = dictCtx._dictionary;
                _dictSize = dictCtx._dictSize;
                _dictCtx = dictCtx._dictCtx;
                result = ExtDictWithResume(source, dest, inputSize, maxOutputSize, acceleration);
            }
            else
            {
                result = Generic<ByU32, DictCtx, NoIssue>(source, dest, inputSize, maxOutputSize, acceleration);
            }
        }
        else
        {
            result = IsDictSmall()
                ? Generic<ByU32, ExtDict, DictSmall>(source, dest, inputSize, maxOutputSize, acceleration)
                : ExtDictWithResume(source, dest, inputSize, maxOutputSize, acceleration);
        }

        _dictionary = source;
        _dictSize = (uint)inputSize;
        return result;
    }

    /// <summary>
    /// <c>LZ4_compress_generic</c>'s external dictionary with no stale entry: once the dictionary is out
    /// of reach, the rest of the input in prefix mode, as lz4 1.11 does it.
    /// </summary>
    private int ExtDictWithResume(byte* source, byte* dest, int inputSize, int maxOutputSize, int acceleration)
    {
        if (inputSize == 0 || (uint)inputSize > MaxInputSize)
        {
            return Generic<ByU32, ExtDict, NoIssue>(source, dest, inputSize, maxOutputSize, acceleration);
        }

        Resume state = default;
        int result = Generic<ByU32, ExtDict, NoIssue>(source, dest, inputSize, maxOutputSize, acceleration, &state, null);
        if (state.Ip == null)
        {
            return result;
        }

        return Generic<ByU32, Prefix, NoIssue>(source, dest, inputSize, maxOutputSize, acceleration, null, &state);
    }

    /// <summary>
    /// <c>LZ4_compress_generic</c> in prefix mode with no <c>dictIssue</c>: every entry within 64 KiB lies
    /// in the history or the block, so the one-shot compressor's tuned loop serves, on this table, the
    /// history as its low limit. The state after it is <see cref="Validated"/>'s.
    /// </summary>
    private int PrefixNoIssue(byte* source, byte* dest, int inputSize, int maxOutputSize, int acceleration)
    {
        if ((uint)inputSize > MaxInputSize)
        {
            return 0;
        }

        if (inputSize == 0)
        {
            if (maxOutputSize <= 0)
            {
                return 0;
            }

            *dest = 0;
            return 1;
        }

        uint startIndex = _currentOffset;
        uint prefix = _dictSize;
        _dictSize += (uint)inputSize;
        _currentOffset += (uint)inputSize;
        _tableType = TableKind.ByU32;
        fixed (Lz4FastEncoder.Cold* cold = _cold)
        {
            int result = Lz4FastEncoder.CompressPrefix(cold, _hashTable, startIndex, prefix, source, inputSize, dest, maxOutputSize, acceleration);
            GC.KeepAlive(this);
            return result;
        }
    }

    private bool IsDictSmall() => _dictSize < Kb64 && _dictSize < _currentOffset;

    private static int ClampAcceleration(int acceleration) =>
        acceleration < 1 ? 1 : acceleration > AccelerationMax ? AccelerationMax : acceleration;

    /// <summary><c>LZ4_renormDictT</c>: the indexes rescaled before they could overflow.</summary>
    private void RenormDictT(int nextSize)
    {
        if (_currentOffset + (uint)nextSize > 0x80000000)
        {
            uint delta = _currentOffset - Kb64;
            byte* dictEnd = _dictionary + _dictSize;
            for (int i = 0; i < HashSizeU32; i++)
            {
                _hashTable[i] = _hashTable[i] < delta ? 0 : _hashTable[i] - delta;
            }

            _currentOffset = Kb64;
            if (_dictSize > Kb64)
            {
                _dictSize = Kb64;
            }

            _dictionary = dictEnd - _dictSize;
        }
    }

    /// <summary><c>LZ4_prepareTable</c>.</summary>
    private void PrepareTable(int inputSize, TableKind tableType)
    {
        if (_tableType != TableKind.Cleared)
        {
            if (_tableType != tableType
                || (tableType == TableKind.ByU16 && _currentOffset + (uint)inputSize >= 0xFFFF)
                || (tableType == TableKind.ByU32 && _currentOffset > (1u << 30))
                || inputSize >= ClearTableThreshold)
            {
                Array.Clear(_tableArray);
                _currentOffset = 0;
                _tableType = TableKind.Cleared;
            }
        }

        // A gap, so that every earlier entry lies more than 64 KiB back; none when starting from zero.
        if (_currentOffset != 0 && tableType == TableKind.ByU32)
        {
            _currentOffset += Kb64;
        }

        _dictCtx = null;
        _dictionary = null;
        _dictSize = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Hash5(ulong sequence) => (uint)(((sequence << 24) * 889523592379UL) >> (64 - HashLog));

    /// <summary>Where a compression in an external dictionary stopped, to go on in prefix mode: <c>LZ4_resume_t</c>.</summary>
    private struct Resume
    {
        public byte* Ip;
        public byte* Op;
        public uint StartIndex;
    }

    private interface ITable
    {
        static abstract bool U16 { get; }

        static abstract uint Hash(byte* p);

        static abstract uint Get(uint* table, uint h);

        static abstract void Put(uint* table, uint h, uint index);
    }

    private struct ByU16 : ITable
    {
        public static bool U16 => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Hash(byte* p) => (Read32(p) * 2654435761u) >> (32 - (HashLog + 1));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Get(uint* table, uint h) => ((ushort*)table)[h];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Put(uint* table, uint h, uint index) => ((ushort*)table)[h] = (ushort)index;
    }

    private struct ByU32 : ITable
    {
        public static bool U16 => false;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Hash(byte* p) => Hash5(Read64(p));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Get(uint* table, uint h) => table[h];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Put(uint* table, uint h, uint index) => table[h] = index;
    }

    private enum Directive
    {
        NoDict,
        Prefix,
        ExtDict,
        DictCtx,
    }

    private interface IDict
    {
        static abstract Directive Kind { get; }
    }

    private struct NoDict : IDict
    {
        public static Directive Kind => Directive.NoDict;
    }

    private struct Prefix : IDict
    {
        public static Directive Kind => Directive.Prefix;
    }

    private struct ExtDict : IDict
    {
        public static Directive Kind => Directive.ExtDict;
    }

    private struct DictCtx : IDict
    {
        public static Directive Kind => Directive.DictCtx;
    }

    private interface IIssue
    {
        /// <summary>lz4's <c>dictSmall</c>: entries below the history's start are refused.</summary>
        static abstract bool Small { get; }

        /// <summary>Not lz4's (<see cref="TableKind.Tagged"/>): entries below the block's start read as its start.</summary>
        static abstract bool Tagged { get; }
    }

    private struct NoIssue : IIssue
    {
        public static bool Small => false;

        public static bool Tagged => false;
    }

    private struct DictSmall : IIssue
    {
        public static bool Small => true;

        public static bool Tagged => false;
    }

    private struct TaggedTable : IIssue
    {
        public static bool Small => false;

        public static bool Tagged => true;
    }

    /// <summary>
    /// <c>LZ4_compress_generic</c> (the size checks and the empty block) then
    /// <c>LZ4_compress_generic_validated</c>, limited output: the bytes written, or 0 when they do not fit.
    /// </summary>
    private int Generic<TTable, TDict, TIssue>(byte* source, byte* dest, int inputSize, int maxOutputSize, int acceleration, Resume* suspend = null, Resume* resume = null)
        where TTable : struct, ITable
        where TDict : struct, IDict
        where TIssue : struct, IIssue
    {
        if ((uint)inputSize > MaxInputSize)
        {
            return 0;
        }

        if (inputSize == 0)
        {
            if (maxOutputSize <= 0)
            {
                return 0;
            }

            *dest = 0;
            return 1;
        }

        int result = Validated<TTable, TDict, TIssue>(source, dest, inputSize, maxOutputSize, acceleration, suspend, resume);
        GC.KeepAlive(this);
        return result;
    }

    private int Validated<TTable, TDict, TIssue>(byte* source, byte* dest, int inputSize, int maxOutputSize, int acceleration, Resume* suspend, Resume* resume)
        where TTable : struct, ITable
        where TDict : struct, IDict
        where TIssue : struct, IIssue
    {
        Directive dictDirective = TDict.Kind;
        uint* hashTable = _hashTable;
        byte* ip = resume != null ? resume->Ip : source;
        uint startIndex = resume != null ? resume->StartIndex : _currentOffset;
        byte* @base = source - startIndex;
        byte* lowLimit;

        Lz4FastStream? dictCtx = _dictCtx;
        byte* dictionary = dictDirective == Directive.DictCtx ? dictCtx!._dictionary : _dictionary;
        uint dictSize = dictDirective == Directive.DictCtx ? dictCtx!._dictSize : _dictSize;
        uint dictDelta = dictDirective == Directive.DictCtx ? startIndex - dictCtx!._currentOffset : 0;
        uint* dictHashTable = dictDirective == Directive.DictCtx ? dictCtx!._hashTable : null;

        bool maybeExtMem = dictDirective is Directive.ExtDict or Directive.DictCtx;
        uint prefixIdxLimit = startIndex - dictSize;
        byte* dictEnd = dictionary != null ? dictionary + dictSize : dictionary;
        byte* anchor = resume != null ? resume->Ip : source;
        byte* iend = source + inputSize;
        byte* mflimitPlusOne;
        byte* matchlimit;
        byte* seqLimit;

        byte* dictBase = dictionary == null ? null
            : dictDirective == Directive.DictCtx ? dictionary + dictSize - dictCtx!._currentOffset
            : dictionary + dictSize - startIndex;

        byte* op = resume != null ? resume->Op : dest;
        byte* olimit = dest + maxOutputSize;
        uint offset = 0;
        uint forwardH;
        byte* match;
        byte* token;

        lowLimit = source - (dictDirective == Directive.Prefix && resume == null ? dictSize : 0);

        if (resume == null)
        {
            if (dictDirective == Directive.DictCtx)
            {
                // Later linked blocks cannot use the dictionary, but this block.
                _dictCtx = null;
                _dictSize = (uint)inputSize;
            }
            else
            {
                _dictSize += (uint)inputSize;
            }

            _currentOffset += (uint)inputSize;
            _tableType = TTable.U16 ? TableKind.ByU16 : TableKind.ByU32;
            if (inputSize < MinLength)
            {
                goto LastLiterals;
            }
        }

        mflimitPlusOne = iend - MatchFindLimit + 1;
        matchlimit = iend - LastLiterals;
        seqLimit = mflimitPlusOne;
        if (suspend != null && inputSize > MaxDistance + MatchFindLimit - 1)
        {
            seqLimit = source + MaxDistance;
        }

        // A resumed compression enters the loop after a match, where its first part stopped.
        bool resuming = resume != null;
        forwardH = 0;
        match = null;
        token = null;
        if (!resuming)
        {
            // First byte.
            TTable.Put(hashTable, TTable.Hash(ip), (uint)(ip - @base));
            ip++;
            forwardH = TTable.Hash(ip);
        }

        while (true)
        {
            if (resuming)
            {
                resuming = false;
                goto ResumeLabel;
            }

            // Find a match.
            {
                byte* forwardIp = ip;
                int step = 1;
                int searchMatchNb = acceleration << SkipTrigger;
                while (true)
                {
                    uint h = forwardH;
                    uint current = (uint)(forwardIp - @base);
                    uint matchIndex = TTable.Get(hashTable, h);
                    if (TIssue.Tagged && matchIndex < startIndex)
                    {
                        // An earlier block's entry: what a cleared one reads as, the block's start.
                        matchIndex = startIndex;
                    }

                    ip = forwardIp;
                    forwardIp += step;
                    step = searchMatchNb++ >> SkipTrigger;
                    if (forwardIp > mflimitPlusOne)
                    {
                        goto LastLiterals;
                    }

                    if (dictDirective == Directive.DictCtx)
                    {
                        if (matchIndex < startIndex)
                        {
                            // Nothing here: the dictionary.
                            matchIndex = dictHashTable[h];
                            match = dictBase + matchIndex;
                            matchIndex += dictDelta;
                            lowLimit = dictionary;
                        }
                        else
                        {
                            match = @base + matchIndex;
                            lowLimit = source;
                        }
                    }
                    else if (dictDirective == Directive.ExtDict)
                    {
                        nint relIdx = (nint)matchIndex - (nint)startIndex;
                        match = (relIdx < 0 ? dictEnd : source) + relIdx;
                    }
                    else
                    {
                        match = @base + matchIndex;
                    }

                    forwardH = TTable.Hash(forwardIp);
                    TTable.Put(hashTable, h, current);

                    if (TIssue.Small && matchIndex < prefixIdxLimit)
                    {
                        continue;
                    }

                    bool farCheck = !TTable.U16;
                    if (dictDirective != Directive.NoDict && farCheck && matchIndex + MaxDistance < current)
                    {
                        continue;
                    }

                    if (Read32(match) == Read32(ip))
                    {
                        if (dictDirective == Directive.NoDict && farCheck && matchIndex + MaxDistance < current)
                        {
                            continue;
                        }

                        if (maybeExtMem)
                        {
                            offset = current - matchIndex;
                        }

                        if (dictDirective == Directive.ExtDict)
                        {
                            lowLimit = matchIndex < startIndex ? dictionary : source;
                        }

                        break;
                    }
                }
            }

            // Catch up.
            if (match > lowLimit && ip[-1] == match[-1])
            {
                do
                {
                    ip--;
                    match--;
                }
                while (ip > anchor && match > lowLimit && ip[-1] == match[-1]);
            }

            // Literals.
            {
                uint litLength = (uint)(ip - anchor);
                token = op++;
                if (op + litLength + (2 + 1 + LastLiterals) + (litLength / 255) > olimit)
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

                Bounds.Within(op, (nint)Math.Max((litLength + 7) & ~7u, 8u), dest, olimit);
                WildCopy8(op, anchor, op + litLength);
                op += litLength;
            }

        NextMatch:
            // Offset.
            Bounds.Within(op, sizeof(ushort), dest, olimit);
            if (maybeExtMem)
            {
                Write16(op, (ushort)offset);
            }
            else
            {
                Write16(op, (ushort)(ip - match));
            }

            op += 2;

            // Match length.
            {
                uint matchCode;
                if (maybeExtMem && lowLimit == dictionary)
                {
                    byte* limit = ip + (dictEnd - match);
                    if (limit > matchlimit)
                    {
                        limit = matchlimit;
                    }

                    matchCode = Count(ip + MinMatch, match + MinMatch, limit);
                    ip += matchCode + MinMatch;
                    if (ip == limit)
                    {
                        uint more = Count(limit, source, matchlimit);
                        matchCode += more;
                        ip += more;
                    }
                }
                else
                {
                    matchCode = Count(ip + MinMatch, match + MinMatch, matchlimit);
                    ip += matchCode + MinMatch;
                }

                if (op + (1 + LastLiterals) + ((matchCode + 240) / 255) > olimit)
                {
                    return 0;
                }

                if (matchCode >= MatchLengthMask)
                {
                    *token += MatchLengthMask;
                    matchCode -= MatchLengthMask;
                    Bounds.Within(op, sizeof(uint), dest, olimit);
                    Write32(op, 0xFFFFFFFF);
                    while (matchCode >= 4 * 255)
                    {
                        op += 4;
                        Bounds.Within(op, sizeof(uint), dest, olimit);
                        Write32(op, 0xFFFFFFFF);
                        matchCode -= 4 * 255;
                    }

                    op += matchCode / 255;
                    Bounds.Within(op, 1, dest, olimit);
                    *op++ = (byte)(matchCode % 255);
                }
                else
                {
                    *token += (byte)matchCode;
                }
            }

            anchor = ip;

            // End of the chunk; or, in an external dictionary, where it gets out of reach.
            if (ip >= seqLimit)
            {
                if (suspend == null || ip >= mflimitPlusOne)
                {
                    break;
                }

                suspend->Ip = ip;
                suspend->Op = op;
                suspend->StartIndex = startIndex;
                return 0;
            }

        ResumeLabel:
            // The table filled, and the next position tested: first the position after the previous
            // occurrence of ip - 1, when it matches eight bytes.
            {
                uint h = TTable.Hash(ip);
                uint current = (uint)(ip - @base);
                uint hPrev = TTable.Hash(ip - 1);
                uint prevIndex = TTable.Get(hashTable, hPrev);
                uint matchIndex;
                TTable.Put(hashTable, hPrev, current - 1);
                if (dictDirective == Directive.DictCtx && prevIndex < startIndex)
                {
                    prevIndex = dictHashTable[hPrev] + dictDelta;
                }

                {
                    bool usedTable = dictDirective == Directive.NoDict && (TIssue.Small || TIssue.Tagged);
                    uint ctxIndex = (usedTable && prevIndex < startIndex ? startIndex : prevIndex) + 1;
                    bool inDict = dictDirective is Directive.ExtDict or Directive.DictCtx && ctxIndex < startIndex;
                    if ((!TIssue.Small || ctxIndex >= prefixIdxLimit)
                        && (TTable.U16 || ctxIndex + MaxDistance >= current)
                        && (!inDict || ctxIndex + 8 <= startIndex)
                        && Read64(inDict ? dictBase + (ctxIndex - dictDelta) : @base + ctxIndex) == Read64(ip))
                    {
                        matchIndex = ctxIndex;
                    }
                    else
                    {
                        matchIndex = TTable.Get(hashTable, h);
                        if (dictDirective == Directive.DictCtx && matchIndex < startIndex)
                        {
                            matchIndex = dictHashTable[h] + dictDelta;
                        }
                        else if (TIssue.Tagged && matchIndex < startIndex)
                        {
                            matchIndex = startIndex;
                        }
                    }
                }

                if (dictDirective == Directive.ExtDict)
                {
                    nint relIdx = (nint)matchIndex - (nint)startIndex;
                    match = (relIdx < 0 ? dictEnd : source) + relIdx;
                }
                else if (dictDirective == Directive.DictCtx && matchIndex < startIndex)
                {
                    match = dictBase + (matchIndex - dictDelta);
                    lowLimit = dictionary;
                }
                else
                {
                    match = @base + matchIndex;
                    if (dictDirective == Directive.DictCtx)
                    {
                        lowLimit = source;
                    }
                }

                TTable.Put(hashTable, h, current);
                if ((!TIssue.Small || matchIndex >= prefixIdxLimit)
                    && (TTable.U16 || matchIndex + MaxDistance >= current)
                    && Read32(match) == Read32(ip))
                {
                    token = op++;
                    *token = 0;
                    if (maybeExtMem)
                    {
                        offset = current - matchIndex;
                    }

                    if (dictDirective == Directive.ExtDict)
                    {
                        lowLimit = matchIndex < startIndex ? dictionary : source;
                    }

                    goto NextMatch;
                }
            }

            // Prepare the next loop.
            forwardH = TTable.Hash(++ip);
        }

    LastLiterals:
        {
            nuint lastRun = (nuint)(iend - anchor);
            if (op + lastRun + 1 + ((lastRun + 255 - RunMask) / 255) > olimit)
            {
                return 0;
            }

            AssertLastLiterals(op, lastRun, dest, olimit);
            op = WriteLastLiterals(op, anchor, lastRun);
        }

        return (int)(op - dest);
    }
}
