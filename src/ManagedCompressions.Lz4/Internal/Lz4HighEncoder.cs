using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using ManagedCompressions.Internal;
using static ManagedCompressions.Lz4.Internal.Lz4Common;

namespace ManagedCompressions.Lz4.Internal;

/// <summary>
/// lz4's high compression, <c>LZ4_compress_HC</c> without a dictionary, levels 2 to 12: the
/// two-table search of level 2, the hash chains of levels 3 to 9, and the optimal parser of levels
/// 10 to 12. It writes the bytes lz4 1.12.0 writes, at every level.
/// </summary>
/// <remarks>
/// lz4 clears its 256 KiB of tables before every block (<c>LZ4_compress_HC_extStateHC</c>). This one
/// keeps them, and numbers each block's positions from 64 KiB past where the last block ended, as lz4
/// itself does when a state is reused without being cleared: every entry an earlier block left lies
/// out of reach of the current block, and every chain link to it is clamped to 64 KiB, which is what a
/// cleared table gives. The tables are cleared only when the numbering nears 1 GiB.
/// </remarks>
internal sealed unsafe partial class Lz4HighEncoder
{
    private const int HashLog = 15;
    private const int HashTableSize = 1 << HashLog;

    /// <summary>
    /// Twice the positions a match reaches: the links are made ahead of the search (<see cref="LinkAhead"/>),
    /// and must not take the place of those it can still follow.
    /// </summary>
    private const int ChainTableSize = 1 << 17;
    private const uint ChainMask = ChainTableSize - 1;
    private const int MidHashLog = HashLog - 1;
    private const int MidHashTableSize = 1 << MidHashLog;

    /// <summary>The longest match whose length still fits in the token.</summary>
    private const int OptimalMatchLength = MatchLengthMask - 1 + MinMatch;

    private const int OptimalNum = 1 << 12;
    private const int TrailingLiterals = 3;
    private const uint ResetAbove = 1u << 30;

    /// <summary>
    /// The shortest run of a byte whose repetitions levels 9 and 10 measure rather than follow the chain
    /// through: <c>LZ4HC_PA_RUN_MIN</c>. Runs of a few bytes are common (the high bytes of small integers),
    /// and their chains cost less than the measures.
    /// </summary>
    private const int LongRun = 24;

    private enum Strategy
    {
        Mid,
        HashChain,
        Optimal,
    }

    private readonly uint[] _hashArray = GC.AllocateArray<uint>(HashTableSize, pinned: true);
    private readonly ushort[] _chainArray = GC.AllocateArray<ushort>(ChainTableSize, pinned: true);
    private readonly OptimalEntry[]? _optArray;
    private readonly uint* _hashTable;
    private readonly ushort* _chainTable;
    private readonly OptimalEntry* _opt;

    private readonly Strategy _strategy;
    private readonly int _nbSearches;
    private readonly int _targetLength;

    /// <summary>The optimal parser's search budget at positions only worth a sequence, when favoring the decompression speed.</summary>
    private readonly int _nbSearchesSeq;

    /// <summary>
    /// The optimal parser favors the decompression speed (<c>LZ4_favorDecompressionSpeed</c>): no
    /// offset under 8, matches of 19 to 36 bytes shortened to 18, fewer sequences on an equal size.
    /// </summary>
    private readonly bool _favorDecSpeed;

    // LZ4HC_CCtx_internal: the prefix, contiguous with the input, from _prefixStart (number
    // _prefixIndex, lz4's dictLimit) to _end; before it, the external dictionary from _dictStart
    // (number _lowLimit) to the prefix's number. Without one, _lowLimit is _prefixIndex.
    private byte* _prefixStart;
    private uint _prefixIndex;
    private byte* _end;
    private byte* _dictStart;
    private uint _lowLimit;
    private uint _nextToUpdate;

    /// <summary>A dictionary's state attached to this one, at its level (<c>LZ4_attach_HC_dictionary</c>); null without.</summary>
    private Lz4HighEncoder? _dictCtx;

    /// <summary>Whether the block being compressed looks into <see cref="_dictCtx"/> (lz4's <c>usingDictCtxHc</c>).</summary>
    private bool _usingDictCtx;

    private int _level;

    /// <summary>The bytes its tables take: 384 KiB, and 64 more for the optimal parser of levels 10 to 12.</summary>
    public long TablesSize =>
        ((long)_hashArray.Length * sizeof(uint)) + ((long)_chainArray.Length * sizeof(ushort)) + ((_optArray?.Length ?? 0L) * sizeof(OptimalEntry));

    /// <summary>
    /// The shortest run of a byte the pattern analysis takes (lz4's <c>patternAnalysis_e</c>):
    /// <see cref="LongRun"/> at levels 9 and 10 (<c>pa_longRuns</c>), and any, from the four bytes a
    /// candidate shares, at levels 11 and 12 (<c>pa_all</c>), whose longer searches need it on short runs.
    /// Levels 3 to 8 have none.
    /// </summary>
    private readonly int _minPatternRun;

    public Lz4HighEncoder(int level, bool favorDecompressionSpeed = false)
    {
        level = Math.Clamp(level, 2, 12);
        _level = level;
        (_strategy, _nbSearches, _targetLength, _nbSearchesSeq) = level switch
        {
            2 => (Strategy.Mid, 2, 16, 0),
            3 => (Strategy.HashChain, 4, 16, 0),
            4 => (Strategy.HashChain, 8, 16, 0),
            5 => (Strategy.HashChain, 16, 16, 0),
            6 => (Strategy.HashChain, 32, 16, 0),
            7 => (Strategy.HashChain, 64, 16, 0),
            8 => (Strategy.HashChain, 128, 16, 0),
            9 => (Strategy.HashChain, 256, 16, 0),
            10 => (Strategy.Optimal, 96, 64, 1),
            11 => (Strategy.Optimal, 512, 128, 2),
            _ => (Strategy.Optimal, 16384, OptimalNum, 64),
        };

        _minPatternRun = level <= 10 ? LongRun : MinMatch;

        // lz4 favors the decompression speed only in its optimal parser.
        _favorDecSpeed = favorDecompressionSpeed && _strategy == Strategy.Optimal;
        _hashTable = (uint*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_hashArray));
        _chainTable = (ushort*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_chainArray));
        if (_strategy == Strategy.Optimal)
        {
            _optArray = GC.AllocateArray<OptimalEntry>(OptimalNum + TrailingLiterals, pinned: true);
            _opt = (OptimalEntry*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_optArray));
        }
    }

    /// <summary>
    /// Compresses <paramref name="length"/> bytes into <paramref name="destination"/>, which holds
    /// <paramref name="capacity"/> bytes; the bytes written, or 0 when they do not fit.
    /// </summary>
    public int Compress(byte* source, int length, byte* destination, int capacity)
    {
        if ((uint)length > MaxInputSize)
        {
            return 0;
        }

        // LZ4_compress_HC_extStateHC_fastReset: the earlier blocks' positions left out of reach.
        ResetFast();
        InitInternal(source);
        _end = source + length;
        return Run<No>(source, length, destination, capacity);
    }

    /// <summary>
    /// <c>LZ4_compress_HC_continue</c>: a block that may reach into the ones before it, kept where they
    /// were (the prefix, when this one follows them) or saved (<see cref="SaveDict"/>), as an external
    /// dictionary. The bytes written, or 0 when they do not fit.
    /// </summary>
    public int CompressContinue(byte* source, int length, byte* destination, int capacity)
    {
        if (_prefixStart == null)
        {
            InitInternal(source);
        }

        // The numbering past 2 GiB with this block: the last 64 KiB loaded again as a dictionary.
        if ((ulong)(_end - _prefixStart) + _prefixIndex + (uint)length > (2UL << 30))
        {
            int dictSize = (int)Math.Min(_end - _prefixStart, 64 * 1024);
            LoadDict(_end - dictSize, dictSize);
        }

        if (source != _end)
        {
            SetExternalDict(source);
        }

        // Input over the external dictionary: only its part past the input remains.
        {
            byte* sourceEnd = source + length;
            byte* dictBegin = _dictStart;
            byte* dictEnd = _dictStart + (_prefixIndex - _lowLimit);
            if (sourceEnd > dictBegin && source < dictEnd)
            {
                if (sourceEnd > dictEnd)
                {
                    sourceEnd = dictEnd;
                }

                _lowLimit += (uint)(sourceEnd - _dictStart);
                _dictStart += sourceEnd - _dictStart;
                if (_prefixIndex - _lowLimit < MinMatch)
                {
                    _lowLimit = _prefixIndex;
                    _dictStart = _prefixStart;
                }
            }
        }

        // LZ4HC_compress_generic_dictCtx: an attached dictionary, while the block is close to it.
        _usingDictCtx = false;
        if (_dictCtx is not null)
        {
            ulong position = (ulong)(_end - _prefixStart) + (_prefixIndex - _lowLimit);
            if (position >= 64 * 1024)
            {
                _dictCtx = null;
            }
            else if (position == 0 && length >= DictCopyMin(_level) && (_dictCtx._strategy == Strategy.Mid) == (_strategy == Strategy.Mid))
            {
                // A large first block: the dictionary's tables copied, the dictionary then external.
                CopyStateFrom(_dictCtx);
                SetExternalDict(source);
            }
            else
            {
                _usingDictCtx = true;
            }
        }

        // LZ4HC_compress_generic_internal.
        if ((uint)length > MaxInputSize || capacity < 1)
        {
            return 0;
        }

        if (length == 0)
        {
            *destination = 0;
            return 1;
        }

        _end += length;
        return _lowLimit < _prefixIndex
            ? Run<Yes>(source, length, destination, capacity)
            : Run<No>(source, length, destination, capacity);
    }

    /// <summary><c>LZ4_attach_HC_dictionary</c>: a dictionary's state, at this level, the next blocks look into.</summary>
    public void AttachDictionary(Lz4HighEncoder? dictionary) => _dictCtx = dictionary;

    /// <summary>From this input size, an attached dictionary's tables are copied rather than looked into: <c>dictCopyMin</c>.</summary>
    private static int DictCopyMin(int level) => level switch
    {
        11 => 2048,
        12 => 1024,
        _ => 4096,
    };

    /// <summary>The <c>memcpy</c> of <c>LZ4HC_CCtx_internal</c>: another state's tables and positions, this one's parameters kept.</summary>
    public void CopyStateFrom(Lz4HighEncoder other)
    {
        Array.Copy(other._hashArray, _hashArray, HashTableSize);
        Array.Copy(other._chainArray, _chainArray, ChainTableSize);
        _prefixStart = other._prefixStart;
        _prefixIndex = other._prefixIndex;
        _end = other._end;
        _dictStart = other._dictStart;
        _lowLimit = other._lowLimit;
        _nextToUpdate = other._nextToUpdate;
        _dictCtx = other._dictCtx;
    }

    /// <summary>
    /// <c>LZ4_saveDictHC</c>: up to <paramref name="dictSize"/> bytes of the prefix, 64 KiB at most,
    /// moved to <paramref name="safeBuffer"/>, which becomes the prefix. The bytes saved.
    /// </summary>
    public int SaveDict(byte* safeBuffer, int dictSize)
    {
        if (_prefixStart == null)
        {
            return 0;
        }

        int prefixSize = (int)(_end - _prefixStart);
        if (dictSize > 64 * 1024)
        {
            dictSize = 64 * 1024;
        }

        if (dictSize < 4)
        {
            dictSize = 0;
        }

        if (dictSize > prefixSize)
        {
            dictSize = prefixSize;
        }

        if (dictSize > 0)
        {
            Buffer.MemoryCopy(_end - dictSize, safeBuffer, dictSize, dictSize);
        }

        uint endIndex = (uint)prefixSize + _prefixIndex;
        _end = safeBuffer + dictSize;
        _prefixStart = safeBuffer;
        _prefixIndex = endIndex - (uint)dictSize;
        _lowLimit = endIndex - (uint)dictSize;
        _dictStart = _prefixStart;
        if (_nextToUpdate < _prefixIndex)
        {
            _nextToUpdate = _prefixIndex;
        }

        return dictSize;
    }

    /// <summary>
    /// <c>LZ4_loadDictHC</c>: the state cleared, then the last 64 KiB of <paramref name="dictionary"/>
    /// as the prefix the next block follows or reaches into. It must stay where it is while it serves.
    /// </summary>
    public int LoadDict(byte* dictionary, int dictSize)
    {
        if (dictSize < 0)
        {
            dictSize = 0;
        }

        if (dictSize > 64 * 1024)
        {
            dictionary += dictSize - (64 * 1024);
            dictSize = 64 * 1024;
        }

        // LZ4_initStreamHC: everything zeroed.
        Array.Clear(_hashArray);
        Array.Clear(_chainArray);
        _prefixStart = null;
        _end = null;
        _dictStart = null;
        _prefixIndex = 0;
        _lowLimit = 0;
        _nextToUpdate = 0;

        _dictCtx = null;
        InitInternal(dictionary);
        _end = dictionary + dictSize;
        if (_strategy == Strategy.Mid)
        {
            MidFillHTable(dictionary, dictSize);
        }
        else if (dictSize >= MinMatch)
        {
            Insert(_end - 3);
        }

        GC.KeepAlive(this);
        return dictSize;
    }

    /// <summary><c>LZ4_resetStreamHC_fast</c>: the positions so far left behind, out of reach of the next stream.</summary>
    public void ResetFast()
    {
        if (_prefixStart != null)
        {
            _prefixIndex += (uint)(_end - _prefixStart);
        }

        _prefixStart = null;
        _end = null;
        _dictCtx = null;
    }

    /// <summary><c>LZ4HC_init_internal</c>: a new prefix at <paramref name="start"/>, numbered 64 KiB past the last position.</summary>
    private void InitInternal(byte* start)
    {
        ulong bufferSize = _prefixStart == null ? 0 : (ulong)(_end - _prefixStart);
        ulong newStartingOffset = bufferSize + _prefixIndex;
        if (newStartingOffset > ResetAbove)
        {
            // LZ4HC_clearTables.
            Array.Clear(_hashArray);
            Array.Fill(_chainArray, (ushort)0xFFFF);
            newStartingOffset = 0;
        }

        newStartingOffset += 64 * 1024;
        if (_strategy != Strategy.Mid)
        {
            // At the chain table's start: small blocks then use the same few cache lines of it.
            newStartingOffset = (newStartingOffset + ChainMask) & ~(ulong)ChainMask;
        }

        _nextToUpdate = (uint)newStartingOffset;
        _prefixStart = start;
        _end = start;
        _dictStart = start;
        _prefixIndex = (uint)newStartingOffset;
        _lowLimit = (uint)newStartingOffset;
    }

    /// <summary>
    /// <c>LZ4HC_setExternalDict</c>: the prefix becomes the external dictionary, its last positions
    /// inserted (but at level 2), and <paramref name="newBlock"/> starts the new prefix.
    /// </summary>
    private void SetExternalDict(byte* newBlock)
    {
        if (_strategy != Strategy.Mid)
        {
            uint endIdx = _prefixIndex + (uint)(_end - _prefixStart);
            if (_end >= _prefixStart + 4)
            {
                Insert(_end - 3);
            }

            // The last positions cannot be inserted: no stale chain left from earlier history.
            for (uint idx = _nextToUpdate; idx < endIdx; idx++)
            {
                _chainTable[idx & ChainMask] = 0;
            }
        }

        _lowLimit = _prefixIndex;
        _dictStart = _prefixStart;
        _prefixIndex += (uint)(_end - _prefixStart);
        _prefixStart = newBlock;
        _end = newBlock;
        _nextToUpdate = _prefixIndex;

        // An external dictionary and an attached one exclude each other.
        _dictCtx = null;
    }

    /// <summary><c>LZ4MID_fillHTable</c>: a dictionary's positions, for level 2.</summary>
    private void MidFillHTable(byte* dictionary, int size)
    {
        uint* hash4Table = _hashTable;
        uint* hash8Table = _hashTable + MidHashTableSize;
        byte* prefixPtr = dictionary;
        uint prefixIdx = _prefixIndex;
        uint target = prefixIdx + (uint)size - 8;
        uint idx = _nextToUpdate;
        if (size <= 8)
        {
            return;
        }

        for (; idx < target; idx += 3)
        {
            hash4Table[MidHash4(prefixPtr + idx - prefixIdx)] = idx;
            hash8Table[MidHash8(prefixPtr + idx + 1 - prefixIdx)] = idx + 1;
        }

        idx = size > (32 * 1024) + 8 ? target - (32 * 1024) : _nextToUpdate;
        for (; idx < target; idx++)
        {
            hash8Table[MidHash8(prefixPtr + idx - prefixIdx)] = idx;
        }

        _nextToUpdate = target;
    }

    /// <summary>The block at the current prefix, compressed by the level's strategy, <typeparamref name="TExt"/> whether an external dictionary precedes it.</summary>
    private int Run<TExt>(byte* source, int length, byte* destination, int capacity)
        where TExt : struct, IFlag
    {
        bool limited = capacity < CompressBound(length);
        int result = (_strategy, limited) switch
        {
            (Strategy.Mid, false) => CompressMid<Unlimited, TExt>(source, length, destination, capacity),
            (Strategy.Mid, true) => CompressMid<Limited, TExt>(source, length, destination, capacity),
            // Pattern analysis from level 9, as lz4 decides it: more than 128 attempts.
            (Strategy.HashChain, false) => _nbSearches > 128
                ? CompressHashChain<Yes, Unlimited, TExt>(source, length, destination, capacity)
                : CompressHashChain<No, Unlimited, TExt>(source, length, destination, capacity),
            (Strategy.HashChain, true) => _nbSearches > 128
                ? CompressHashChain<Yes, Limited, TExt>(source, length, destination, capacity)
                : CompressHashChain<No, Limited, TExt>(source, length, destination, capacity),
            (Strategy.Optimal, false) => _favorDecSpeed
                ? CompressOptimal<Unlimited, Yes, TExt>(source, length, destination, capacity)
                : CompressOptimal<Unlimited, No, TExt>(source, length, destination, capacity),
            _ => _favorDecSpeed
                ? CompressOptimal<Limited, Yes, TExt>(source, length, destination, capacity)
                : CompressOptimal<Limited, No, TExt>(source, length, destination, capacity),
        };

        GC.KeepAlive(this);
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint HashPtr(byte* p) => Hash(Read32(p));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Hash(uint bytes) => (bytes * 2654435761u) >> ((MinMatch * 8) - HashLog);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint MidHash4(byte* p) => (Read32(p) * 2654435761u) >> (32 - MidHashLog);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint MidHash8(byte* p) => (uint)(((Read64(p) << 8) * 58295818150454627UL) >> (64 - MidHashLog));

    /// <summary>The bytes before <paramref name="ip"/> and <paramref name="match"/> they have in common, as a negative number: <c>LZ4HC_countBack</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CountBack(byte* ip, byte* match, byte* iMin, byte* mMin)
    {
        int back = 0;
        int min = (int)Math.Max(iMin - ip, mMin - match);
        while (back - min > 3)
        {
            uint v = Read32(ip + back - 4) ^ Read32(match + back - 4);
            if (v != 0)
            {
                return back - (BitOperations.LeadingZeroCount(v) >> 3);
            }

            back -= 4;
        }

        while (back > min && ip[back - 1] == match[back - 1])
        {
            back--;
        }

        return back;
    }

    /// <summary>The bytes from <paramref name="ip"/> that repeat a pattern of 1, 2 or 4 bytes: <c>LZ4HC_countPattern</c>.</summary>
    private static uint CountPattern(byte* ip, byte* iEnd, uint pattern32)
    {
        byte* iStart = ip;
        ulong pattern = pattern32 + ((ulong)pattern32 << 32);
        while (ip < iEnd - 7)
        {
            ulong diff = Read64(ip) ^ pattern;
            if (diff == 0)
            {
                ip += 8;
                continue;
            }

            ip += BitOperations.TrailingZeroCount(diff) >> 3;
            return (uint)(ip - iStart);
        }

        ulong patternByte = pattern;
        while (ip < iEnd && *ip == (byte)patternByte)
        {
            ip++;
            patternByte >>= 8;
        }

        return (uint)(ip - iStart);
    }

    /// <summary>The bytes before <paramref name="ip"/> that repeat the pattern, back to <paramref name="iLow"/>: <c>LZ4HC_reverseCountPattern</c>.</summary>
    private static uint ReverseCountPattern(byte* ip, byte* iLow, uint pattern)
    {
        byte* iStart = ip;
        while (ip >= iLow + 4)
        {
            if (Read32(ip - 4) != pattern)
            {
                break;
            }

            ip -= 4;
        }

        byte* bytePtr = (byte*)&pattern + 3;
        while (ip > iLow)
        {
            if (ip[-1] != *bytePtr)
            {
                break;
            }

            ip--;
            bytePtr--;
        }

        return (uint)(iStart - ip);
    }

    /// <summary>Whether reading four bytes at <paramref name="matchIndex"/> stays before the dictionary's end: <c>LZ4HC_protectDictEnd</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ProtectDictEnd(uint dictLimit, uint matchIndex) => (dictLimit - 1) - matchIndex >= 3;

    /// <summary>Links every position up to <paramref name="ip"/>, excluded, into the hash chains: <c>LZ4HC_Insert</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Insert(byte* ip)
    {
        uint* hashTable = _hashTable;
        ushort* chainTable = _chainTable;
        byte* bytes = _prefixStart - _prefixIndex;
        uint target = (uint)(ip - _prefixStart) + _prefixIndex;
        uint index = _nextToUpdate;
        if (AdvSimd.Arm64.IsSupported)
        {
            // Four positions whose links are in a row in the table, whose size is a multiple of four.
            for (; index % 4 != 0 && index < target; index++)
            {
                Link(hashTable, chainTable, index, Read32(bytes + index));
            }

            Vector128<uint> indexes = Vector128.Create(index) + Vector128<uint>.Indices;
            Vector128<uint> four = Vector128.Create(4u);
            for (; index + 4 < target; index += 4)
            {
                LinkFour(hashTable, chainTable, index, indexes, Read64(bytes + index));
                indexes += four;
            }
        }

        for (; index + 4 < target; index += 4)
        {
            // Four positions from one load, which reads the last byte of a fifth.
            ulong eight = Read64(bytes + index);
            Link(hashTable, chainTable, index, (uint)eight);
            Link(hashTable, chainTable, index + 1, (uint)(eight >> 8));
            Link(hashTable, chainTable, index + 2, (uint)(eight >> 16));
            Link(hashTable, chainTable, index + 3, (uint)(eight >> 24));
        }

        for (; index < target; index++)
        {
            Link(hashTable, chainTable, index, Read32(bytes + index));
        }

        _nextToUpdate = target;
    }

    /// <summary>
    /// <see cref="Link"/> of four positions from <paramref name="index"/>, a multiple of four, the
    /// <paramref name="indexes"/>, by the <paramref name="eight"/> bytes there: the table one after the other, as
    /// two may have the same hash, then their distances at once, limited by a narrowing that saturates.
    /// </summary>
    /// <remarks>The table is read into integer registers: into the lanes of a vector, between the writes, it took longer than <see cref="Link"/>.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LinkFour(uint* hashTable, ushort* chainTable, uint index, Vector128<uint> indexes, ulong eight)
    {
        nuint first = Replace(hashTable, (nuint)eight, index);
        nuint second = Replace(hashTable, (nuint)(eight >> 8), index + 1);
        nuint third = Replace(hashTable, (nuint)(eight >> 16), index + 2);
        nuint fourth = Replace(hashTable, (nuint)(eight >> 24), index + 3);
        Debug.Assert(MaxDistance == ushort.MaxValue, "the distance the narrowing limits to");
        Vector128<uint> before = Vector128.Create((ulong)(first | (second << 32)), third | (fourth << 32)).AsUInt32();
        AdvSimd.ExtractNarrowingSaturateLower(indexes - before).Store(chainTable + (index & ChainMask));
    }

    /// <summary>The last position with the hash of the first four of <paramref name="bytes"/>, now <paramref name="index"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nuint Replace(uint* hashTable, nuint bytes, uint index)
    {
        nuint hash = Hash((uint)bytes);
        nuint last = hashTable[hash];
        hashTable[hash] = index;
        return last;
    }

    /// <summary>Links a position to the last one with the hash of its four <paramref name="bytes"/>.</summary>
    /// <remarks>
    /// The distance is limited to <see cref="MaxDistance"/>, all ones in 16 bits, without a branch: in a small
    /// block, whether a hash was seen before is a coin toss. In 64 bits, as indexes, and so distances, pass 2^31.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Link(uint* hashTable, ushort* chainTable, uint index, uint bytes)
    {
        uint hash = Hash(bytes);
        uint distance = index - hashTable[hash];
        hashTable[hash] = index;
        chainTable[index & ChainMask] = (ushort)(distance | (uint)((MaxDistance - (long)distance) >> 32));
    }

    private enum RepeatState
    {
        Untested,
        Not,
        Confirmed,
    }

    private interface IFlag
    {
        static abstract bool On { get; }

        /// <summary>For the pattern analysis: inlined into the search loop rather than called.</summary>
        static abstract bool Inline { get; }
    }

    private struct Yes : IFlag
    {
        public static bool On => true;

        public static bool Inline => false;
    }

    /// <summary>The pattern analysis inlined: where the search is a method of its own, with registers to spare.</summary>
    private struct YesInline : IFlag
    {
        public static bool On => true;

        public static bool Inline => true;
    }

    private struct No : IFlag
    {
        public static bool On => false;

        public static bool Inline => false;
    }

    /// <summary>What the analysis of a repeated pattern reads and changes, apart from the search's registers.</summary>
    private struct PatternState
    {
        public RepeatState Repeat;
        public nuint SourcePatternLength;
        public uint MatchIndex;
        public int Longest;
        public int Offset;
    }

    /// <summary>
    /// The longest match at <paramref name="ip"/> longer than <paramref name="longest"/>, which may
    /// start up to <paramref name="iLowLimit"/> before it: <c>LZ4HC_InsertAndGetWiderMatch</c>, without
    /// a dictionary. <typeparamref name="TPattern"/> is its pattern analysis (level 9 and the optimal
    /// parser), <typeparamref name="TSwap"/> its chain swap (the optimal parser),
    /// <typeparamref name="TFavor"/> whether it favors the decompression speed, skipping offsets under 8
    /// (the optimal parser, on request): levels 3 to 8 take none, and a loop of a few instructions a
    /// candidate.
    /// </summary>
    /// <remarks>
    /// Nothing is called from the loop but the analysis of a repeated pattern, which is rare: a call
    /// would keep the loop's values in the few registers a call preserves, and the rest in memory.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Match InsertAndGetWiderMatch<TPattern, TSwap, TFavor, TExt>(byte* ip, byte* iLowLimit, byte* iHighLimit, int longest, int maxNbAttempts)
        where TPattern : struct, IFlag
        where TSwap : struct, IFlag
        where TFavor : struct, IFlag
        where TExt : struct, IFlag
    {
        ushort* chainTable = _chainTable;
        byte* prefixPtr = _prefixStart;
        uint prefixIdx = _prefixIndex;
        byte* @base = prefixPtr - prefixIdx;
        uint ipIndex = (uint)(ip - prefixPtr) + prefixIdx;
        bool withinStartDistance = (TExt.On ? _lowLimit : prefixIdx) + (MaxDistance + 1) > ipIndex;
        uint lowestMatchIndex = withinStartDistance ? (TExt.On ? _lowLimit : prefixIdx) : ipIndex - MaxDistance;
        int lookBackLength = (int)(ip - iLowLimit);
        int nbAttempts = maxNbAttempts;
        uint matchChainPos = 0;
        uint pattern = Read32(ip);
        int offset = 0;
        int sBack = 0;
        PatternState state = default;

        if (ipIndex >= _nextToUpdate)
        {
            LinkAhead(ipIndex);
        }

        // The last position of the same hash. Past the farthest a match reaches, the link says the farthest:
        // a position there has not the same four bytes, or it would have the same hash.
        uint matchIndex = ipIndex - chainTable[ipIndex & ChainMask];

        // The two bytes a candidate must share at the end of the longest match so far, read once a
        // longest match rather than once a candidate.
        ushort probe = Read16(iLowLimit + longest - 1);
        nint probeDelta = longest - 1 - lookBackLength;

        // No match is longer than the span from iLowLimit to iHighLimit: once the longest reaches it,
        // no candidate replaces it, and lz4 1.11 stops there.
        int maxLength = (int)(iHighLimit - iLowLimit);
        while (matchIndex >= lowestMatchIndex && nbAttempts > 0 && longest < maxLength)
        {
            int matchLength = 0;
            nbAttempts--;
            if (TFavor.On && ipIndex - matchIndex < 8)
            {
                // Favoring the decompression speed: no offset under 8.
            }
            else if (!TExt.On || matchIndex >= prefixIdx)
            {
                byte* matchPtr = @base + matchIndex;
                AssertCandidate(matchPtr, prefixPtr, ip, iHighLimit + LastLiterals);
                Bounds.Within(matchPtr + probeDelta, sizeof(ushort), prefixPtr, iHighLimit + LastLiterals);
                if (Read16(matchPtr + probeDelta) == probe && Read32(matchPtr) == pattern)
                {
                    int back = lookBackLength != 0 ? CountBack(ip, matchPtr, iLowLimit, prefixPtr) : 0;
                    matchLength = MinMatch + (int)CountInline(ip + MinMatch, matchPtr + MinMatch, iHighLimit);
                    matchLength -= back;
                    if (matchLength > longest)
                    {
                        longest = matchLength;
                        offset = (int)(ipIndex - matchIndex);
                        sBack = back;
                        probe = Read16(iLowLimit + longest - 1);
                        probeDelta = longest - 1 - lookBackLength;
                    }
                }
            }
            else
            {
                Match candidate = ExternalCandidate(ip, iLowLimit, iHighLimit, matchIndex, pattern, lookBackLength);
                matchLength = candidate.Length;
                if (matchLength > longest)
                {
                    longest = matchLength;
                    offset = (int)(ipIndex - matchIndex);
                    sBack = candidate.Back;
                    probe = Read16(iLowLimit + longest - 1);
                    probeDelta = longest - 1 - lookBackLength;
                }
            }

            if (TSwap.On && matchLength == longest && matchIndex + (uint)longest <= ipIndex)
            {
                // A better match: follow the chain of whichever of its positions reaches furthest back.
                const int KTrigger = 4;
                uint distanceToNextMatch = 1;
                int end = longest - MinMatch + 1;
                int step = 1;
                int accel = 1 << KTrigger;
                for (int pos = 0; pos < end; pos += step)
                {
                    uint candidateDist = chainTable[(matchIndex + (uint)pos) & ChainMask];
                    step = accel++ >> KTrigger;
                    if (candidateDist > distanceToNextMatch)
                    {
                        distanceToNextMatch = candidateDist;
                        matchChainPos = (uint)pos;
                        accel = 1 << KTrigger;
                    }
                }

                if (distanceToNextMatch > 1)
                {
                    if (distanceToNextMatch > matchIndex)
                    {
                        break;
                    }

                    matchIndex -= distanceToNextMatch;
                    continue;
                }
            }

            if (TPattern.On && chainTable[matchIndex & ChainMask] == 1 && (!TSwap.On || matchChainPos == 0))
            {
                state.MatchIndex = matchIndex;
                state.Longest = longest;
                state.Offset = offset;
                int action = TExt.On
                    ? AnalyzePatternExternal(ref state, ip, iHighLimit, prefixPtr, prefixIdx, _dictStart, _lowLimit, lowestMatchIndex, lookBackLength, ipIndex, pattern, _minPatternRun, chainTable)
                    : TPattern.Inline
                    ? AnalyzePatternInline(ref state, ip, iHighLimit, prefixPtr, prefixIdx, lowestMatchIndex, lookBackLength, ipIndex, pattern, _minPatternRun, chainTable)
                    : AnalyzePattern(ref state, ip, iHighLimit, prefixPtr, prefixIdx, lowestMatchIndex, lookBackLength, ipIndex, pattern, _minPatternRun, chainTable);
                if (action != 0)
                {
                    matchIndex = state.MatchIndex;
                    if (state.Longest != longest)
                    {
                        longest = state.Longest;
                        offset = state.Offset;
                        probe = Read16(iLowLimit + longest - 1);
                        probeDelta = longest - 1 - lookBackLength;
                    }

                    if (action == 2)
                    {
                        break;
                    }

                    continue;
                }
            }

            // Follow the current chain.
            matchIndex -= chainTable[(matchIndex + (TSwap.On ? matchChainPos : 0)) & ChainMask];
        }

        // Field by field: in FindLongestMatch, the inlining budget spent on this method left Match's
        // constructor a call.
        Match result;
        result.Length = longest;
        result.Offset = offset;
        result.Back = sBack;
        if (_usingDictCtx && nbAttempts > 0 && longest < maxLength && withinStartDistance)
        {
            return SearchAttachedDictionary(ip, iLowLimit, iHighLimit, ipIndex, lowestMatchIndex, pattern, lookBackLength, maxLength, nbAttempts, result);
        }

        return result;
    }

    /// <summary>
    /// A candidate in the external dictionary, for <see cref="InsertAndGetWiderMatch"/>: its match may
    /// run on from the dictionary's end into the prefix, and back no further than the dictionary's
    /// start. Its length, back to <paramref name="iLowLimit"/> at most and less its start's distance
    /// before <paramref name="ip"/> (<see cref="Match.Back"/>), or 0.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private Match ExternalCandidate(byte* ip, byte* iLowLimit, byte* iHighLimit, uint matchIndex, uint pattern, int lookBackLength)
    {
        byte* dictStart = _dictStart;
        uint prefixIdx = _prefixIndex;
        byte* matchPtr = dictStart + (matchIndex - _lowLimit);
        Bounds.Within(matchPtr, matchIndex <= prefixIdx - MinMatch ? MinMatch : 0, dictStart, dictStart + (prefixIdx - _lowLimit));
        if (matchIndex > prefixIdx - MinMatch || Read32(matchPtr) != pattern)
        {
            return default;
        }

        byte* vLimit = ip + (prefixIdx - matchIndex);
        if (vLimit > iHighLimit)
        {
            vLimit = iHighLimit;
        }

        int matchLength = (int)Count(ip + MinMatch, matchPtr + MinMatch, vLimit) + MinMatch;
        if (ip + matchLength == vLimit && vLimit < iHighLimit)
        {
            matchLength += (int)Count(ip + matchLength, _prefixStart, iHighLimit);
        }

        int back = lookBackLength != 0 ? CountBack(ip, matchPtr, iLowLimit, dictStart) : 0;
        return new Match(matchLength - back, 0, back);
    }

    /// <summary>
    /// The rest of <see cref="InsertAndGetWiderMatch"/>'s attempts in the attached dictionary, its
    /// positions numbered right before the prefix: the longest match, <paramref name="best"/> so far.
    /// Out of line, as the search runs once a position and this only for the first block after a
    /// dictionary: inlined, it kept the JIT from inlining the search into the compressors' loops.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private Match SearchAttachedDictionary(byte* ip, byte* iLowLimit, byte* iHighLimit, uint ipIndex, uint lowestMatchIndex, uint pattern, int lookBackLength, int maxLength, int nbAttempts, Match best)
    {
        Lz4HighEncoder dictCtx = _dictCtx!;
        int longest = best.Length;
        int offset = best.Offset;
        int sBack = best.Back;
        uint dictEndOffset = (uint)(dictCtx._end - dictCtx._prefixStart) + dictCtx._prefixIndex;
        uint dictMatchIndex = dictCtx._hashTable[HashPtr(ip)];
        byte* dictBase = dictCtx._prefixStart - dictCtx._prefixIndex;
        uint matchIndex = dictMatchIndex + lowestMatchIndex - dictEndOffset;
        while (ipIndex - matchIndex <= MaxDistance && longest < maxLength && nbAttempts-- > 0)
        {
            byte* matchPtr = dictBase + dictMatchIndex;
            if (Read32(matchPtr) == pattern)
            {
                byte* vLimit = ip + (dictEndOffset - dictMatchIndex);
                if (vLimit > iHighLimit)
                {
                    vLimit = iHighLimit;
                }

                int mlt = (int)Count(ip + MinMatch, matchPtr + MinMatch, vLimit) + MinMatch;
                int back = lookBackLength != 0 ? CountBack(ip, matchPtr, iLowLimit, dictCtx._prefixStart) : 0;
                mlt -= back;
                if (mlt > longest)
                {
                    longest = mlt;
                    offset = (int)(ipIndex - matchIndex);
                    sBack = back;
                }
            }

            uint nextOffset = dictCtx._chainTable[dictMatchIndex & ChainMask];
            dictMatchIndex -= nextOffset;
            matchIndex -= nextOffset;
        }

        GC.KeepAlive(dictCtx);
        return new Match(longest, offset, sBack);
    }

    /// <summary>
    /// <see cref="AnalyzePatternInline"/> with an external dictionary before the prefix, as lz4 1.11
    /// measures a pattern across their boundary (<c>LZ4HC_patternSegment</c>): a candidate in the
    /// dictionary runs on into the prefix, one at the prefix's start back into the dictionary.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int AnalyzePatternExternal(ref PatternState state, byte* ip, byte* iHighLimit, byte* prefixPtr, uint prefixIdx, byte* dictStart, uint dictIdx, uint lowestMatchIndex, int lookBackLength, uint ipIndex, uint pattern, int minRun, ushort* chainTable)
    {
        uint matchIndex = state.MatchIndex;
        uint matchCandidateIdx = matchIndex - 1;
        if (state.Repeat == RepeatState.Untested)
        {
            if (((pattern & 0xFFFF) == (pattern >> 16)) & ((pattern & 0xFF) == (pattern >> 24)))
            {
                state.SourcePatternLength = CountPattern(ip + sizeof(uint), iHighLimit, pattern) + sizeof(uint);
                state.Repeat = state.SourcePatternLength < (nuint)minRun ? RepeatState.Not : RepeatState.Confirmed;
            }
            else
            {
                state.Repeat = RepeatState.Not;
            }
        }

        if (state.Repeat != RepeatState.Confirmed || matchCandidateIdx < lowestMatchIndex || !ProtectDictEnd(prefixIdx, matchCandidateIdx))
        {
            return 0;
        }

        // LZ4HC_patternSegment.
        byte* dictEnd = dictStart + (prefixIdx - dictIdx);
        bool extDict = matchCandidateIdx < prefixIdx;
        byte* matchPtr = extDict ? dictStart + (matchCandidateIdx - dictIdx) : prefixPtr + (matchCandidateIdx - prefixIdx);
        if (Read32(matchPtr) != pattern)
        {
            return 0;
        }

        nuint forwardPatternLength;
        {
            byte* iLimit = extDict ? dictEnd : iHighLimit;
            forwardPatternLength = CountPattern(matchPtr + sizeof(uint), iLimit, pattern) + sizeof(uint);
            if (extDict && matchPtr + forwardPatternLength == iLimit)
            {
                uint rotated = RotatePattern(forwardPatternLength, pattern);
                forwardPatternLength += CountPattern(prefixPtr, iHighLimit, rotated);
            }
        }

        nuint backLength = ReverseCountPattern(matchPtr, extDict ? dictStart : prefixPtr, pattern);
        if (!extDict && matchPtr - backLength == prefixPtr && dictIdx < prefixIdx)
        {
            uint rotated = RotatePattern((nuint)(-(nint)backLength), pattern);
            backLength += ReverseCountPattern(dictEnd, dictStart, rotated);
        }

        backLength = matchCandidateIdx - Math.Max(matchCandidateIdx - (uint)backLength, lowestMatchIndex);

        nuint srcPatternLength = state.SourcePatternLength;
        nuint currentSegmentLength = backLength + forwardPatternLength;
        bool fullPatternFits = currentSegmentLength >= srcPatternLength && forwardPatternLength <= srcPatternLength;
        uint newMatchIndex = fullPatternFits
            ? matchCandidateIdx + (uint)forwardPatternLength - (uint)srcPatternLength
            : matchCandidateIdx - (uint)backLength;
        if (!ProtectDictEnd(prefixIdx, newMatchIndex))
        {
            state.MatchIndex = prefixIdx;
            return 1;
        }

        state.MatchIndex = newMatchIndex;
        if (!fullPatternFits && lookBackLength == 0)
        {
            nuint maxML = Math.Min(currentSegmentLength, srcPatternLength);
            if ((nuint)state.Longest < maxML)
            {
                if ((nuint)(ip - prefixPtr) + prefixIdx - newMatchIndex > MaxDistance)
                {
                    return 2;
                }

                state.Longest = (int)maxML;
                state.Offset = (int)(ipIndex - newMatchIndex);
            }

            uint distToNextPattern = chainTable[newMatchIndex & ChainMask];
            if (distToNextPattern > newMatchIndex)
            {
                return 2;
            }

            state.MatchIndex = newMatchIndex - distToNextPattern;
        }

        return 1;
    }

    /// <summary>A repeated pattern of 4 bytes, rotated as it reads <paramref name="rotate"/> bytes further: <c>LZ4HC_rotatePattern</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint RotatePattern(nuint rotate, uint pattern)
    {
        int bitsToRotate = (int)(rotate & (sizeof(uint) - 1)) << 3;
        return bitsToRotate == 0 ? pattern : BitOperations.RotateLeft(pattern, bitsToRotate);
    }

    /// <summary>
    /// The candidate is one position past another of the same hash: maybe a repeated pattern, which
    /// the chain would walk a position at a time. 0 when it is not one, or shorter at
    /// <paramref name="ip"/> than <paramref name="minRun"/>, and the chain is followed; 1 when the search
    /// continues at <see cref="PatternState.MatchIndex"/>; 2 when it stops.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int AnalyzePattern(ref PatternState state, byte* ip, byte* iHighLimit, byte* prefixPtr, uint prefixIdx, uint lowestMatchIndex, int lookBackLength, uint ipIndex, uint pattern, int minRun, ushort* chainTable) =>
        AnalyzePatternInline(ref state, ip, iHighLimit, prefixPtr, prefixIdx, lowestMatchIndex, lookBackLength, ipIndex, pattern, minRun, chainTable);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AnalyzePatternInline(ref PatternState state, byte* ip, byte* iHighLimit, byte* prefixPtr, uint prefixIdx, uint lowestMatchIndex, int lookBackLength, uint ipIndex, uint pattern, int minRun, ushort* chainTable)
    {
        uint matchIndex = state.MatchIndex;
        uint matchCandidateIdx = matchIndex - 1;
        if (state.Repeat == RepeatState.Untested)
        {
            if (((pattern & 0xFFFF) == (pattern >> 16)) & ((pattern & 0xFF) == (pattern >> 24)))
            {
                state.SourcePatternLength = CountPattern(ip + sizeof(uint), iHighLimit, pattern) + sizeof(uint);
                state.Repeat = state.SourcePatternLength < (nuint)minRun ? RepeatState.Not : RepeatState.Confirmed;
            }
            else
            {
                state.Repeat = RepeatState.Not;
            }
        }

        if (state.Repeat != RepeatState.Confirmed || matchCandidateIdx < lowestMatchIndex || !ProtectDictEnd(prefixIdx, matchCandidateIdx))
        {
            return 0;
        }

        byte* matchPtr = prefixPtr + (matchCandidateIdx - prefixIdx);
        AssertCandidate(matchPtr, prefixPtr, ip, iHighLimit + LastLiterals);
        if (Read32(matchPtr) != pattern)
        {
            return 0;
        }

        nuint srcPatternLength = state.SourcePatternLength;
        nuint forwardPatternLength = CountPattern(matchPtr + sizeof(uint), iHighLimit, pattern) + sizeof(uint);
        nuint backLength = ReverseCountPattern(matchPtr, prefixPtr, pattern);

        // No further back than the lowest index.
        backLength = matchCandidateIdx - Math.Max(matchCandidateIdx - (uint)backLength, lowestMatchIndex);
        nuint currentSegmentLength = backLength + forwardPatternLength;
        if (currentSegmentLength >= srcPatternLength && forwardPatternLength <= srcPatternLength)
        {
            // The best position: the whole pattern, maybe followed by more.
            uint newMatchIndex = matchCandidateIdx + (uint)forwardPatternLength - (uint)srcPatternLength;
            state.MatchIndex = ProtectDictEnd(prefixIdx, newMatchIndex) ? newMatchIndex : prefixIdx;
            return 1;
        }

        // The farthest position in the current segment.
        uint farthest = matchCandidateIdx - (uint)backLength;
        if (!ProtectDictEnd(prefixIdx, farthest))
        {
            state.MatchIndex = prefixIdx;
            return 1;
        }

        state.MatchIndex = farthest;
        if (lookBackLength == 0)
        {
            nuint maxML = Math.Min(currentSegmentLength, srcPatternLength);
            if ((nuint)state.Longest < maxML)
            {
                if ((nuint)(ip - prefixPtr) + prefixIdx - farthest > MaxDistance)
                {
                    return 2;
                }

                state.Longest = (int)maxML;
                state.Offset = (int)(ipIndex - farthest);
            }

            uint distToNextPattern = chainTable[farthest & ChainMask];
            if (distToNextPattern > farthest)
            {
                return 2;
            }

            state.MatchIndex = farthest - distToNextPattern;
        }

        return 1;
    }

    /// <summary><see cref="Lz4Common.Count"/>, inlined whole: no call out of the search loop.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint CountInline(byte* pIn, byte* pMatch, byte* pInLimit)
    {
        byte* pStart = pIn;
        while (pIn < pInLimit - 7)
        {
            ulong diff = Read64(pMatch) ^ Read64(pIn);
            if (diff != 0)
            {
                return (uint)(pIn - pStart) + ((uint)BitOperations.TrailingZeroCount(diff) >> 3);
            }

            pIn += 8;
            pMatch += 8;
        }

        if (pIn < pInLimit - 3 && Read32(pMatch) == Read32(pIn))
        {
            pIn += 4;
            pMatch += 4;
        }

        if (pIn < pInLimit - 1 && Read16(pMatch) == Read16(pIn))
        {
            pIn += 2;
            pMatch += 2;
        }

        if (pIn < pInLimit && *pMatch == *pIn)
        {
            pIn++;
        }

        return (uint)(pIn - pStart);
    }

    /// <summary>
    /// A sequence: the literals since <paramref name="anchor"/>, then a match at <paramref name="ip"/>;
    /// false when it does not fit before <paramref name="oend"/>: <c>LZ4HC_encodeSequence</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool EncodeSequence<TLimit>(ref byte* ip, ref byte* op, ref byte* anchor, int matchLength, int offset, byte* oend)
        where TLimit : struct, ILimit
    {
        byte* token = op++;
        nuint length = (nuint)(ip - anchor);
        if (TLimit.Enabled && op + (length / 255) + length + (2 + 1 + LastLiterals) > oend)
        {
            return false;
        }

        if (length >= RunMask)
        {
            nuint len = length - RunMask;
            *token = RunMask << 4;
            for (; len >= 255; len -= 255)
            {
                *op++ = 255;
            }

            *op++ = (byte)len;
        }
        else
        {
            *token = (byte)(length << 4);
        }

        // SAFETY: the room was checked above, or the destination holds the bound, which lz4 proves holds
        // a wide copy's excess: as for every write below.
        Bounds.Before(op, (nint)Math.Max((length + 7) & ~(nuint)7, 8), oend);
        WildCopy8(op, anchor, op + length);
        op += length;

        Bounds.Before(op, sizeof(ushort), oend);
        Write16(op, (ushort)offset);
        op += 2;

        length = (nuint)matchLength - MinMatch;
        if (TLimit.Enabled && op + (length / 255) + (1 + LastLiterals) > oend)
        {
            return false;
        }

        Bounds.Before(op, length >= MatchLengthMask ? (nint)((length - MatchLengthMask) / 255) + 1 : 0, oend);
        if (length >= MatchLengthMask)
        {
            *token += MatchLengthMask;
            length -= MatchLengthMask;
            for (; length >= 510; length -= 510)
            {
                *op++ = 255;
                *op++ = 255;
            }

            if (length >= 255)
            {
                length -= 255;
                *op++ = 255;
            }

            *op++ = (byte)length;
        }
        else
        {
            *token += (byte)length;
        }

        ip += matchLength;
        anchor = ip;
        return true;
    }

    /// <summary>The last literals, or 0 when they do not fit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EncodeLastLiterals<TLimit>(byte* op, byte* oend, byte* anchor, byte* iend, byte* dest)
        where TLimit : struct, ILimit
    {
        nuint lastRunSize = (nuint)(iend - anchor);
        nuint llAdd = (lastRunSize + 255 - RunMask) / 255;
        nuint totalSize = 1 + llAdd + lastRunSize;
        if (TLimit.Enabled && op + totalSize > oend)
        {
            return 0;
        }

        AssertLastLiterals(op, lastRunSize, dest, oend);
        op = WriteLastLiterals(op, anchor, lastRunSize);
        return (int)(op - dest);
    }

    /// <summary>
    /// The length of the match between <paramref name="ip"/> and the candidate at <paramref name="pos"/>,
    /// or 0 when the candidate is out of reach, before the block or more than 64 KiB away:
    /// <c>LZ4MID_countMatch</c>. A candidate in the external dictionary matches up to its end, no further.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint MidCountMatch<TExt>(byte* ip, uint ipIndex, uint pos, byte* matchlimit, byte* prefixPtr, uint prefixIdx, byte* iend, byte* dictStart, uint dictIdx)
        where TExt : struct, IFlag
    {
        if (ipIndex - pos > MaxDistance)
        {
            return 0;
        }

        if (pos >= prefixIdx)
        {
            byte* matchPtr = prefixPtr + (pos - prefixIdx);
            AssertCandidate(matchPtr, prefixPtr, ip, iend);
            return Count(ip, matchPtr, matchlimit);
        }

        if (TExt.On && pos >= dictIdx)
        {
            byte* matchPtr = dictStart + (pos - dictIdx);
            nuint safeLength = Math.Min(prefixIdx - pos, (nuint)(matchlimit - ip));
            Bounds.Within(matchPtr, (nint)safeLength, dictStart, dictStart + (prefixIdx - dictIdx));
            return Count(ip, matchPtr, ip + safeLength);
        }

        return 0;
    }

    /// <summary>
    /// Level 2's look into an attached dictionary: its long match, then its short one, when the
    /// dictionary is at level 2 too (<c>LZ4MID_searchExtDict</c>), or two links of its hash chains
    /// otherwise (<c>LZ4MID_searchHCDict</c>).
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Match MidSearchIntoDict(byte* ip, uint ipIndex, byte* iHighLimit, Lz4HighEncoder dictCtx, uint gDictEndIndex)
    {
        uint lDictEndIndex = (uint)(dictCtx._end - dictCtx._prefixStart) + dictCtx._prefixIndex;
        byte* dictBase = dictCtx._prefixStart - dictCtx._prefixIndex;
        if (dictCtx._strategy != Strategy.Mid)
        {
            // LZ4HC_searchExtDict, two attempts, from MINMATCH - 1.
            int currentBestML = MinMatch - 1;
            int offset = 0;
            uint lDictMatchIndex = dictCtx._hashTable[HashPtr(ip)];
            uint matchIndex = lDictMatchIndex + gDictEndIndex - lDictEndIndex;
            int nbAttempts = 2;
            while (ipIndex - matchIndex <= MaxDistance && nbAttempts-- > 0)
            {
                byte* matchPtr = dictBase + lDictMatchIndex;
                if (Read32(matchPtr) == Read32(ip))
                {
                    byte* vLimit = ip + (lDictEndIndex - lDictMatchIndex);
                    if (vLimit > iHighLimit)
                    {
                        vLimit = iHighLimit;
                    }

                    int mlt = (int)Count(ip + MinMatch, matchPtr + MinMatch, vLimit) + MinMatch;
                    if (mlt > currentBestML)
                    {
                        currentBestML = mlt;
                        offset = (int)(ipIndex - matchIndex);
                    }
                }

                uint nextOffset = dictCtx._chainTable[lDictMatchIndex & ChainMask];
                lDictMatchIndex -= nextOffset;
                matchIndex -= nextOffset;
            }

            return new Match(currentBestML, offset, 0);
        }

        uint* hash4Table = dictCtx._hashTable;
        uint* hash8Table = hash4Table + MidHashTableSize;
        {
            uint l8 = hash8Table[MidHash8(ip)];
            uint m8Index = l8 + gDictEndIndex - lDictEndIndex;
            if (ipIndex - m8Index <= MaxDistance)
            {
                byte* matchPtr = dictBase + l8;
                nuint safeLen = Math.Min(lDictEndIndex - l8, (nuint)(iHighLimit - ip));
                int mlt = (int)Count(ip, matchPtr, ip + safeLen);
                if (mlt >= MinMatch)
                {
                    return new Match(mlt, (int)(ipIndex - m8Index), 0);
                }
            }
        }

        {
            uint l4 = hash4Table[MidHash4(ip)];
            uint m4Index = l4 + gDictEndIndex - lDictEndIndex;
            if (ipIndex - m4Index <= MaxDistance)
            {
                byte* matchPtr = dictBase + l4;
                nuint safeLen = Math.Min(lDictEndIndex - l4, (nuint)(iHighLimit - ip));
                int mlt = (int)Count(ip, matchPtr, ip + safeLen);
                if (mlt >= MinMatch)
                {
                    return new Match(mlt, (int)(ipIndex - m4Index), 0);
                }
            }
        }

        return default;
    }

    /// <summary>Level 2: a table of 8-byte hashes, then one of 4-byte hashes, no chain: <c>LZ4MID_compress</c>.</summary>
    private int CompressMid<TLimit, TExt>(byte* src, int srcSize, byte* dst, int maxOutputSize)
        where TLimit : struct, ILimit
        where TExt : struct, IFlag
    {
        if (!TExt.On && !_usingDictCtx)
        {
            // SAFETY: the tables hold positions of the prefix, which are read, or ones before it, which are not.
            return CompressMidAlone<TLimit>(_hashTable, _prefixStart - _prefixIndex, _prefixIndex, src, srcSize, dst, maxOutputSize);
        }

        uint* hash4Table = _hashTable;
        uint* hash8Table = _hashTable + MidHashTableSize;
        byte* ip = src;
        byte* anchor = ip;
        byte* iend = ip + srcSize;
        byte* mflimit = iend - MatchFindLimit;
        byte* matchlimit = iend - LastLiterals;
        byte* ilimit = iend - 8;
        byte* op = dst;
        byte* oend = op + maxOutputSize;
        byte* prefixPtr = _prefixStart;
        uint prefixIdx = _prefixIndex;
        uint ilimitIdx = (uint)(ilimit - prefixPtr) + prefixIdx;
        byte* dictStart = _dictStart;
        uint dictIdx = _lowLimit;

        if (srcSize < MinLength)
        {
            goto LastLiteralsLabel;
        }

        while (ip <= mflimit)
        {
            uint ipIndex = (uint)(ip - prefixPtr) + prefixIdx;
            uint matchLength;
            uint matchDistance;

            // A long match first.
            {
                uint h8 = MidHash8(ip);
                uint pos8 = hash8Table[h8];
                hash8Table[h8] = ipIndex;
                matchLength = MidCountMatch<TExt>(ip, ipIndex, pos8, matchlimit, prefixPtr, prefixIdx, iend, dictStart, dictIdx);
                matchDistance = ipIndex - pos8;
            }

            // Then a short one.
            if (matchLength < MinMatch)
            {
                uint h4 = MidHash4(ip);
                uint pos4 = hash4Table[h4];
                hash4Table[h4] = ipIndex;
                matchLength = MidCountMatch<TExt>(ip, ipIndex, pos4, matchlimit, prefixPtr, prefixIdx, iend, dictStart, dictIdx);
                matchDistance = ipIndex - pos4;
            }

            if (matchLength >= MinMatch)
            {
                // A short match: one look at ip + 1 for a longer one, other than ip itself.
                if (matchLength < 8 && ip < mflimit)
                {
                    uint h8 = MidHash8(ip + 1);
                    uint pos8 = hash8Table[h8];
                    uint ml2 = MidCountMatch<TExt>(ip + 1, ipIndex + 1, pos8, matchlimit, prefixPtr, prefixIdx, iend, dictStart, dictIdx);
                    if (ml2 > matchLength && pos8 != ipIndex)
                    {
                        hash8Table[h8] = ipIndex + 1;
                        ip++;
                        matchLength = ml2;
                        matchDistance = ipIndex + 1 - pos8;
                    }
                }

                goto EncodeSequenceLabel;
            }

            // Nothing in the prefix nor the external dictionary: the attached dictionary.
            if (_usingDictCtx && ipIndex - _lowLimit < MaxDistance - 8)
            {
                Match dMatch = MidSearchIntoDict(ip, ipIndex, matchlimit, _dictCtx!, _lowLimit);
                matchLength = (uint)dMatch.Length;
                matchDistance = (uint)dMatch.Offset;
                if (matchLength >= MinMatch)
                {
                    goto EncodeSequenceLabel;
                }
            }

            // No match: faster over incompressible data.
            ip += 1 + ((ip - anchor) >> 9);
            continue;

        EncodeSequenceLabel:
            // Catch back.
            while ((ip > anchor) & ((uint)(ip - prefixPtr) > matchDistance) && ip[-1] == ip[-(int)matchDistance - 1])
            {
                ip--;
                matchLength++;
            }

            // The table filled with the beginning of the match, wherever ip has moved since ipIndex.
            {
                uint startMatchIdx = (uint)(ip - prefixPtr) + prefixIdx;
                hash8Table[MidHash8(ip + 1)] = startMatchIdx + 1;
                hash8Table[MidHash8(ip + 2)] = startMatchIdx + 2;
                hash4Table[MidHash4(ip + 1)] = startMatchIdx + 1;
            }

            if (!EncodeSequence<TLimit>(ref ip, ref op, ref anchor, (int)matchLength, (int)matchDistance, oend))
            {
                return 0;
            }

            // And with its end.
            {
                uint endMatchIdx = (uint)(ip - prefixPtr) + prefixIdx;
                uint posM2 = endMatchIdx - 2;
                if (posM2 < ilimitIdx)
                {
                    if (ip - prefixPtr > 5)
                    {
                        hash8Table[MidHash8(ip - 5)] = endMatchIdx - 5;
                    }

                    hash8Table[MidHash8(ip - 3)] = endMatchIdx - 3;
                    hash8Table[MidHash8(ip - 2)] = endMatchIdx - 2;
                    hash4Table[MidHash4(ip - 2)] = endMatchIdx - 2;
                    hash4Table[MidHash4(ip - 1)] = endMatchIdx - 1;
                }
            }
        }

    LastLiteralsLabel:
        return EncodeLastLiterals<TLimit>(op, oend, anchor, iend, dst);
    }

    /// <summary>Levels 3 to 9: hash chains, and up to three overlapping matches weighed: <c>LZ4HC_compress_hashChain</c>.</summary>
    private int CompressHashChain<TPattern, TLimit, TExt>(byte* source, int inputSize, byte* dest, int maxOutputSize)
        where TPattern : struct, IFlag
        where TLimit : struct, ILimit
        where TExt : struct, IFlag
    {
        int maxNbAttempts = _nbSearches;

        byte* ip = source;
        byte* anchor = ip;
        byte* iend = ip + inputSize;
        byte* mflimit = iend - MatchFindLimit;
        byte* matchlimit = iend - LastLiterals;
        byte* op = dest;
        byte* oend = op + maxOutputSize;

        byte* start0;
        byte* start2 = null;
        byte* start3 = null;
        Match m0, m1, m2, m3;

        if (inputSize < MinLength)
        {
            goto LastLiteralsLabel;
        }

        while (ip <= mflimit)
        {
            if (!TExt.On && !_usingDictCtx)
            {
                ip = NextCandidate(ip, mflimit);
                if (ip > mflimit)
                {
                    break;
                }
            }

            m1 = Search<TPattern, TExt>(ip, ip, matchlimit, MinMatch - 1, maxNbAttempts);
            if (m1.Length < MinMatch)
            {
                ip++;
                continue;
            }

            // Saved, in case we would skip too much.
            start0 = ip;
            m0 = m1;

        Search2:
            if (ip + m1.Length <= mflimit)
            {
                start2 = ip + m1.Length - 2;
                m2 = Search<TPattern, TExt>(start2, ip, matchlimit, m1.Length, maxNbAttempts);
                start2 += m2.Back;
            }
            else
            {
                m2 = default;
            }

            if (m2.Length <= m1.Length)
            {
                // No better match: ML1 encoded right away.
                if (!EncodeSequence<TLimit>(ref ip, ref op, ref anchor, m1.Length, m1.Offset, oend))
                {
                    return 0;
                }

                continue;
            }

            if (start0 < ip && start2 < ip + m0.Length)
            {
                // The first match was skipped at least once: ML1 squeezed between ML0 and ML2.
                ip = start0;
                m1 = m0;
            }

            if (start2 - ip < 3)
            {
                // The first match too small: removed.
                ip = start2;
                m1 = m2;
                goto Search2;
            }

        Search3:
            if (start2 - ip < OptimalMatchLength)
            {
                int newMl = m1.Length;
                if (newMl > OptimalMatchLength)
                {
                    newMl = OptimalMatchLength;
                }

                if (ip + newMl > start2 + m2.Length - MinMatch)
                {
                    newMl = (int)(start2 - ip) + m2.Length - MinMatch;
                }

                int correction = newMl - (int)(start2 - ip);
                if (correction > 0)
                {
                    start2 += correction;
                    m2.Length -= correction;
                }
            }

            if (start2 + m2.Length <= mflimit)
            {
                start3 = start2 + m2.Length - 3;
                m3 = Search<TPattern, TExt>(start3, start2, matchlimit, m2.Length, maxNbAttempts);
                start3 += m3.Back;
            }
            else
            {
                m3 = default;
            }

            if (m3.Length <= m2.Length)
            {
                // No better match: ML1 and ML2 encoded.
                if (start2 < ip + m1.Length)
                {
                    m1.Length = (int)(start2 - ip);
                }

                if (!EncodeSequence<TLimit>(ref ip, ref op, ref anchor, m1.Length, m1.Offset, oend))
                {
                    return 0;
                }

                ip = start2;
                if (!EncodeSequence<TLimit>(ref ip, ref op, ref anchor, m2.Length, m2.Offset, oend))
                {
                    return 0;
                }

                continue;
            }

            if (start3 < ip + m1.Length + 3)
            {
                // Not enough room for match 2: removed.
                if (start3 >= ip + m1.Length)
                {
                    // Seq1 written right away, Seq2 removed, so Seq3 becomes Seq1.
                    if (start2 < ip + m1.Length)
                    {
                        int correction = (int)(ip + m1.Length - start2);
                        start2 += correction;
                        m2.Length -= correction;
                        if (m2.Length < MinMatch)
                        {
                            start2 = start3;
                            m2 = m3;
                        }
                    }

                    if (!EncodeSequence<TLimit>(ref ip, ref op, ref anchor, m1.Length, m1.Offset, oend))
                    {
                        return 0;
                    }

                    ip = start3;
                    m1 = m3;

                    start0 = start2;
                    m0 = m2;
                    goto Search2;
                }

                start2 = start3;
                m2 = m3;
                goto Search3;
            }

            // Three ascending matches: the first one written, its length decided.
            if (start2 < ip + m1.Length)
            {
                if (start2 - ip < OptimalMatchLength)
                {
                    if (m1.Length > OptimalMatchLength)
                    {
                        m1.Length = OptimalMatchLength;
                    }

                    if (ip + m1.Length > start2 + m2.Length - MinMatch)
                    {
                        m1.Length = (int)(start2 - ip) + m2.Length - MinMatch;
                    }

                    int correction = m1.Length - (int)(start2 - ip);
                    if (correction > 0)
                    {
                        start2 += correction;
                        m2.Length -= correction;
                    }
                }
                else
                {
                    m1.Length = (int)(start2 - ip);
                }
            }

            if (!EncodeSequence<TLimit>(ref ip, ref op, ref anchor, m1.Length, m1.Offset, oend))
            {
                return 0;
            }

            // ML2 becomes ML1, ML3 becomes ML2, and a new ML3 is searched.
            ip = start2;
            m1 = m2;
            start2 = start3;
            m2 = m3;
            goto Search3;
        }

    LastLiteralsLabel:
        return EncodeLastLiterals<TLimit>(op, oend, anchor, iend, dest);
    }

    /// <summary>Prices are in quarters of a byte, which leaves room for a price per sequence: <c>LZ4HC_PRICE_SCALE</c>.</summary>
    private const int PriceScale = 4;

    /// <summary>What a sequence costs more when favoring the decompression speed: a tie-breaker, under a byte.</summary>
    private const int SequencePriceFds = 1;

    /// <summary>How close to the end of the furthest match a position only worth a sequence is searched.</summary>
    private const int SequenceSearchDistance = 4;

    /// <summary>The cost of a run of literals: <c>LZ4HC_literalsPrice</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int LiteralsPrice(int litlen)
    {
        int price = litlen;
        if (litlen >= RunMask)
        {
            price += 1 + ((litlen - RunMask) / 255);
        }

        return price * PriceScale;
    }

    /// <summary>The cost of a sequence: <c>LZ4HC_sequencePrice</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SequencePrice(int litlen, int mlen)
    {
        int price = 1 + 2;
        if (mlen >= MatchLengthMask + MinMatch)
        {
            price += 1 + ((mlen - (MatchLengthMask + MinMatch)) / 255);
        }

        return (price * PriceScale) + LiteralsPrice(litlen);
    }

    /// <summary>
    /// The run of literals before a window, reduced to what its prices depend on, its place among the
    /// 255-steps of the length field, so that a long run does not overflow them: <c>LZ4HC_pricedLitlen</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PricedLitlen(int llen)
    {
        const int ReduceFrom = RunMask + 255;
        return llen < ReduceFrom ? llen : ReduceFrom + ((llen - RunMask) % 255);
    }

    /// <summary>
    /// The optimal parser's search, <c>LZ4HC_FindLongestMatch</c>, by either of two methods of their own,
    /// where the search loop has the registers to itself rather than share them with the parser's.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Match FindLongestMatch<TFavor, TExt>(byte* ip, byte* iHighLimit, int nbSearches)
        where TFavor : struct, IFlag
        where TExt : struct, IFlag
    {
        Match md = TExt.On || TFavor.On || _usingDictCtx || (IsOneByte(Read32(ip)) && (_minPatternRun == MinMatch || IsLongRun(ip, iHighLimit)))
            ? FindInAll<TFavor, TExt>(ip, iHighLimit, nbSearches)
            : SearchFrom<Yes>(ip, iHighLimit, nbSearches);
        if (md.Length < MinMatch)
        {
            return default;
        }

        // Favoring the decompression speed: a match of 19 to 36 bytes shortened to 18, two fewer bytes to decode.
        if (TFavor.On && md.Length > 18 && md.Length <= 36)
        {
            md.Length = 18;
        }

        return md;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Match FindInAll<TFavor, TExt>(byte* ip, byte* iHighLimit, int nbSearches)
        where TFavor : struct, IFlag
        where TExt : struct, IFlag => InsertAndGetWiderMatch<Yes, Yes, TFavor, TExt>(ip, ip, iHighLimit, MinMatch - 1, nbSearches);

    /// <summary>The prices of the positions <paramref name="match"/> reaches from <paramref name="cur"/>: <c>LZ4HC_addMatch</c>; the end of the furthest match.</summary>
    /// <remarks>
    /// An entry is a vector, its price first: the cheaper of the one there and the new one is chosen without
    /// a branch, which nothing would foretell.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AddMatch<TFavor>(OptimalEntry* opt, int cur, Match match, int lastPos)
        where TFavor : struct, IFlag
    {
        int ll = opt[cur].Litlen;

        // The price where the run of literals ending at cur starts, 0 when it started before the window.
        int basePrice = (ll <= cur ? opt[cur - ll].Price : 0) + (TFavor.On ? SequencePriceFds : 0);
        Bounds.Index(cur + match.Length, OptimalNum);
        Vector128<int>* entries = (Vector128<int>*)opt + cur;
        Vector128<int> entry = Vector128.Create(basePrice + SequencePrice(ll, MinMatch), match.Offset, MinMatch, 0);
        Vector128<int> oneLonger = Vector128.Create(0, 0, 1, 0);

        // On an equal price, favoring the decompression speed keeps the solution there.
        Vector128<int> margin = Vector128.Create(TFavor.On ? 1 : 0, 0, 0, 0);
        Vector128<int> dearer = default;
        int priced = Math.Min(match.Length, lastPos + TrailingLiterals - cur);
        int ml = MinMatch;
        for (; ml <= priced; ml++)
        {
            if (ml >= MatchLengthMask + MinMatch)
            {
                entry = entry.WithElement(0, basePrice + SequencePrice(ll, ml));
            }

            Vector128<int> there = entries[ml];
            dearer = Vector128.Shuffle(Vector128.GreaterThan(entry + margin, there), Vector128<int>.Zero);
            entries[ml] = Vector128.ConditionalSelect(dearer, there, entry);
            entry += oneLonger;
        }

        if (ml <= match.Length)
        {
            // No price there yet.
            for (; ml <= match.Length; ml++)
            {
                if (ml >= MatchLengthMask + MinMatch)
                {
                    entry = entry.WithElement(0, basePrice + SequencePrice(ll, ml));
                }

                entries[ml] = entry;
                entry += oneLonger;
            }

            lastPos = cur + match.Length;
        }
        else if (dearer.ToScalar() == 0)
        {
            lastPos = Math.Max(lastPos, cur + match.Length);
        }

        // The positions after, literals.
        Bounds.Index(lastPos + TrailingLiterals, OptimalNum + TrailingLiterals);
        entries = (Vector128<int>*)opt + lastPos;
        Vector128<int> literals = Vector128.Create(opt[lastPos].Price, 0, 1, 0);
        entries[1] = literals + Vector128.Create(PriceScale, 0, 0, 1);
        entries[2] = literals + Vector128.Create(2 * PriceScale, 0, 0, 2);
        entries[TrailingLiterals] = literals + Vector128.Create(3 * PriceScale, 0, 0, 3);
        return lastPos;
    }

    /// <summary>Levels 10 to 12: the cheapest parse of every stretch the matches cover: <c>LZ4HC_compress_optimal</c>.</summary>
    private int CompressOptimal<TLimit, TFavor, TExt>(byte* source, int srcSize, byte* dst, int dstCapacity)
        where TLimit : struct, ILimit
        where TFavor : struct, IFlag
        where TExt : struct, IFlag
    {
        OptimalEntry* opt = _opt;
        int nbSearches = _nbSearches;
        int nbSearchesSeq = _nbSearchesSeq;
        int sufficientLen = Math.Min(_targetLength, OptimalNum - 1);

        byte* ip = source;
        byte* anchor = ip;
        byte* iend = ip + srcSize;
        byte* mflimit = iend - MatchFindLimit;
        byte* matchlimit = iend - LastLiterals;
        byte* op = dst;
        byte* oend = op + dstCapacity;

        if (srcSize < MinLength)
        {
            return EncodeLastLiterals<TLimit>(op, oend, anchor, iend, dst);
        }

        while (ip <= mflimit)
        {
            if (!TExt.On && !_usingDictCtx)
            {
                ip = NextCandidate(ip, mflimit);
                if (ip > mflimit)
                {
                    break;
                }
            }

            int llen = PricedLitlen((int)(ip - anchor));
            int lastSeqPos;
            Match lastSeq;

            Match firstMatch = FindLongestMatch<TFavor, TExt>(ip, matchlimit, nbSearches);
            if (firstMatch.Length == 0)
            {
                ip++;
                continue;
            }

            if (firstMatch.Length > sufficientLen)
            {
                // Good enough: encoded right away.
                lastSeqPos = 0;
                lastSeq = firstMatch;
                goto Encode;
            }

            // The prices of the first positions, literals, then with the first match.
            for (int rPos = 0; rPos < MinMatch; rPos++)
            {
                opt[rPos] = new OptimalEntry(LiteralsPrice(llen + rPos), 0, 1, llen + rPos);
            }

            int lastPos = AddMatch<TFavor>(opt, 0, firstMatch, 0);

            // The positions further on.
            for (int cur = 1; cur < lastPos; cur++)
            {
                byte* curPtr = ip + cur;
                if (curPtr > mflimit)
                {
                    break;
                }

                // No use searching where the next position costs as much or less.
                if (opt[cur + 1].Price <= opt[cur].Price)
                {
                    continue;
                }

                int nbS = nbSearches;
                if (TFavor.On && opt[cur + 1].Price < opt[cur].Price + PriceScale)
                {
                    // The next position costs less than a byte more: a match here might save a
                    // sequence, worth a cheaper search close to the furthest match's end.
                    if (lastPos - cur > SequenceSearchDistance)
                    {
                        continue;
                    }

                    nbS = nbSearchesSeq;
                }

                Match newMatch = FindLongestMatch<TFavor, TExt>(curPtr, matchlimit, nbS);
                if (newMatch.Length == 0)
                {
                    continue;
                }

                if (newMatch.Length > sufficientLen || newMatch.Length + cur >= OptimalNum)
                {
                    // Encoded right away.
                    lastSeqPos = cur;
                    lastSeq = newMatch;
                    goto Encode;
                }

                lastPos = AddMatch<TFavor>(opt, cur, newMatch, lastPos);
            }

            lastSeq = new Match(opt[lastPos].Mlen, opt[lastPos].Off, 0);
            lastSeqPos = lastPos - lastSeq.Length;

        Encode:
            // Each step of the path moved from the position it ends at to the one it starts at,
            // walking it backwards.
            {
                int pos = lastSeqPos;
                int mlen = lastSeq.Length;
                int off = lastSeq.Offset;
                while (pos > 0)
                {
                    int prevMlen = opt[pos].Mlen;
                    int prevOff = opt[pos].Off;
                    opt[pos].Mlen = mlen;
                    opt[pos].Off = off;
                    mlen = prevMlen;
                    off = prevOff;
                    Debug.Assert(mlen > 0 && mlen <= pos, "a step of the path within the window");
                    pos -= mlen;
                }

                opt[0].Mlen = mlen;
                opt[0].Off = off;
            }

            // Every sequence recorded, in order.
            {
                int rPos = 0;
                while (rPos <= lastSeqPos)
                {
                    int ml = opt[rPos].Mlen;
                    int offset = opt[rPos].Off;
                    if (ml == 1)
                    {
                        ip++;
                        rPos++;
                        continue;
                    }

                    rPos += ml;
                    if (!EncodeSequence<TLimit>(ref ip, ref op, ref anchor, ml, offset, oend))
                    {
                        return 0;
                    }
                }
            }
        }

        return EncodeLastLiterals<TLimit>(op, oend, anchor, iend, dst);
    }

    private struct Match(int length, int offset, int back)
    {
        public int Length = length;
        public int Offset = offset;

        /// <summary>How far before the searched position the match starts, as a negative number.</summary>
        public int Back = back;
    }

    private struct OptimalEntry(int price, int off, int mlen, int litlen)
    {
        public int Price = price;
        public int Off = off;
        public int Mlen = mlen;
        public int Litlen = litlen;
    }
}
