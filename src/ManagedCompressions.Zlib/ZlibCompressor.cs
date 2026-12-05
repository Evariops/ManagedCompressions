using System;
using System.Buffers;
using System.Runtime.InteropServices;
using ManagedCompressions.Internal;
using ManagedCompressions.Zlib.Internal;

namespace ManagedCompressions.Zlib;

/// <summary>
/// Compresses into raw DEFLATE (RFC 1951), zlib (RFC 1950) or gzip (RFC 1952) streams in fully managed
/// code, writing the bytes zlib-ng 2.2.5 writes, the zlib .NET ships: those of .NET 11's
/// <c>DeflateEncoder.TryCompress</c>, <c>ZLibEncoder.TryCompress</c> and <c>GZipEncoder.TryCompress</c>,
/// at every level, window, memory level and strategy.
/// </summary>
/// <remarks>
/// <para>
/// An instance keeps its window, tables and buffers from one call to the next, where zlib-ng allocates
/// them for every stream, and compresses each stream as a new zlib-ng stream would. It is not
/// thread-safe: use one per thread.
/// </para>
/// <para>
/// The gzip header's OS byte is zlib-ng's on the platform the code runs on, as with .NET: 10 (NTFS) on
/// Windows, 19 on Apple's systems, 3 (Unix) elsewhere.
/// </para>
/// </remarks>
public sealed unsafe class ZlibCompressor
{
    /// <summary>The lowest level: stored, uncompressed.</summary>
    public const int MinLevel = 0;

    /// <summary>The highest level: the densest.</summary>
    public const int MaxLevel = 9;

    /// <summary>zlib's and .NET's default level.</summary>
    public const int DefaultLevel = 6;

    /// <summary>The smallest window, 256 bytes, which zlib-ng raises to 512.</summary>
    public const int MinWindowLog = 8;

    /// <summary>The largest window of RFC 1951: 32 KiB.</summary>
    public const int MaxWindowLog = 15;

    /// <summary>The default window: the largest.</summary>
    public const int DefaultWindowLog = 15;

    private readonly Deflater _deflater;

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

    /// <summary>Creates a compressor with all of zlib's parameters.</summary>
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

        Format = format;
        Level = options.Level;
        WindowLog = options.WindowLog;
        MemoryLevel = options.EffectiveMemoryLevel;
        Strategy = options.Strategy;
        _deflater = CreateDeflater(Level, WindowLog, MemoryLevel, Strategy, format);
    }

    /// <summary>The container the streams come in.</summary>
    public ZlibFormat Format { get; }

    /// <summary>The level, from <see cref="MinLevel"/> to <see cref="MaxLevel"/>.</summary>
    public int Level { get; }

    /// <summary>The window, as a power of two, as given.</summary>
    public int WindowLog { get; }

    /// <summary>zlib's <c>memLevel</c>, from 1 to 9.</summary>
    public int MemoryLevel { get; }

    /// <summary>How the matches are searched for, and the blocks coded.</summary>
    public ZlibStrategy Strategy { get; }

    /// <summary>
    /// The largest stream a source of <paramref name="sourceLength"/> bytes compresses to, at any level
    /// and window: .NET 11's <c>GetMaxCompressedLength</c> of the format's encoder.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sourceLength"/> is negative, or the bound too large for a span.</exception>
    public static int GetMaxCompressedLength(int sourceLength, ZlibFormat format = ZlibFormat.Zlib)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sourceLength);
        long length = MaxCompressedLength(sourceLength, format);
        if (length > Array.MaxLength)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceLength), sourceLength, "the bound exceeds the largest array");
        }

        return (int)length;
    }

    /// <summary>
    /// The bound of .NET's encoders: the larger of zlib-ng's <c>deflateBound</c> for compressed blocks and
    /// for stored blocks, with zlib's header and trailer; 12 bytes more for gzip's.
    /// </summary>
    internal static long MaxCompressedLength(long sourceLength, ZlibFormat format)
    {
        ulong n = (ulong)sourceLength;
        ulong compressed = n + ((n + 7) >> 3) + ((n + 63) >> 6) + 5;
        ulong stored = n + (n >> 5) + (n >> 7) + (n >> 11) + 7;
        return (long)(Math.Max(compressed, stored) + 6 + (format == ZlibFormat.Gzip ? 12u : 0u));
    }

    /// <summary>
    /// Compresses <paramref name="source"/> into one stream at the start of <paramref name="destination"/>:
    /// zlib-ng's <c>deflate(Z_FINISH)</c>, called once on a new stream with both whole.
    /// </summary>
    /// <param name="source">The content.</param>
    /// <param name="destination">Where the stream is written.</param>
    /// <param name="bytesConsumed">The size of the source, once compressed; otherwise 0.</param>
    /// <param name="bytesWritten">The size of the stream, once written; otherwise 0.</param>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> once the stream is written;
    /// <see cref="OperationStatus.DestinationTooSmall"/> when it does not fit, which a destination of
    /// <see cref="GetMaxCompressedLength"/> bytes rules out: what the destination holds then is no stream.
    /// </returns>
    /// <remarks>
    /// At level 0 the stored blocks are as long as the destination allows: the bytes depend on its size,
    /// as zlib-ng's do.
    /// </remarks>
    public OperationStatus Compress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten)
    {
        bytesConsumed = 0;
        bytesWritten = 0;
        if (destination.IsEmpty)
        {
            return OperationStatus.DestinationTooSmall;
        }

        int result;
        uint left;
        fixed (byte* src = &MemoryMarshal.GetReference(source))
        fixed (byte* dst = &MemoryMarshal.GetReference(destination))
        {
            Deflater deflater = _deflater;
            deflater.ResetAsNew();
            deflater.NextIn = src;
            deflater.AvailIn = (uint)source.Length;
            deflater.NextOut = dst;
            deflater.AvailOut = (uint)destination.Length;
            result = deflater.Deflate(Deflater.Finish);
            left = deflater.AvailOut;
            deflater.NextIn = null;
            deflater.NextOut = null;
        }

        if (result != Deflater.StreamEnd)
        {
            return OperationStatus.DestinationTooSmall;
        }

        bytesConsumed = source.Length;
        bytesWritten = destination.Length - (int)left;
        return OperationStatus.Done;
    }

    /// <summary>
    /// Compresses <paramref name="source"/> into one stream at the start of <paramref name="destination"/>,
    /// as .NET 11's <c>TryCompress</c> does: false when it does not fit.
    /// </summary>
    public bool TryCompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten) =>
        Compress(source, destination, out _, out bytesWritten) == OperationStatus.Done;

    /// <summary>The deflater of the parameters: zlib-ng's <c>windowBits</c> and wrapper.</summary>
    internal static Deflater CreateDeflater(int level, int windowLog, int memoryLevel, ZlibStrategy strategy, ZlibFormat format)
    {
        int wrap = format switch
        {
            ZlibFormat.Deflate => 0,
            ZlibFormat.Zlib => 1,
            _ => 2,
        };
        return new Deflater(level, Math.Max(windowLog, 9), wrap, memoryLevel, (int)strategy);
    }
}
