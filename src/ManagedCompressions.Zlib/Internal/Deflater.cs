using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Zlib.Internal;

/// <summary>
/// zlib-ng 2.2.5's deflate, ported line for line so that it writes the same bytes for the same calls:
/// <c>deflate_state</c> and <c>z_stream</c> in one object, <c>deflate()</c>, and the functions of deflate.c
/// it calls. The strategies are in Deflater.Strategies.cs, the trees in Deflater.Trees.cs, the match
/// finder in Deflater.Match.cs.
/// </summary>
/// <remarks>
/// <para>
/// The memory is laid out as zlib-ng lays it out: the window of two window sizes, then <c>prev</c>, then
/// <c>head</c>, then the pending buffer, whose upper part holds the symbol buffers (<c>LIT_MEM</c>). The
/// bytes of the window beyond the data are those zlib-ng has there: zeros written ahead of the data
/// (<c>high_water</c>), or older data the window slid away from. The match finder reads them, and they
/// decide between matches of equal length.
/// </para>
/// <para>
/// <see cref="Reset"/> is <c>deflateReset</c>, which keeps the window, <c>prev</c> and the high water
/// mark; <see cref="ResetAsNew"/> also clears them, as a newly created stream has them.
/// </para>
/// </remarks>
internal sealed unsafe partial class Deflater
{
    public const int Ok = 0;
    public const int StreamEnd = 1;
    public const int StreamError = -2;
    public const int BufError = -5;

    public const int NoFlush = 0;
    public const int PartialFlush = 1;
    public const int SyncFlush = 2;
    public const int FullFlush = 3;
    public const int Finish = 4;
    public const int Block = 5;

    private const int Filtered = 1;
    private const int HuffmanOnly = 2;
    private const int Rle = 3;
    private const int Fixed = 4;

    private const int InitState = 1;
    private const int BusyState = 2;
    private const int FinishState = 3;
    private const int GzipState = 4;

    private const int StdMinMatch = 3;
    private const int StdMaxMatch = 258;
    private const int WantMinMatch = 4;
    private const uint MinLookahead = StdMaxMatch + StdMinMatch + 1;
    private const uint WinInit = StdMaxMatch;
    private const int HashSize = 65536;
    private const int MaxStored = 65535;
    private const int BitBufSize = 64;
    private const int PresetDict = 0x20;

    private enum BlockState
    {
        NeedMore,
        BlockDone,
        FinishStarted,
        FinishDone,
    }

    /// <summary>Level, strategy and window, as zlib-ng's <c>configuration_table</c> gives them.</summary>
    private static ReadOnlySpan<ushort> Configuration =>
    [
        // good, lazy, nice, chain
        0, 0, 0, 0,
        0, 0, 0, 0,
        4, 4, 8, 4,
        4, 6, 16, 6,
        4, 12, 32, 24,
        8, 16, 32, 32,
        8, 16, 128, 128,
        8, 32, 128, 256,
        32, 128, 258, 1024,
        32, 258, 258, 4096,
    ];

    /// <summary>The gzip header's OS byte: zlib-ng's <c>OS_CODE</c> where it is built.</summary>
    private static readonly byte OsCode = OperatingSystem.IsWindows() ? (byte)10
        : OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsTvOS() || OperatingSystem.IsMacCatalyst() || OperatingSystem.IsWatchOS() ? (byte)19
        : (byte)3;

    // z_stream.
    public byte* NextIn;
    public uint AvailIn;
    public ulong TotalIn;
    public byte* NextOut;
    public uint AvailOut;
    public ulong TotalOut;
    private uint _adler;

    // The memory, pinned for the deflater's life.
    private readonly byte[] _memory;
    private readonly byte* _window;
    private readonly ushort* _prev;
    private readonly ushort* _head;
    private readonly byte* _pendingBuf;
    private readonly ushort* _dBuf;
    private readonly byte* _lBuf;
    private readonly CtData* _dynLTree;
    private readonly CtData* _dynDTree;
    private readonly CtData* _blTree;
    private readonly int* _heap;
    private readonly byte* _depth;
    private readonly ushort* _blCount;

    private readonly uint _pendingBufSize;
    private uint _pending;
    private byte* _pendingOut;
    private int _wrap;
    private int _status;
    private int _lastFlush;
    private int _blockOpen;

    private readonly uint _wSize;
    private readonly uint _wBits;
    private readonly uint _wMask;
    private uint _lookahead;
    private uint _highWater;
    private uint _windowSize;

    private uint _insH;
    private int _blockStart;
    private ushort _prevMatch;
    private int _matchAvailable;
    private uint _strstart;
    private uint _matchStart;
    private uint _prevLength;
    private uint _maxChainLength;
    private uint _maxLazyMatch;
    private int _level;
    private readonly int _strategy;
    private uint _goodMatch;
    private int _niceMatch;

    /// <summary>The level-9 rolling hash (<c>update_hash_roll</c>) rather than the multiplicative one.</summary>
    private bool _rollHash;

    /// <summary>gzip's CRC-32 of the content so far (<c>crc_fold</c>).</summary>
    private uint _crc;

    private int _lMaxCode;
    private int _dMaxCode;
    private int _blMaxCode;
    private int _heapLen;
    private int _heapMax;

    private readonly uint _litBufsize;
    private uint _symNext;
    private readonly uint _symEnd;
    private ulong _optLen;
    private ulong _staticLen;
    private uint _matches;
    private uint _insert;

    private ulong _biBuf;
    private int _biValid;

    /// <summary>
    /// <c>deflateInit2</c>, its parameters checked: <paramref name="windowBits"/> 9 to 15 (zlib-ng
    /// turns 8 into 9), <paramref name="wrap"/> 0 for raw DEFLATE, 1 for zlib, 2 for gzip.
    /// </summary>
    public Deflater(int level, int windowBits, int wrap, int memLevel, int strategy)
    {
        _wBits = (uint)windowBits;
        _wSize = 1u << windowBits;
        _wMask = _wSize - 1;
        _litBufsize = 1u << (memLevel + 6);
        _pendingBufSize = _litBufsize * 4;
        _symEnd = _litBufsize - 1;

        // window, prev right after it (the window is a multiple of 64 bytes), then aligned blocks.
        int windowBytes = (int)(2 * _wSize);
        int prevBytes = (int)(_wSize * sizeof(ushort));
        int headAt = Align(windowBytes + prevBytes);
        int pendingAt = Align(headAt + (HashSize * sizeof(ushort)));
        int pendingBytes = (int)(_litBufsize * 5) + 64;
        int lTreeAt = Align(pendingAt + pendingBytes);
        int dTreeAt = Align(lTreeAt + (DeflateTables.HeapSize * sizeof(uint)));
        int blTreeAt = Align(dTreeAt + (((2 * DeflateTables.DCodes) + 1) * sizeof(uint)));
        int heapAt = Align(blTreeAt + (((2 * DeflateTables.BlCodes) + 1) * sizeof(uint)));
        int depthAt = Align(heapAt + (DeflateTables.HeapSize * sizeof(int)));
        int blCountAt = Align(depthAt + DeflateTables.HeapSize);
        int total = blCountAt + ((DeflateTables.MaxBits + 1) * sizeof(ushort)) + 64;

        _memory = GC.AllocateArray<byte>(total, pinned: true);
        byte* start = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_memory));
        byte* aligned = (byte*)(((nuint)start + 63) & ~(nuint)63);
        _window = aligned;
        _prev = (ushort*)(aligned + windowBytes);
        _head = (ushort*)(aligned + headAt);
        _pendingBuf = aligned + pendingAt;
        _dBuf = (ushort*)(_pendingBuf + (_litBufsize << 1));
        _lBuf = _pendingBuf + (_litBufsize << 2);
        _dynLTree = (CtData*)(aligned + lTreeAt);
        _dynDTree = (CtData*)(aligned + dTreeAt);
        _blTree = (CtData*)(aligned + blTreeAt);
        _heap = (int*)(aligned + heapAt);
        _depth = aligned + depthAt;
        _blCount = (ushort*)(aligned + blCountAt);

        _wrap = wrap;
        _status = InitState;
        _highWater = 0;
        _level = level;
        _strategy = strategy;
        _blockOpen = 0;
        Reset();

        static int Align(int offset) => (offset + 63) & ~63;
    }

    /// <summary>Total bytes the deflater holds: the window, the tables and the buffers.</summary>
    public int MemorySize => _memory.Length;

    /// <summary>Whether <c>deflate(Z_FINISH)</c> has written the whole stream, trailer included.</summary>
    public bool Finished => _status == FinishState && _pending == 0;

    /// <summary>Bytes written to the pending buffer and not yet to the output.</summary>
    public uint Pending => _pending;

    /// <summary><c>deflateReset</c>: a new stream, with the same parameters, the window and <c>prev</c> as they are.</summary>
    public void Reset()
    {
        // deflateResetKeep.
        TotalIn = 0;
        TotalOut = 0;
        _pending = 0;
        _pendingOut = _pendingBuf;
        if (_wrap < 0)
        {
            _wrap = -_wrap;
        }

        _status = _wrap == 2 ? GzipState : InitState;
        _crc = 0;
        _adler = _wrap == 2 ? 0u : 1u;
        _lastFlush = -2;
        TrInit();

        // lm_init.
        _windowSize = 2 * _wSize;
        new Span<byte>(_head, HashSize * sizeof(ushort)).Clear();
        SetLevel(_level);
        _strstart = 0;
        _blockStart = 0;
        _lookahead = 0;
        _insert = 0;
        _prevLength = 0;
        _matchAvailable = 0;
        _matchStart = 0;
        _insH = 0;
    }

    /// <summary>
    /// A new stream as <c>deflateInit2</c> leaves it: <see cref="Reset"/>, with <c>prev</c> cleared, no
    /// bytes of the window written yet, and no block open.
    /// </summary>
    public void ResetAsNew()
    {
        new Span<byte>(_prev, (int)_wSize * sizeof(ushort)).Clear();
        _highWater = 0;
        _blockOpen = 0;
        if (_wrap < 0)
        {
            _wrap = -_wrap;
        }

        Reset();
    }

    private void SetLevel(int level)
    {
        ReadOnlySpan<ushort> row = Configuration.Slice(level * 4, 4);
        _goodMatch = row[0];
        _maxLazyMatch = row[1];
        _niceMatch = row[2];
        _maxChainLength = row[3];
        _rollHash = _maxChainLength > 1024;
        _level = level;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Rank(int flush) => (flush * 2) - (flush > 4 ? 9 : 0);

    /// <summary>
    /// zlib-ng's <c>deflate()</c>: compresses from <see cref="NextIn"/> to <see cref="NextOut"/>, both
    /// moved past what was taken and written.
    /// </summary>
    public int Deflate(int flush)
    {
        if (NextOut == null || (AvailIn != 0 && NextIn == null) || (_status == FinishState && flush != Finish))
        {
            return StreamError;
        }

        if (AvailOut == 0)
        {
            return BufError;
        }

        int oldFlush = _lastFlush;
        _lastFlush = flush;

        if (_pending != 0)
        {
            FlushPending();
            if (AvailOut == 0)
            {
                _lastFlush = -1;
                return Ok;
            }
        }
        else if (AvailIn == 0 && Rank(flush) <= Rank(oldFlush) && flush != Finish)
        {
            return BufError;
        }

        if (_status == FinishState && AvailIn != 0)
        {
            return BufError;
        }

        if (_status == InitState && _wrap == 0)
        {
            _status = BusyState;
        }

        if (_status == InitState)
        {
            uint header = (8 + ((_wBits - 8) << 4)) << 8;
            uint levelFlags;
            if (_strategy >= HuffmanOnly || _level < 2)
            {
                levelFlags = 0;
            }
            else if (_level < 6)
            {
                levelFlags = 1;
            }
            else if (_level == 6)
            {
                levelFlags = 2;
            }
            else
            {
                levelFlags = 3;
            }

            header |= levelFlags << 6;
            if (_strstart != 0)
            {
                header |= PresetDict;
            }

            header += 31 - (header % 31);
            PutShortMsb((ushort)header);
            if (_strstart != 0)
            {
                PutUInt32Msb(_adler);
            }

            _adler = 1;
            _status = BusyState;
            FlushPending();
            if (_pending != 0)
            {
                _lastFlush = -1;
                return Ok;
            }
        }

        if (_status == GzipState)
        {
            _crc = 0;
            PutByte(31);
            PutByte(139);
            PutByte(8);
            PutUInt32(0);
            PutByte(0);
            PutByte((byte)(_level == 9 ? 2 : (_strategy >= HuffmanOnly || _level < 2 ? 4 : 0)));
            PutByte(OsCode);
            _status = BusyState;
            FlushPending();
            if (_pending != 0)
            {
                _lastFlush = -1;
                return Ok;
            }
        }

        if (AvailIn != 0 || _lookahead != 0 || (flush != NoFlush && _status != FinishState))
        {
            BlockState state = _level == 0 ? DeflateStored(flush)
                : _strategy == HuffmanOnly ? DeflateHuff(flush)
                : _strategy == Rle ? DeflateRle(flush)
                : _level == 1 ? DeflateQuick(flush)
                : _level == 2 ? DeflateFast(flush)
                : _level <= 6 ? DeflateMedium(flush)
                : DeflateSlow(flush);

            if (state is BlockState.FinishStarted or BlockState.FinishDone)
            {
                _status = FinishState;
            }

            if (state is BlockState.NeedMore or BlockState.FinishStarted)
            {
                if (AvailOut == 0)
                {
                    _lastFlush = -1;
                }

                return Ok;
            }

            if (state == BlockState.BlockDone)
            {
                if (flush == PartialFlush)
                {
                    TrAlign();
                }
                else if (flush != Block)
                {
                    TrStoredBlock(null, 0, 0);
                    if (flush == FullFlush)
                    {
                        new Span<byte>(_head, HashSize * sizeof(ushort)).Clear();
                        if (_lookahead == 0)
                        {
                            _strstart = 0;
                            _blockStart = 0;
                            _insert = 0;
                        }
                    }
                }

                FlushPending();
                if (AvailOut == 0)
                {
                    _lastFlush = -1;
                    return Ok;
                }
            }
        }

        if (flush != Finish)
        {
            return Ok;
        }

        if (_wrap == 2)
        {
            _adler = _crc;
            PutUInt32(_adler);
            PutUInt32((uint)TotalIn);
        }
        else if (_wrap == 1)
        {
            PutUInt32Msb(_adler);
        }

        FlushPending();
        if (_wrap > 0)
        {
            _wrap = -_wrap;
        }

        return _pending == 0 ? StreamEnd : Ok;
    }

    /// <summary>zlib-ng's <c>flush_pending</c>: as much of the pending output as the output takes.</summary>
    private void FlushPending()
    {
        TrFlushBits();
        uint len = Math.Min(_pending, AvailOut);
        if (len == 0)
        {
            return;
        }

        Buffer.MemoryCopy(_pendingOut, NextOut, len, len);
        NextOut += len;
        _pendingOut += len;
        TotalOut += len;
        AvailOut -= len;
        _pending -= len;
        if (_pending == 0)
        {
            _pendingOut = _pendingBuf;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PutByte(byte value)
    {
        Bounds.Index((nint)_pending, (nint)(_litBufsize * 5));
        _pendingBuf[_pending++] = value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PutShort(ushort value)
    {
        Bounds.Range((nint)_pending, 2, (nint)(_litBufsize * 5));
        Unsafe.WriteUnaligned(_pendingBuf + _pending, value);
        _pending += 2;
    }

    private void PutShortMsb(ushort value)
    {
        PutByte((byte)(value >> 8));
        PutByte((byte)value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PutUInt32(uint value)
    {
        Bounds.Range((nint)_pending, 4, (nint)(_litBufsize * 5));
        Unsafe.WriteUnaligned(_pendingBuf + _pending, value);
        _pending += 4;
    }

    private void PutUInt32Msb(uint value)
    {
        PutShortMsb((ushort)(value >> 16));
        PutShortMsb((ushort)value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PutUInt64(ulong value)
    {
        Bounds.Range((nint)_pending, 8, (nint)(_litBufsize * 5) + 64);
        Unsafe.WriteUnaligned(_pendingBuf + _pending, value);
        _pending += 8;
    }

    /// <summary>
    /// zlib-ng's <c>read_buf</c>: up to <paramref name="size"/> bytes of input into <paramref name="buf"/>,
    /// the check value updated with them.
    /// </summary>
    private uint ReadBuf(byte* buf, uint size)
    {
        uint len = Math.Min(AvailIn, size);
        if (len == 0)
        {
            return 0;
        }

        AvailIn -= len;
        Buffer.MemoryCopy(NextIn, buf, len, len);
        if (_wrap == 2)
        {
            _crc = Crc32.Update(_crc, buf, (nint)len);
        }
        else if (_wrap == 1)
        {
            _adler = Adler32.Update(_adler, buf, (nint)len);
        }

        NextIn += len;
        TotalIn += len;
        return len;
    }

    /// <summary>
    /// zlib-ng's <c>fill_window</c>: slides the window when the data reaches its upper half's end, reads
    /// input after the data, hashes the strings left to insert, and zeroes ahead of the data.
    /// </summary>
    private void FillWindow()
    {
        uint wsize = _wSize;
        do
        {
            uint more = _windowSize - _lookahead - _strstart;
            if (_strstart >= wsize + MaxDist)
            {
                Buffer.MemoryCopy(_window + wsize, _window, wsize, wsize);
                if (_matchStart >= wsize)
                {
                    _matchStart -= wsize;
                }
                else
                {
                    _matchStart = 0;
                    _prevLength = 0;
                }

                _strstart -= wsize;
                _blockStart -= (int)wsize;
                if (_insert > _strstart)
                {
                    _insert = _strstart;
                }

                SlideHash();
                more += wsize;
            }

            if (AvailIn == 0)
            {
                break;
            }

            uint n = ReadBuf(_window + _strstart + _lookahead, more);
            _lookahead += n;

            if (_lookahead + _insert >= StdMinMatch)
            {
                uint str = _strstart - _insert;
                if (_maxChainLength > 1024)
                {
                    _insH = ((uint)_window[str] << 5 ^ _window[str + 1]) & 32767u;
                }
                else if (str >= 1)
                {
                    QuickInsertString(str + 2 - StdMinMatch);
                }

                uint count = _insert;
                if (_lookahead == 1)
                {
                    count -= 1;
                }

                if (count > 0)
                {
                    InsertString(str, count);
                    _insert -= count;
                }
            }
        }
        while (_lookahead < MinLookahead && AvailIn != 0);

        if (_highWater < _windowSize)
        {
            uint curr = _strstart + _lookahead;
            uint init;
            if (_highWater < curr)
            {
                init = _windowSize - curr;
                if (init > WinInit)
                {
                    init = WinInit;
                }

                new Span<byte>(_window + curr, (int)init).Clear();
                _highWater = curr + init;
            }
            else if (_highWater < curr + WinInit)
            {
                init = curr + WinInit - _highWater;
                if (init > _windowSize - _highWater)
                {
                    init = _windowSize - _highWater;
                }

                new Span<byte>(_window + _highWater, (int)init).Clear();
                _highWater += init;
            }
        }
    }

    /// <summary>The farthest a match may reach: the window less the lookahead a match needs.</summary>
    private uint MaxDist => _wSize - MinLookahead;

    /// <summary>
    /// zlib-ng's <c>slide_hash</c>: every position in <c>head</c> and <c>prev</c> moves down a window,
    /// those below it to 0.
    /// </summary>
    private void SlideHash()
    {
        SlideChain(_head, HashSize, (ushort)_wSize);
        SlideChain(_prev, (int)_wSize, (ushort)_wSize);

        static void SlideChain(ushort* table, int entries, ushort wsize)
        {
            int i = 0;
            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<ushort> w = Vector256.Create(wsize);
                for (; i + 16 <= entries; i += 16)
                {
                    Vector256<ushort> v = Vector256.Load(table + i);
                    (Vector256.Max(v, w) - w).Store(table + i);
                }
            }
            else if (Vector128.IsHardwareAccelerated)
            {
                Vector128<ushort> w = Vector128.Create(wsize);
                for (; i + 8 <= entries; i += 8)
                {
                    Vector128<ushort> v = Vector128.Load(table + i);
                    (Vector128.Max(v, w) - w).Store(table + i);
                }
            }

            for (; i < entries; i++)
            {
                uint m = table[i];
                table[i] = (ushort)(m >= wsize ? m - wsize : 0);
            }
        }
    }

    /// <summary>zlib-ng's hash of the four bytes at a position.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint Hash(uint str) => (Unsafe.ReadUnaligned<uint>(_window + str) * 2654435761u) >> 16;

    /// <summary>
    /// <c>s->quick_insert_string</c>: inserts the string at <paramref name="str"/> and returns the head of
    /// its chain before, with the level's hash.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint QuickInsertString(uint str) => _rollHash ? QuickInsertStringRoll(str) : QuickInsertStringMul(str);

    /// <summary><c>s->insert_string</c>, with the level's hash.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InsertString(uint str, uint count)
    {
        if (_rollHash)
        {
            InsertStringRoll(str, count);
        }
        else
        {
            InsertStringMul(str, count);
        }
    }

    /// <summary>zlib-ng's <c>quick_insert_string</c>, the multiplicative hash of four bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint QuickInsertStringMul(uint str)
    {
        Bounds.Range((nint)str, 4, (nint)(_windowSize + (_wSize * 2)));
        uint hm = Hash(str);
        uint head = _head[hm];
        if (head != str)
        {
            _prev[str & _wMask] = (ushort)head;
            _head[hm] = (ushort)str;
        }

        return head;
    }

    /// <summary>zlib-ng's <c>insert_string</c>, the multiplicative hash of four bytes.</summary>
    private void InsertStringMul(uint str, uint count)
    {
        byte* window = _window;
        ushort* head = _head;
        ushort* prev = _prev;
        uint wmask = _wMask;
        ushort idx = (ushort)str;
        byte* p = window + str;
        byte* end = p + count;
        Bounds.Within(p, (nint)count + 3, window, window + _windowSize + (_wSize * 2));
        for (; p < end; idx++, p++)
        {
            uint hm = (Unsafe.ReadUnaligned<uint>(p) * 2654435761u) >> 16;
            ushort h = head[hm];
            if (h != idx)
            {
                prev[idx & wmask] = h;
                head[hm] = idx;
            }
        }
    }

    /// <summary>zlib-ng's <c>quick_insert_string_roll</c>: the rolling hash, updated with the third byte.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint QuickInsertStringRoll(uint str)
    {
        _insH = ((_insH << 5) ^ _window[str + StdMinMatch - 1]) & 32767u;
        uint hm = _insH;
        uint head = _head[hm];
        if (head != str)
        {
            _prev[str & _wMask] = (ushort)head;
            _head[hm] = (ushort)str;
        }

        return head;
    }

    /// <summary>zlib-ng's <c>insert_string_roll</c>.</summary>
    private void InsertStringRoll(uint str, uint count)
    {
        byte* p = _window + str + StdMinMatch - 1;
        byte* end = p + count;
        uint insH = _insH;
        for (ushort idx = (ushort)str; p < end; idx++, p++)
        {
            insH = ((insH << 5) ^ *p) & 32767u;
            ushort h = _head[insH];
            if (h != idx)
            {
                _prev[idx & _wMask] = h;
                _head[insH] = idx;
            }
        }

        _insH = insH;
    }

    /// <summary><c>update_hash</c> of the level: the rolling one at level 9.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint UpdateHash(uint h, uint val) =>
        _rollHash ? ((h << 5) ^ (byte)val) & 32767u : ((val * 2654435761u) >> 16) & 0xFFFFu;
}
