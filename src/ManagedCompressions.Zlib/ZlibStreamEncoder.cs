using System;
using System.Buffers;
using System.Runtime.InteropServices;
using ManagedCompressions.Internal;
using ManagedCompressions.Zlib.Internal;

namespace ManagedCompressions.Zlib;

/// <summary>
/// Compresses into a raw DEFLATE, zlib or gzip stream piece by piece, in fully managed code: the bytes
/// and statuses .NET 11's <c>DeflateEncoder</c>, <c>ZLibEncoder</c> and <c>GZipEncoder</c> give for the
/// same calls, those of zlib-ng 2.2.5's <c>deflate</c>.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Compress"/> is <c>deflate(Z_NO_FLUSH)</c>, or <c>deflate(Z_FINISH)</c> with
/// <c>isFinalBlock</c>: zlib-ng keeps input in its window and writes blocks as they fill, so a call may
/// take input and write nothing. <see cref="Flush"/> is <c>deflate(Z_SYNC_FLUSH)</c>: everything taken so
/// far is written, then an empty stored block that ends the stream so far on a byte boundary, so that a
/// decoder given the stream so far decodes all of the content so far.
/// </para>
/// <para>
/// An encoder keeps its window, tables and buffers from one stream to the next. After <see cref="Reset"/>,
/// it writes the bytes a new encoder writes, whatever the stream before held: what one stream compressed
/// has no bearing on the next. zlib-ng 2.2.5's <c>deflateReset</c>, which .NET 11's <c>Reset</c> calls,
/// keeps the stream before in its window, whose bytes past the end of the input its match search reads,
/// and at level 1 a block of the stream before left open: after a reset, .NET's encoders may write other
/// bytes than a new one, and so other sizes, which tell something of the stream before.
/// It is not thread-safe: use one per thread.
/// </para>
/// <para>
/// An empty span made with <c>default</c> is taken as an empty array is. .NET gives zlib-ng its null
/// pointer, which zlib-ng refuses: there, .NET's <c>Flush</c> throws where this one returns
/// <see cref="OperationStatus.DestinationTooSmall"/>.
/// </para>
/// </remarks>
public sealed unsafe class ZlibStreamEncoder
{
    private readonly Deflater _deflater;
    private bool _finished;

    /// <summary>Creates an encoder.</summary>
    /// <param name="level">From <see cref="ZlibCompressor.MinLevel"/> to <see cref="ZlibCompressor.MaxLevel"/>.</param>
    /// <param name="format">The container the stream comes in.</param>
    /// <param name="windowLog">The window, as a power of two, from <see cref="ZlibCompressor.MinWindowLog"/> to <see cref="ZlibCompressor.MaxWindowLog"/>.</param>
    /// <param name="strategy">How the matches are searched for, and the blocks coded.</param>
    /// <exception cref="ArgumentOutOfRangeException">A parameter is out of its range.</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public ZlibStreamEncoder(int level = ZlibCompressor.DefaultLevel, ZlibFormat format = ZlibFormat.Zlib, int windowLog = ZlibCompressor.DefaultWindowLog, ZlibStrategy strategy = ZlibStrategy.Default)
        : this(new ZlibCompressionOptions { Level = level, WindowLog = windowLog, Strategy = strategy }, format)
    {
    }

    /// <summary>Creates an encoder with all of zlib's parameters.</summary>
    /// <param name="options">The level, window, memory level and strategy.</param>
    /// <param name="format">The container the stream comes in.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="format"/> is not a <see cref="ZlibFormat"/>.</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public ZlibStreamEncoder(ZlibCompressionOptions options, ZlibFormat format = ZlibFormat.Zlib)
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
        _deflater = ZlibCompressor.CreateDeflater(Level, WindowLog, MemoryLevel, Strategy, format);
    }

    /// <summary>The container the stream comes in.</summary>
    public ZlibFormat Format { get; }

    /// <summary>The level, from <see cref="ZlibCompressor.MinLevel"/> to <see cref="ZlibCompressor.MaxLevel"/>.</summary>
    public int Level { get; }

    /// <summary>The window, as a power of two, as given.</summary>
    public int WindowLog { get; }

    /// <summary>zlib's <c>memLevel</c>, from 1 to 9.</summary>
    public int MemoryLevel { get; }

    /// <summary>How the matches are searched for, and the blocks coded.</summary>
    public ZlibStrategy Strategy { get; }

    /// <summary>Whether the stream is ended: a call with <c>isFinalBlock</c> has written all of it.</summary>
    public bool IsFinished => _finished;

    /// <summary>
    /// Starts a new stream with the same parameters, as a new encoder: zlib-ng's <c>deflateReset</c>, with
    /// the window of the stream before forgotten, which zlib-ng 2.2.5's keeps (see the remarks).
    /// </summary>
    public void Reset()
    {
        _deflater.ResetAsNew();
        _finished = false;
    }

    /// <summary>
    /// Compresses <paramref name="source"/> into <paramref name="destination"/>, as .NET 11's
    /// <c>DeflateEncoder.Compress</c> does: zlib-ng's <c>deflate</c>, once.
    /// </summary>
    /// <param name="source">The next piece of content.</param>
    /// <param name="destination">Where the stream's next bytes are written.</param>
    /// <param name="bytesConsumed">The bytes of the source taken.</param>
    /// <param name="bytesWritten">The bytes of the stream written.</param>
    /// <param name="isFinalBlock">Whether the source is the content's end: the stream is then ended.</param>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> once the source is taken, and with <paramref name="isFinalBlock"/>
    /// the stream ended; <see cref="OperationStatus.DestinationTooSmall"/> when the destination is full:
    /// call again with the rest of the source and more room. Once the stream is ended, a call does nothing
    /// and returns <see cref="OperationStatus.Done"/>.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// The stream is being ended, and <paramref name="isFinalBlock"/> is false: zlib-ng's stream error,
    /// on which .NET throws too.
    /// </exception>
    public OperationStatus Compress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten, bool isFinalBlock)
    {
        bytesConsumed = 0;
        bytesWritten = 0;
        if (_finished || (source.IsEmpty && !isFinalBlock))
        {
            return OperationStatus.Done;
        }

        if (destination.IsEmpty)
        {
            return OperationStatus.DestinationTooSmall;
        }

        int result = Deflate(source, destination, isFinalBlock ? Deflater.Finish : Deflater.NoFlush, out bytesConsumed, out bytesWritten);
        if (isFinalBlock && result == Deflater.StreamEnd)
        {
            _finished = true;
        }

        return result switch
        {
            Deflater.Ok when isFinalBlock => OperationStatus.DestinationTooSmall,
            Deflater.Ok => bytesConsumed == source.Length ? OperationStatus.Done : OperationStatus.DestinationTooSmall,
            Deflater.StreamEnd => OperationStatus.Done,
            Deflater.BufError => bytesWritten == destination.Length ? OperationStatus.DestinationTooSmall : OperationStatus.Done,
            _ => throw StreamError(),
        };
    }

    /// <summary>
    /// Writes everything taken so far, then an empty stored block that ends the stream so far on a byte
    /// boundary, as .NET 11's <c>DeflateEncoder.Flush</c> does: zlib-ng's <c>deflate(Z_SYNC_FLUSH)</c>.
    /// </summary>
    /// <returns>
    /// <see cref="OperationStatus.Done"/>, or <see cref="OperationStatus.DestinationTooSmall"/> when the
    /// destination is full: call again.
    /// </returns>
    /// <exception cref="InvalidOperationException">The stream is being ended: zlib-ng's stream error, on which .NET throws too.</exception>
    public OperationStatus Flush(Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        if (_finished)
        {
            return OperationStatus.Done;
        }

        // Into no room, zlib-ng refuses a flush while the stream is being ended before it reports the
        // room missing.
        int result = Deflate(default, destination, Deflater.SyncFlush, out _, out bytesWritten);
        return result switch
        {
            Deflater.Ok or Deflater.BufError => bytesWritten == destination.Length ? OperationStatus.DestinationTooSmall : OperationStatus.Done,
            Deflater.StreamEnd => OperationStatus.Done,
            _ => throw StreamError(),
        };
    }

    private int Deflate(ReadOnlySpan<byte> source, Span<byte> destination, int flush, out int bytesConsumed, out int bytesWritten)
    {
        int result;
        Deflater deflater = _deflater;

        // zlib-ng refuses a null output pointer, which an empty span made with default has: every empty
        // destination is given as an empty array's.
        byte none = 0;
        fixed (byte* src = &MemoryMarshal.GetReference(source))
        fixed (byte* dst = &MemoryMarshal.GetReference(destination))
        {
            deflater.NextIn = src;
            deflater.AvailIn = (uint)source.Length;
            deflater.NextOut = dst == null ? &none : dst;
            deflater.AvailOut = (uint)destination.Length;
            result = deflater.Deflate(flush);
            bytesConsumed = source.Length - (int)deflater.AvailIn;
            bytesWritten = destination.Length - (int)deflater.AvailOut;
            deflater.NextIn = null;
            deflater.NextOut = null;
            deflater.AvailIn = 0;
            deflater.AvailOut = 0;
        }

        return result;
    }

    private static InvalidOperationException StreamError() =>
        new("The stream is being ended: only Compress with isFinalBlock can go on (zlib-ng's stream error).");
}
