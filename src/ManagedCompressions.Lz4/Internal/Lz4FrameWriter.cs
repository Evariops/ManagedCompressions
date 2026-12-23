using System;
using System.Buffers.Binary;
using System.Diagnostics;
using static ManagedCompressions.Lz4.Internal.Lz4Common;
using static ManagedCompressions.Lz4.Internal.Lz4FrameFormat;

namespace ManagedCompressions.Lz4.Internal;

/// <summary>
/// lz4frame's compression context with one thread, <c>LZ4F_cctx</c>: <c>LZ4F_compressBegin</c>,
/// <c>LZ4F_compressUpdate</c>, <c>LZ4F_flush</c> and <c>LZ4F_compressEnd</c>, which decide where each
/// block's history lies (a prefix in its input buffer, the history saved there, or the caller's
/// source) and so the bytes. Each operation writes into an output the caller sized from the bounds
/// (<see cref="UpdateBound"/>): lz4 writes the same bytes into any room they fit in.
/// </summary>
/// <remarks>
/// Like a context lz4frame reuses, it keeps from frame to frame its compressor's state (a table kept
/// for blocks under 1 KiB, whose entries of earlier frames every block rejects) and the capacity of its
/// input buffer, which the place of the history depends on and which only the frame's preferences set:
/// a frame's bytes are a new context's. <see cref="Fresh"/> lets the state go all the same.
/// </remarks>
internal sealed unsafe class Lz4FrameWriter
{
    private const int Kb64 = 64 * 1024;
    private const int Kb128 = 128 * 1024;
    private const int AccelerationMax = 65537;

    // The frame's preferences.
    private int _level;
    private bool _linked;
    private bool _blockChecksum;
    private bool _contentChecksum;
    private bool _autoFlush;
    private int _maxBlockSize;

    private Lz4FastStream? _fast;
    private Lz4HighEncoder? _high;
    private int _highLevel = -1;
    private bool _highFavor;

    /// <summary>Which compressor the context holds, initialized: <c>lz4CtxType</c>.</summary>
    private bool _holdsFast;
    private bool _holdsHigh;

    /// <summary>
    /// The next frame is one small block from a fresh context (<see cref="Fresh"/>): compressed by
    /// <see cref="Lz4FastStream.CompressFromCleared"/>, which reads its table as cleared, and clears it
    /// only from 1 KiB on.
    /// </summary>
    private bool _freshSmall;

    /// <summary>This frame's block goes through <see cref="Lz4FastStream.CompressFromCleared"/>.</summary>
    private bool _fromCleared;

    /// <summary>The input buffer, pinned: the history the streams point into lives there between calls.</summary>
    private byte[] _tmpBuff = [];
    private byte* _tmp;

    /// <summary>lz4's <c>tmpBuffCapacity</c>, which grows as lz4's does, whatever the array's length.</summary>
    private int _tmpBuffCapacity;
    private int _tmpIn;
    private int _tmpInSize;

    /// <summary>The dictionary of independent blocks, digested: <c>LZ4F_CDict</c>.</summary>
    private bool _hasCdict;
    private byte[] _cdictBuffer = [];
    private Lz4FastStream? _cdictFast;
    private Lz4HighEncoder? _cdictHigh;
    private int _cdictHighLevel = -1;

    /// <summary>
    /// The dictionary and level the digested dictionary is of: the frames of both reuse it. Told apart by
    /// reference, as are <see cref="_tmpDictionary"/> and <see cref="_loadedDictionary"/>: each caller
    /// passes its own copy (<see cref="DictionaryTail"/>), which nothing changes after, so that the same
    /// array is the same content. An array a user could change must not be passed here.
    /// </summary>
    private byte[]? _cdictSource;
    private int _cdictLevel = int.MinValue;

    /// <summary>
    /// Linked blocks: the dictionary whose last 64 KiB start the input buffer, at that address, until
    /// history moves over them (<see cref="LocalSaveDict"/>).
    /// </summary>
    private byte[]? _tmpDictionary;
    private byte* _tmpDictionaryAt;

    /// <summary>
    /// Linked blocks: the compressor's state once it has loaded the dictionary at the buffer's start,
    /// which the next frames of the dictionary copy rather than load it again.
    /// </summary>
    private byte[]? _loadedDictionary;
    private byte* _loadedAt;
    private Lz4FastStream? _loadedFast;
    private Lz4HighEncoder? _loadedHigh;
    private int _loadedHighLevel = -1;
    private bool _loadedHighFavor;

    private readonly Xxh32 _hash = new();

    /// <summary>The frame's content checksum so far, for a caller that has it computed elsewhere (<see cref="Update"/>).</summary>
    internal Xxh32 ContentHash => _hash;

    private ulong _contentSize;
    private ulong _totalIn;

    /// <summary>
    /// The part of a dictionary the frames use, its last 64 KiB, as <c>LZ4_loadDict</c> and
    /// <c>LZ4_loadDictHC</c> load it: copied once, rather than the whole of a larger one.
    /// </summary>
    public static byte[] DictionaryTail(ReadOnlyMemory<byte> dictionary) =>
        dictionary.Span[Math.Max(0, dictionary.Length - Kb64)..].ToArray();

    /// <summary>The largest header: magic number, FLG, BD, content size, dictionary identifier, HC.</summary>
    public const int MaxHeader = MaxHeaderSize;

    public int MaxBlockSize => _maxBlockSize;

    /// <summary>The input taken and not compressed yet: under a block, waiting for the rest of it.</summary>
    public int Buffered => _tmpInSize;

    public ulong TotalIn => _totalIn;

    /// <summary>
    /// <c>LZ4F_compressBegin_internal</c> with a raw dictionary or none: the context set for the frame,
    /// its header written to <paramref name="dst"/>. The header's length.
    /// </summary>
    public int Begin(byte* dst, int level, Lz4BlockSize blockSize, bool independent, bool blockChecksum, bool contentChecksum, bool autoFlush, bool favorDecSpeed, ulong contentSize, uint dictionaryId, byte[] dictionary)
    {
        _level = level;
        _linked = !independent;
        _blockChecksum = blockChecksum;
        _contentChecksum = contentChecksum;
        _autoFlush = autoFlush;
        _contentSize = contentSize;
        _totalIn = 0;
        _maxBlockSize = BlockSize((int)blockSize);

        // The compressor's state, initialized when its kind changes (LZ4F_initLZ4State).
        bool initialized = false;
        _fromCleared = _freshSmall && level < 2 && independent && dictionary.Length == 0;
        _freshSmall = false;
        if (_fromCleared)
        {
            // A fresh context's one block, whose cleared table CompressFromCleared reads as such. Not
            // held as lz4's state: the next frame that is not such a block starts from a cleared table.
            _fast ??= new Lz4FastStream();
            _holdsHigh = false;
        }
        else if (level < 2)
        {
            if (!_holdsFast)
            {
                _fast ??= new Lz4FastStream();
                _fast.Init();
                initialized = true;
                _holdsFast = true;
                _holdsHigh = false;
            }
        }
        else
        {
            // A level or a parse of its own: a compressor of its own. lz4 keeps its state, whose
            // positions the next frame leaves out of reach: the bytes are the same.
            if (!_holdsHigh || _highLevel != level || _highFavor != favorDecSpeed)
            {
                _high = new Lz4HighEncoder(level, favorDecSpeed);
                _highLevel = level;
                _highFavor = favorDecSpeed;
                _holdsHigh = true;
                _holdsFast = false;
            }
        }

        // The input buffer: history, then inputs under a block (LZ4F_st_update).
        int required = autoFlush
            ? (_linked ? Kb128 : 0)
            : _maxBlockSize + (_linked ? Kb128 : 0);
        if (_tmpBuffCapacity < required)
        {
            _tmpBuffCapacity = required;
            if (_tmpBuff.Length < required)
            {
                _tmpBuff = GC.AllocateUninitializedArray<byte>(required, pinned: true);
                _tmp = (byte*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(_tmpBuff));
            }
        }

        _tmpIn = 0;
        _tmpInSize = 0;
        int dictSize = 0;
        _hasCdict = false;
        if (dictionary.Length > 0 && independent)
        {
            // Independent blocks: the dictionary digested at its level and attached to each block
            // (LZ4F_digestRawDict); its state is only read, so digested once for every frame of the
            // same dictionary and level.
            int digestLevel = level < 2 ? 1 : level;
            if (!ReferenceEquals(_cdictSource, dictionary) || _cdictLevel != digestLevel)
            {
                ReadOnlySpan<byte> tail = dictionary.AsSpan(Math.Max(0, dictionary.Length - Kb64));
                if (_cdictBuffer.Length < tail.Length)
                {
                    _cdictBuffer = GC.AllocateUninitializedArray<byte>(Kb64, pinned: true);
                }

                tail.CopyTo(_cdictBuffer);
                byte* cdict = (byte*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(_cdictBuffer));
                if (level < 2)
                {
                    _cdictFast ??= new Lz4FastStream();
                    _cdictFast.Init();
                    _cdictFast.LoadDict(cdict, tail.Length);
                }
                else
                {
                    if (_cdictHigh is null || _cdictHighLevel != level)
                    {
                        _cdictHigh = new Lz4HighEncoder(level);
                        _cdictHighLevel = level;
                    }

                    _cdictHigh.LoadDict(cdict, tail.Length);
                }

                _cdictSource = dictionary;
                _cdictLevel = digestLevel;
            }

            _hasCdict = true;
        }
        else if (dictionary.Length > 0)
        {
            // Linked blocks: the dictionary copied into the buffer, as saved history; still there from the
            // frame before when nothing has moved history over it since.
            ReadOnlySpan<byte> tail = dictionary.AsSpan(Math.Max(0, dictionary.Length - Kb64));
            if (!ReferenceEquals(_tmpDictionary, dictionary) || _tmpDictionaryAt != _tmp)
            {
                tail.CopyTo(_tmpBuff);
                _tmpDictionary = dictionary;
                _tmpDictionaryAt = _tmp;
            }

            dictSize = tail.Length;
            _tmpIn = dictSize;
        }

        _hash.Reset();

        // LZ4F_startStream: a cleared table, unless it was cleared just above.
        if (_linked)
        {
            if (level < 2)
            {
                if (!initialized)
                {
                    _fast!.Init();
                }
            }
            else
            {
                _high!.ResetFast();
            }
        }

        if (dictSize > 0)
        {
            // The state the dictionary loads into depends on nothing else: loaded once, copied after.
            bool loaded = ReferenceEquals(_loadedDictionary, dictionary) && _loadedAt == _tmp
                && (level < 2 ? _loadedFast is not null : _loadedHigh is not null && _loadedHighLevel == level && _loadedHighFavor == favorDecSpeed);
            if (level < 2)
            {
                if (loaded)
                {
                    _fast!.CopyStateFrom(_loadedFast!);
                }
                else
                {
                    _fast!.LoadDict(_tmp, dictSize);
                    (_loadedFast ??= new Lz4FastStream()).CopyStateFrom(_fast);
                }
            }
            else if (loaded)
            {
                _high!.CopyStateFrom(_loadedHigh!);
            }
            else
            {
                _high!.LoadDict(_tmp, dictSize);
                if (_loadedHigh is null || _loadedHighLevel != level || _loadedHighFavor != favorDecSpeed)
                {
                    _loadedHigh = new Lz4HighEncoder(level, favorDecSpeed);
                    _loadedHighLevel = level;
                    _loadedHighFavor = favorDecSpeed;
                }

                _loadedHigh.CopyStateFrom(_high);
            }

            _loadedDictionary = dictionary;
            _loadedAt = _tmp;
        }

        // The header.
        byte* p = dst;
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(p, 4), Magic);
        p += 4;
        byte* headerStart = p;
        *p++ = (byte)((1 << 6)
            | (independent ? FlagIndependent : 0)
            | (blockChecksum ? FlagBlockChecksum : 0)
            | (contentSize > 0 ? FlagContentSize : 0)
            | (contentChecksum ? FlagContentChecksum : 0)
            | (dictionaryId > 0 ? FlagDictionaryId : 0));
        *p++ = (byte)(((int)blockSize & 7) << 4);
        if (contentSize > 0)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(p, 8), contentSize);
            p += 8;
        }

        if (dictionaryId > 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(p, 4), dictionaryId);
            p += 4;
        }

        *p = HeaderChecksum(new ReadOnlySpan<byte>(headerStart, (int)(p - headerStart)));
        p++;
        return (int)(p - dst);
    }

    /// <summary>The most <see cref="Update"/> writes for <paramref name="srcSize"/> bytes, the frame's end included: <c>LZ4F_compressBound</c>.</summary>
    public long UpdateBound(long srcSize)
    {
        long blockSize = _maxBlockSize;
        long blockCrc = _blockChecksum ? ChecksumSize : 0;
        long frameEnd = BlockHeaderSize + (_contentChecksum ? ChecksumSize : 0);
        if (_autoFlush)
        {
            long nbFullBlocks = srcSize / blockSize;
            long lastBlockSize = srcSize & (blockSize - 1);
            long nbBlocks = nbFullBlocks + (lastBlockSize > 0 ? 1 : 0);
            return ((BlockHeaderSize + blockCrc) * nbBlocks) + (blockSize * nbFullBlocks) + lastBlockSize + frameEnd + (srcSize == 0 ? 1 : 0);
        }

        long blocks = (srcSize / blockSize) + 1;
        return (blocks * (blockSize + BlockHeaderSize + blockCrc)) + BlockHeaderSize + ChecksumSize;
    }

    /// <summary>
    /// <c>LZ4F_st_update</c>: <paramref name="srcSize"/> bytes gathered or compressed into
    /// <paramref name="dst"/>; <paramref name="stableSrc"/> when the source stays until the frame ends,
    /// as for <c>LZ4F_compressFrame</c>; <paramref name="hashContent"/> unless the caller has the content
    /// checksum (<see cref="ContentHash"/>) computed elsewhere. The bytes written.
    /// </summary>
    public int Update(byte* dst, byte* src, int srcSize, bool stableSrc, bool hashContent = true)
    {
        int blockSize = _maxBlockSize;
        byte* srcPtr = src;
        byte* srcEnd = src + srcSize;
        byte* dstPtr = dst;
        Last last = Last.NotDone;

        // Complete the buffered block.
        if (_tmpInSize > 0)
        {
            int sizeToCopy = blockSize - _tmpInSize;
            if (sizeToCopy > srcSize)
            {
                Buffer.MemoryCopy(src, _tmp + _tmpIn + _tmpInSize, srcSize, srcSize);
                srcPtr = srcEnd;
                _tmpInSize += srcSize;
            }
            else
            {
                last = Last.FromTmp;
                Buffer.MemoryCopy(src, _tmp + _tmpIn + _tmpInSize, sizeToCopy, sizeToCopy);
                srcPtr += sizeToCopy;
                dstPtr += MakeBlock(dstPtr, _tmp + _tmpIn, blockSize);
                if (_linked)
                {
                    _tmpIn += blockSize;
                }

                _tmpInSize = 0;
            }
        }

        // Whole blocks; with autoFlush, the rest too.
        {
            int remaining = (int)(srcEnd - srcPtr);
            int toCompress = _autoFlush ? remaining : remaining - (remaining % blockSize);

            // autoFlush, linked blocks, an unstable input under 64 KiB: compressed from the buffer, right
            // after the history, which stays whole, rather than from the source, where it would become
            // the next blocks' only history.
            bool viaTmp = _autoFlush && _linked && !stableSrc && toCompress > 0 && toCompress < Kb64;
            if (viaTmp)
            {
                if (_tmpIn + toCompress > _tmpBuffCapacity)
                {
                    LocalSaveDict();
                }

                Buffer.MemoryCopy(srcPtr, _tmp + _tmpIn, toCompress, toCompress);
                last = Last.FromTmp;
                dstPtr += MakeBlock(dstPtr, _tmp + _tmpIn, toCompress);
                srcPtr += toCompress;
                _tmpIn += toCompress;
            }
            else if (toCompress > 0)
            {
                last = Last.FromSrc;
                byte* end = srcPtr + toCompress;
                while (srcPtr < end)
                {
                    int bSize = (int)Math.Min(blockSize, end - srcPtr);
                    dstPtr += MakeBlock(dstPtr, srcPtr, bSize);
                    srcPtr += bSize;
                }
            }
        }

        // The history kept in the buffer when it lies in the source.
        if (_linked && last == Last.FromSrc)
        {
            if (stableSrc)
            {
                _tmpIn = 0;
            }
            else
            {
                LocalSaveDict();
            }
        }

        // Room for the next block.
        if (!_autoFlush && _tmpIn + blockSize > _tmpBuffCapacity)
        {
            LocalSaveDict();
        }

        // The rest, under a block, buffered.
        if (srcPtr < srcEnd)
        {
            int sizeToCopy = (int)(srcEnd - srcPtr);
            Buffer.MemoryCopy(srcPtr, _tmp + _tmpIn, sizeToCopy, sizeToCopy);
            _tmpInSize = sizeToCopy;
        }

        if (_contentChecksum && hashContent)
        {
            _hash.Append(new ReadOnlySpan<byte>(src, srcSize));
        }

        _totalIn += (ulong)srcSize;
        GC.KeepAlive(this);
        return (int)(dstPtr - dst);
    }

    /// <summary>
    /// Independent blocks alone: the <paramref name="count"/> bytes at <paramref name="src"/>, whole blocks
    /// but the frame's last, compressed as <see cref="Update"/> compresses them, by this writer for its own
    /// frame or for another's begun with the same preferences, whose they are to count
    /// (<see cref="Took"/>). The bytes written.
    /// </summary>
    public int CompressBlocks(byte* dst, byte* src, int count)
    {
        Debug.Assert(!_linked && _tmpInSize == 0, "blocks that need nothing before them");
        byte* p = dst;
        for (int offset = 0, size; offset < count; offset += size)
        {
            size = Math.Min(_maxBlockSize, count - offset);
            p += MakeBlock(p, src + offset, size);
        }

        GC.KeepAlive(this);
        return (int)(p - dst);
    }

    /// <summary>Counts <paramref name="count"/> bytes of content whose blocks <see cref="CompressBlocks"/> made, here or elsewhere.</summary>
    public void Took(int count) => _totalIn += (ulong)count;

    /// <summary><c>LZ4F_flushBlock</c>: the buffered input compressed. The bytes written.</summary>
    public int Flush(byte* dst)
    {
        if (_tmpInSize == 0)
        {
            return 0;
        }

        int written = MakeBlock(dst, _tmp + _tmpIn, _tmpInSize);
        if (_linked)
        {
            _tmpIn += _tmpInSize;
        }

        _tmpInSize = 0;
        if (_tmpIn + _maxBlockSize > _tmpBuffCapacity)
        {
            LocalSaveDict();
        }

        GC.KeepAlive(this);
        return written;
    }

    /// <summary>
    /// <c>LZ4F_compressEnd</c>: the buffered input, the end mark and the content checksum. The bytes
    /// written, or -1 when the content is not the size the header declares (<c>frameSize_wrong</c>).
    /// </summary>
    public int End(byte* dst)
    {
        if (_contentSize != 0 && _contentSize != _totalIn)
        {
            return -1;
        }

        int written = Flush(dst);
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(dst + written, 4), 0);
        written += 4;
        if (_contentChecksum)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(dst + written, 4), _hash.GetCurrentHashAsUInt32());
            written += 4;
        }

        return written;
    }

    private enum Last
    {
        NotDone,
        FromTmp,
        FromSrc,
    }

    /// <summary><c>LZ4F_localSaveDict</c>: up to 64 KiB of history moved to the buffer's start, the input after it.</summary>
    private void LocalSaveDict()
    {
        int dictSize = _level < 2 ? _fast!.SaveDict(_tmp, Kb64) : _high!.SaveDict(_tmp, Kb64);
        _tmpIn = dictSize;

        // The history moved over the dictionary at the buffer's start.
        _tmpDictionary = null;
    }

    /// <summary>
    /// <c>LZ4F_makeBlock</c>: the block compressed into <paramref name="srcSize"/> - 1 bytes at most,
    /// else stored as it is; its header, and its checksum. The bytes written.
    /// </summary>
    private int MakeBlock(byte* dst, byte* src, int srcSize)
    {
        int cCapacity = srcSize > 1 ? srcSize - 1 : 1;
        int cSize = Compress(src, dst + BlockHeaderSize, srcSize, cCapacity);
        if (cSize == 0 || cSize >= srcSize)
        {
            cSize = srcSize;
            BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(dst, 4), (uint)cSize | UncompressedFlag);
            Buffer.MemoryCopy(src, dst + BlockHeaderSize, srcSize, srcSize);
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(dst, 4), (uint)cSize);
        }

        if (_blockChecksum)
        {
            uint crc = Xxh32.HashToUInt32(new ReadOnlySpan<byte>(dst + BlockHeaderSize, cSize));
            BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(dst + BlockHeaderSize + cSize, 4), crc);
        }

        return BlockHeaderSize + cSize + (_blockChecksum ? ChecksumSize : 0);
    }

    /// <summary><c>LZ4F_selectCompression</c>'s function, called: the bytes written, or 0 when they do not fit.</summary>
    private int Compress(byte* src, byte* dst, int srcSize, int dstCapacity)
    {
        if (_level < 2)
        {
            int acceleration = _level >= 0 ? 1 : _level < 1 - AccelerationMax ? AccelerationMax : -_level + 1;
            if (_fromCleared)
            {
                return _fast!.CompressFromCleared(src, srcSize, dst, dstCapacity, acceleration);
            }

            if (_linked)
            {
                return _fast!.CompressContinue(src, srcSize, dst, dstCapacity, acceleration);
            }

            if (_hasCdict)
            {
                // LZ4F_compressBlock with a dictionary: a fresh stream, the dictionary attached.
                _fast!.ResetFast();
                _fast.AttachDictionary(_cdictFast);
                return _fast.CompressContinue(src, srcSize, dst, dstCapacity, acceleration);
            }

            return _fast!.CompressFastReset(src, srcSize, dst, dstCapacity, acceleration);
        }

        if (_linked)
        {
            return _high!.CompressContinue(src, srcSize, dst, dstCapacity);
        }

        if (_hasCdict)
        {
            _high!.ResetFast();
            _high.AttachDictionary(_cdictHigh);
            return _high.CompressContinue(src, srcSize, dst, dstCapacity);
        }

        return _high!.Compress(src, srcSize, dst, dstCapacity);
    }

    /// <summary><c>LZ4F_optimalBSID</c>: the smallest block size up to the one asked for that holds the whole input.</summary>
    public static Lz4BlockSize OptimalBlockSize(Lz4BlockSize requested, long srcSize)
    {
        Lz4BlockSize proposed = Lz4BlockSize.Max64KB;
        long maxBlockSize = Kb64;
        while (requested > proposed)
        {
            if (srcSize <= maxBlockSize)
            {
                return proposed;
            }

            proposed++;
            maxBlockSize <<= 2;
        }

        return requested;
    }

    /// <summary><c>LZ4F_compressFrameBound</c>: the largest frame of <paramref name="srcSize"/> bytes, one-shot.</summary>
    /// <remarks>In <see cref="Int128"/>: past <see cref="long.MaxValue"/>, the caller refuses the length.</remarks>
    public static Int128 FrameBound(long srcSize, Lz4BlockSize blockSize, bool blockChecksum, bool contentChecksum)
    {
        long size = BlockSize((int)blockSize);
        long nbFullBlocks = srcSize / size;
        long lastBlockSize = srcSize & (size - 1);
        long nbBlocks = nbFullBlocks + (lastBlockSize > 0 ? 1 : 0);
        long blockCrc = blockChecksum ? ChecksumSize : 0;
        long frameEnd = BlockHeaderSize + (contentChecksum ? ChecksumSize : 0);
        return MaxHeaderSize + ((BlockHeaderSize + blockCrc) * (Int128)nbBlocks) + (size * (Int128)nbFullBlocks) + lastBlockSize + frameEnd;
    }

    /// <summary><paramref name="bound"/>, or the refusal of the length <paramref name="name"/> when it exceeds <see cref="long.MaxValue"/>.</summary>
    public static long Bounded(Int128 bound, long length, string name) => bound <= long.MaxValue
        ? (long)bound
        : throw new ArgumentOutOfRangeException(name, length, "The bound exceeds the largest length.");

    /// <summary>The memory the writer holds on to, roughly: its input buffer, its compressors' tables, its dictionary.</summary>
    public long RetainedBytes =>
        _tmpBuff.Length + _cdictBuffer.Length
        + ((_fast is null ? 0 : 1) + (_cdictFast is null ? 0 : 1) + (_loadedFast is null ? 0 : 1)) * (16L << 10)
        + ((_high is null ? 0 : 1) + (_cdictHigh is null ? 0 : 1) + (_loadedHigh is null ? 0 : 1)) * (256L << 10);

    /// <summary>
    /// Forgets the compressor's state, as a fresh context: what <c>LZ4F_compressFrame</c> starts from,
    /// with a context of its own each time. <paramref name="smallBlock"/>: the frame's content is one
    /// block under 64 KiB plus 11 bytes, which <see cref="Lz4FastStream.CompressFromCleared"/> compresses
    /// as from a cleared table at the fast levels.
    /// </summary>
    public void Fresh(bool smallBlock = false)
    {
        // The fast state's table decides the bytes of small independent blocks: cleared. The high
        // compression state's positions are left out of reach by each frame: kept, tables and all.
        _holdsFast = false;
        _tmpBuffCapacity = 0;
        _freshSmall = smallBlock;
    }
}
