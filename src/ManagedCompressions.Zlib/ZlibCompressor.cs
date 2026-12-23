using System;
using System.Buffers;
using ManagedCompressions.Internal;
using ManagedCompressions.Zlib.Internal;

namespace ManagedCompressions.Zlib;

/// <summary>
/// Compresses into raw DEFLATE (RFC 1951), zlib (RFC 1950) or gzip (RFC 1952) streams in fully managed
/// code. Every stream it writes is one that zlib, zlib-ng and .NET's decoders read back.
/// </summary>
/// <remarks>
/// <para>
/// An instance keeps its tables and buffers from one call to the next, and compresses each stream as a
/// new instance would: the same bytes, whatever it compressed before. It is not thread-safe: use one per
/// thread.
/// </para>
/// <para>
/// The streams are its own, not zlib's bytes: its levels trade speed for size as zlib's do, with
/// comparable ratios. A gzip header holds no name, no time and the operating system "unknown" (255), so
/// that the bytes do not depend on the machine.
/// </para>
/// </remarks>
public sealed partial class ZlibCompressor
{
    /// <summary>The lowest level: stored, uncompressed.</summary>
    public const int MinLevel = 0;

    /// <summary>The highest level: the densest.</summary>
    public const int MaxLevel = 9;

    /// <summary>zlib's and .NET's default level.</summary>
    public const int DefaultLevel = 6;

    /// <summary>The smallest window: 256 bytes.</summary>
    public const int MinWindowLog = 8;

    /// <summary>The largest window of RFC 1951: 32 KiB.</summary>
    public const int MaxWindowLog = 15;

    /// <summary>The default window: the largest.</summary>
    public const int DefaultWindowLog = 15;

    private readonly CompressEngine _engine;

    /// <summary>Creates a compressor.</summary>
    /// <param name="level">From <see cref="MinLevel"/> to <see cref="MaxLevel"/>.</param>
    /// <param name="format">The container the streams come in.</param>
    /// <param name="windowLog">The window, as a power of two, from <see cref="MinWindowLog"/> to <see cref="MaxWindowLog"/>.</param>
    /// <param name="strategy">How the matches are searched for, and the blocks coded.</param>
    /// <exception cref="ArgumentOutOfRangeException">A parameter is out of its range.</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public ZlibCompressor(int level = DefaultLevel, ZlibFormat format = ZlibFormat.Zlib, int windowLog = DefaultWindowLog, ZlibStrategy strategy = ZlibStrategy.Default)
        : this(new ZlibCompressionOptions { Level = level, WindowLog = windowLog, Strategy = strategy }, format)
    {
    }

    /// <summary>Creates a compressor with all of its parameters.</summary>
    /// <param name="options">The level, window, memory level and strategy.</param>
    /// <param name="format">The container the streams come in.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="format"/> is not a <see cref="ZlibFormat"/>.</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public ZlibCompressor(ZlibCompressionOptions options, ZlibFormat format = ZlibFormat.Zlib)
    {
        Platform.Require();
        ArgumentNullException.ThrowIfNull(options);
        if ((uint)format > (uint)ZlibFormat.Gzip)
        {
            throw new ArgumentOutOfRangeException(nameof(format), format, "Not a ZlibFormat.");
        }

        _engine = new CompressEngine(options, format);
    }

    /// <summary>The container the streams come in.</summary>
    public ZlibFormat Format => _engine.Format;

    /// <summary>The level, from <see cref="MinLevel"/> to <see cref="MaxLevel"/>.</summary>
    public int Level => _engine.Level;

    /// <summary>The window, as a power of two.</summary>
    public int WindowLog => _engine.WindowLog;

    /// <summary>The memory level, from 1 to 9: <see cref="ZlibCompressionOptions.MemoryLevel"/>.</summary>
    public int MemoryLevel => _engine.MemoryLevel;

    /// <summary>How the matches are searched for, and the blocks coded.</summary>
    public ZlibStrategy Strategy => _engine.Strategy;

    /// <summary>
    /// The largest stream a source of <paramref name="sourceLength"/> bytes compresses to, whatever the
    /// parameters: the source, 5 bytes for each block of stored bytes, and the wrapper.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sourceLength"/> is negative, or the bound too large for a span.</exception>
    public static int GetMaxCompressedLength(int sourceLength, ZlibFormat format = ZlibFormat.Zlib)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sourceLength);
        long length = MaxCompressedLength(sourceLength, format);
        if (length > Array.MaxLength)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceLength), sourceLength, "The bound exceeds the largest array.");
        }

        return (int)length;
    }

    /// <summary>
    /// Each block is written in its shortest form, never longer than its bytes stored: the bytes, 5 more
    /// for each stored block of 65,535 bytes at most, a block every <see cref="CompressEngine.BlockSymbols"/>
    /// symbols at least, which cover as many bytes at least; 16 bytes for the last block, the padding of
    /// the last byte and an empty stream; the wrapper's header and trailer.
    /// </summary>
    internal static long MaxCompressedLength(long sourceLength, ZlibFormat format) =>
        sourceLength + (sourceLength >> 11) + 16 + format switch
        {
            ZlibFormat.Zlib => 2 + 4,
            ZlibFormat.Gzip => 10 + 8,
            _ => 0,
        };

    /// <summary>Compresses <paramref name="source"/> into one stream at the start of <paramref name="destination"/>.</summary>
    /// <param name="source">The content.</param>
    /// <param name="destination">Where the stream is written.</param>
    /// <param name="bytesConsumed">The size of the source, once compressed; otherwise 0.</param>
    /// <param name="bytesWritten">The size of the stream, once written; otherwise 0.</param>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> once the stream is written;
    /// <see cref="OperationStatus.DestinationTooSmall"/> when it does not fit, which a destination of
    /// <see cref="GetMaxCompressedLength"/> bytes rules out: what the destination holds then is no stream.
    /// </returns>
    public OperationStatus Compress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten)
    {
        int written = _engine.CompressAll(source, destination);
        if (written < 0)
        {
            bytesConsumed = 0;
            bytesWritten = 0;
            return OperationStatus.DestinationTooSmall;
        }

        bytesConsumed = source.Length;
        bytesWritten = written;
        return OperationStatus.Done;
    }

    /// <summary>
    /// Compresses <paramref name="source"/> into one stream at the start of <paramref name="destination"/>,
    /// as .NET 11's <c>TryCompress</c>: false when it does not fit.
    /// </summary>
    public bool TryCompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten) =>
        Compress(source, destination, out _, out bytesWritten) == OperationStatus.Done;
}
