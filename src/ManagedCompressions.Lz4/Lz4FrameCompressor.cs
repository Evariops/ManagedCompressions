using System;
using ManagedCompressions.Internal;
using ManagedCompressions.Lz4.Internal;

namespace ManagedCompressions.Lz4;

/// <summary>
/// Compresses a whole content into one LZ4 frame: the bytes lz4 1.11.1's <c>LZ4F_compressFrame</c>
/// writes, which picks the smallest block size that holds the content (up to the one asked for), makes
/// a single block independent, and compresses every block at once.
/// </summary>
/// <remarks>
/// A compressor keeps its tables and buffers from call to call, and starts each frame from a cleared
/// state, as <c>LZ4F_compressFrame</c> starts from a context of its own. It is not thread-safe. Once
/// warm, it allocates nothing.
/// </remarks>
public sealed unsafe class Lz4FrameCompressor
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
        _dictionary = options.Dictionary.ToArray();
        _options.Dictionary = default;
    }

    /// <summary>The largest frame a content of <paramref name="length"/> bytes makes: <c>LZ4F_compressFrameBound</c>.</summary>
    public long GetMaxCompressedLength(long length) => Lz4Frame.GetMaxCompressedLength(length, _options);

    /// <summary>Compresses <paramref name="source"/> into a frame at the start of <paramref name="destination"/>; the frame's length.</summary>
    /// <exception cref="ArgumentException">The frame does not fit in <paramref name="destination"/>.</exception>
    public int Compress(ReadOnlySpan<byte> source, Span<byte> destination) =>
        TryCompress(source, destination, out int written)
            ? written
            : throw new ArgumentException("The destination is too small for the frame: see GetMaxCompressedLength.", nameof(destination));

    /// <summary>Compresses <paramref name="source"/> into a frame at the start of <paramref name="destination"/>; false when it does not fit.</summary>
    public bool TryCompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
    {
        // LZ4F_compressFrame's preferences.
        Lz4FrameCompressionOptions o = _options;
        Lz4BlockSize blockSize = Lz4FrameWriter.OptimalBlockSize(o.BlockSize, source.Length);
        bool independent = o.IndependentBlocks || source.Length <= (1L << (8 + (2 * (int)blockSize)));
        long bound = Lz4FrameWriter.FrameBound(source.Length, blockSize, o.BlockChecksum, o.ContentChecksum);
        bool direct = destination.Length >= bound;
        if (!direct && _buffer.Length < bound)
        {
            _buffer = GC.AllocateUninitializedArray<byte>((int)Math.Min(bound, Array.MaxLength));
        }

        int written;
        fixed (byte* src = source)
        fixed (byte* dst0 = destination)
        fixed (byte* buffer = _buffer)
        {
            byte* dst = direct ? dst0 : buffer;
            _writer.Fresh(smallBlock: source.Length <= 64 * 1024);
            byte* p = dst;
            p += _writer.Begin(p, o.Level, blockSize, independent, o.BlockChecksum, o.ContentChecksum, autoFlush: true, o.FavorDecompressionSpeed, o.WriteContentSize ? (ulong)source.Length : 0, o.DictionaryId, _dictionary);
            if (!source.IsEmpty)
            {
                int degree = o.MaxDegreeOfParallelism > 0 ? o.MaxDegreeOfParallelism : Environment.ProcessorCount;
                bool parallelHash = o.ContentChecksum && degree > 1 && source.Length >= ParallelHashMin;
                if (parallelHash)
                {
                    // The whole content hashed on another thread while its blocks compress here.
                    ParallelContentHash helper = _parallelHash ??= new ParallelContentHash();
                    helper.Start(_writer.ContentHash, src);
                    helper.Publish(source.Length);
                }

                try
                {
                    p += _writer.Update(p, src, source.Length, stableSrc: true, hashContent: !parallelHash);
                }
                finally
                {
                    if (parallelHash)
                    {
                        _parallelHash!.Complete();
                    }
                }
            }

            p += _writer.End(p);
            written = (int)(p - dst);
        }

        GC.KeepAlive(this);
        if (direct)
        {
            bytesWritten = written;
            return true;
        }

        if (written > destination.Length)
        {
            bytesWritten = 0;
            return false;
        }

        _buffer.AsSpan(0, written).CopyTo(destination);
        bytesWritten = written;
        return true;
    }
}
