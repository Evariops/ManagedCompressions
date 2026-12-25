using System;
using System.Diagnostics;
using ManagedCompressions.Internal;
using ManagedCompressions.Lz4.Internal;

namespace ManagedCompressions.Lz4;

/// <summary>
/// Compresses a whole content into one LZ4 frame: the bytes lz4 1.12.0's <c>LZ4F_compressFrame</c>
/// writes, which picks the smallest block size that holds the content (up to the one asked for), makes
/// a single block independent, and compresses every block at once.
/// </summary>
/// <remarks>
/// A compressor keeps its tables and buffers from call to call, and starts each frame from a cleared
/// state, as <c>LZ4F_compressFrame</c> starts from a context of its own. It is not thread-safe. Once
/// warm, it allocates nothing.
/// </remarks>
public sealed unsafe partial class Lz4FrameCompressor
{
    private readonly Lz4FrameCompressionOptions _options;
    private readonly byte[] _dictionary;
    private readonly Lz4FrameWriter _writer = new();
    private byte[] _buffer = [];

    /// <summary>The content checksum on a thread of the pool (<see cref="Lz4FrameCompressionOptions.MaxDegreeOfParallelism"/>); made by the first frame that uses it.</summary>
    private ParallelContentHash? _parallelHash;

    /// <summary>The least content whose checksum goes to another thread: below, handing the work over costs more than the hash.</summary>
    private const int ParallelHashMin = 4 << 20;

    /// <summary>Creates a compressor at <paramref name="level"/>, lz4frame's other preferences at their defaults.</summary>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public Lz4FrameCompressor(int level = 0)
        : this(new Lz4FrameCompressionOptions { Level = level })
    {
    }

    /// <summary>Creates a compressor with <paramref name="options"/>, read once: later changes to them do not reach it.</summary>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public Lz4FrameCompressor(Lz4FrameCompressionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Platform.Require();
        _options = options.Clone();
        _dictionary = Lz4FrameWriter.DictionaryTail(options.Dictionary);
        _options.Dictionary = default;
    }

    /// <summary>The largest frame a content of <paramref name="length"/> bytes makes: <c>LZ4F_compressFrameBound</c>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative, or its bound exceeds <see cref="long.MaxValue"/>.</exception>
    public long GetMaxCompressedLength(long length) => Lz4Frame.GetMaxCompressedLength(length, _options);

    /// <summary>Compresses <paramref name="source"/> into a frame at the start of <paramref name="destination"/>; the frame's length.</summary>
    /// <exception cref="ArgumentException">The frame does not fit in <paramref name="destination"/>.</exception>
    public int Compress(ReadOnlySpan<byte> source, Span<byte> destination) =>
        TryCompress(source, destination, out int written)
            ? written
            : throw new ArgumentException("The destination is too small for the frame: see GetMaxCompressedLength.", nameof(destination));

    /// <summary>Compresses <paramref name="source"/> into a frame at the start of <paramref name="destination"/>; false when it does not fit.</summary>
    /// <remarks>
    /// Into a destination of <see cref="GetMaxCompressedLength"/> or more, the frame is written in place,
    /// in one pass, its independent blocks on several threads if the options say so. Into less, it is
    /// written a piece at a time (its header, each block, its end), each in place while the room left
    /// holds the most it can take, else into a buffer of one block, copied over when it fits: the same
    /// bytes, and false at the first piece that does not fit, the pieces before it left in the
    /// destination. Either way the compressor holds no more than a block's worth.
    /// </remarks>
    public bool TryCompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
    {
        // LZ4F_compressFrame's preferences.
        Lz4FrameCompressionOptions o = _options;
        Lz4BlockSize blockSize = Lz4FrameWriter.OptimalBlockSize(o.BlockSize, source.Length);
        bool independent = o.IndependentBlocks || source.Length <= (1L << (8 + (2 * (int)blockSize)));
        bool whole = destination.Length >= Lz4FrameWriter.FrameBound(source.Length, blockSize, o.BlockChecksum, o.ContentChecksum);
        int pieceBound = PieceBound(blockSize, o.BlockChecksum);
        if (!whole && _buffer.Length < pieceBound)
        {
            _buffer = GC.AllocateUninitializedArray<byte>(pieceBound);
        }

        int written = -1;
        fixed (byte* src = source)
        fixed (byte* dst = destination)
        fixed (byte* buffer = _buffer)
        {
            _writer.Fresh(smallBlock: source.Length <= 64 * 1024);
            int degree = o.MaxDegreeOfParallelism > 0 ? o.MaxDegreeOfParallelism : Environment.ProcessorCount;
            int helpers = whole && independent ? Helpers(source.Length, blockSize, degree) : 0;
            bool parallelHash = o.ContentChecksum && degree > 1 && (source.Length >= ParallelHashMin || helpers > 0);
            try
            {
                written = whole
                    ? WriteWhole(src, source.Length, dst, blockSize, independent, parallelHash, helpers)
                    : WriteInPieces(src, source.Length, dst, destination.Length, buffer, pieceBound, blockSize, independent, parallelHash);
            }
            finally
            {
                // A piece that did not fit, or an exception, before the frame's end: the helper, if it
                // started (not when the header did not fit), is done with the source before it is
                // unpinned, and stops there rather than hash for a frame that will not end the content
                // published whole at its start.
                if (_parallelHash is { Active: true })
                {
                    _parallelHash.Abandon();
                }
            }
        }

        GC.KeepAlive(this);
        bytesWritten = Math.Max(written, 0);
        return written >= 0;
    }

    /// <summary>The most a piece of the frame takes: a block of <paramref name="blockSize"/> stored, its header and checksum; more than the frame's header or end.</summary>
    private static int PieceBound(Lz4BlockSize blockSize, bool blockChecksum) =>
        Lz4FrameFormat.BlockHeaderSize + Lz4FrameFormat.BlockSize((int)blockSize) + Lz4FrameFormat.ChecksumSize + (blockChecksum ? Lz4FrameFormat.ChecksumSize : 0);

    /// <summary>
    /// The frame's header; the content hash reset. A helper hashing the content on another thread starts
    /// after it (<see cref="StartHash"/>): started before, what it hashed first would be reset away.
    /// </summary>
    private int Begin(byte* dst, int length, Lz4BlockSize blockSize, bool independent)
    {
        Debug.Assert(_parallelHash is not { Active: true }, "the content hash is reset under the helper appending to it");
        Lz4FrameCompressionOptions o = _options;
        return _writer.Begin(dst, o.Level, blockSize, independent, o.BlockChecksum, o.ContentChecksum, autoFlush: true, o.FavorDecompressionSpeed, o.WriteContentSize ? (ulong)length : 0, o.DictionaryId, _dictionary);
    }

    /// <summary>
    /// The frame in one pass into <paramref name="dst"/>, which holds its bound, its blocks compressed with
    /// <paramref name="helpers"/> other threads (<see cref="CompressOnThreads"/>); its length.
    /// </summary>
    private int WriteWhole(byte* src, int length, byte* dst, Lz4BlockSize blockSize, bool independent, bool parallelHash, int helpers)
    {
        byte* p = dst;
        p += Begin(p, length, blockSize, independent);
        if (parallelHash)
        {
            StartHash(src, length);
        }

        if (helpers > 0)
        {
            p += CompressOnThreads(src, length, p, blockSize, helpers);
        }
        else if (length > 0)
        {
            p += _writer.Update(p, src, length, stableSrc: true, hashContent: !parallelHash);
        }

        p += End(p, parallelHash);
        return (int)(p - dst);
    }

    /// <summary>
    /// The frame a piece at a time into the <paramref name="capacity"/> bytes at <paramref name="dst"/>,
    /// less than its bound: each piece in place while the room left holds <paramref name="pieceBound"/>,
    /// else into <paramref name="buffer"/>, which does, and copied over when it fits. Its length, or -1
    /// when it does not fit.
    /// </summary>
    /// <remarks>
    /// The writer compresses each call's input whole (autoFlush), so a block per call: its bytes are those
    /// of one call over the whole source, the history of linked blocks staying in the source, which is
    /// stable (stableSrc) as it is for <c>LZ4F_compressFrame</c>.
    /// </remarks>
    private int WriteInPieces(byte* src, int length, byte* dst, int capacity, byte* buffer, int pieceBound, Lz4BlockSize blockSize, bool independent, bool parallelHash)
    {
        int position = 0;
        bool inPlace = capacity - position >= pieceBound;
        if (!Place(inPlace, Begin(inPlace ? dst + position : buffer, length, blockSize, independent), dst, capacity, buffer, ref position))
        {
            return -1;
        }

        if (parallelHash)
        {
            StartHash(src, length);
        }

        // By the block taken, which ends the loop at the length exactly: a block's size past the last
        // offset of a source near Array.MaxLength would wrap around.
        int block = Lz4FrameFormat.BlockSize((int)blockSize);
        for (int offset = 0, count; offset < length; offset += count)
        {
            inPlace = capacity - position >= pieceBound;
            count = Math.Min(block, length - offset);
            if (!Place(inPlace, _writer.Update(inPlace ? dst + position : buffer, src + offset, count, stableSrc: true, hashContent: !parallelHash), dst, capacity, buffer, ref position))
            {
                return -1;
            }
        }

        inPlace = capacity - position >= pieceBound;
        return Place(inPlace, End(inPlace ? dst + position : buffer, parallelHash), dst, capacity, buffer, ref position) ? position : -1;
    }

    /// <summary>The whole content hashed on another thread while its blocks compress here, into the hash <see cref="Begin"/> has reset.</summary>
    private void StartHash(byte* src, int length)
    {
        ParallelContentHash helper = _parallelHash ??= new ParallelContentHash();
        helper.Start(_writer.ContentHash, src);
        helper.Publish(length);
    }

    /// <summary>The frame's end, its content checksum once the helper hashing it on another thread, if any, is done.</summary>
    private int End(byte* dst, bool parallelHash)
    {
        if (parallelHash)
        {
            _parallelHash!.Complete();
        }

        return _writer.End(dst);
    }

    /// <summary>A piece of <paramref name="count"/> bytes written in place, or in <paramref name="buffer"/> and copied over when it fits: whether it is in the destination.</summary>
    private static bool Place(bool inPlace, int count, byte* dst, int capacity, byte* buffer, ref int position)
    {
        if (!inPlace)
        {
            if (count > capacity - position)
            {
                return false;
            }

            Buffer.MemoryCopy(buffer, dst + position, capacity - position, count);
        }

        position += count;
        return true;
    }
}
