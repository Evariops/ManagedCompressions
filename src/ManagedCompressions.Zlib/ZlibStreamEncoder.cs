using System;
using System.Buffers;
using ManagedCompressions.Internal;
using ManagedCompressions.Zlib.Internal;

namespace ManagedCompressions.Zlib;

/// <summary>
/// Compresses into a raw DEFLATE (RFC 1951), zlib (RFC 1950) or gzip (RFC 1952) stream piece by piece, in
/// fully managed code, as .NET 11's <c>DeflateEncoder</c>, <c>ZLibEncoder</c> and <c>GZipEncoder</c> are
/// called: the statuses they return, and a stream that zlib, zlib-ng and .NET read back.
/// </summary>
/// <remarks>
/// <para>
/// The encoder takes the input into a buffer of twice its window, and searches it once the buffer is
/// full, so that the stream does not depend on how the calls cut the content; <see cref="Flush"/> and the
/// final call search what is left. The compressed bytes are handed out as the destinations take them.
/// </para>
/// <para>
/// An encoder keeps its tables and buffers from one stream to the next, after <see cref="Reset"/>, which
/// forgets the stream before: the next stream is the one a new encoder writes. It holds about 580 KiB
/// with the default level, window and memory level. It is not thread-safe: use one per thread.
/// </para>
/// </remarks>
public sealed class ZlibStreamEncoder : IPooledCodec
{
    private readonly CompressEngine _engine;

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

    /// <summary>Creates an encoder with all of its parameters.</summary>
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

        _engine = new CompressEngine(options, format);
        _engine.ResetStream();
    }

    /// <summary>The container the stream comes in.</summary>
    public ZlibFormat Format => _engine.Format;

    /// <summary>For the tests: the engine, its pending buffer's high-water mark in it.</summary>
    internal CompressEngine Engine => _engine;

    /// <summary>The level, from <see cref="ZlibCompressor.MinLevel"/> to <see cref="ZlibCompressor.MaxLevel"/>.</summary>
    public int Level => _engine.Level;

    /// <summary>The window, as a power of two.</summary>
    public int WindowLog => _engine.WindowLog;

    /// <summary>The memory level, from 1 to 9: <see cref="ZlibCompressionOptions.MemoryLevel"/>.</summary>
    public int MemoryLevel => _engine.MemoryLevel;

    /// <summary>How the matches are searched for, and the blocks coded.</summary>
    public ZlibStrategy Strategy => _engine.Strategy;

    /// <summary>Whether the stream has ended: the final call returned, its trailer written or pending.</summary>
    public bool IsFinished => _engine.StreamEnded;

    /// <summary>Forgets the stream, ended or not: the next call begins a new one, which a new encoder would write.</summary>
    public void Reset() => _engine.ResetStream();

    /// <summary>Compresses the next piece of the stream.</summary>
    /// <param name="source">The next bytes of the content.</param>
    /// <param name="destination">Where the compressed bytes go.</param>
    /// <param name="bytesConsumed">The bytes of <paramref name="source"/> taken.</param>
    /// <param name="bytesWritten">The compressed bytes written.</param>
    /// <param name="isFinalBlock">Whether <paramref name="source"/> ends the content: the stream is then written to its end.</param>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> when the source is taken whole, and with
    /// <paramref name="isFinalBlock"/> the stream written to its end; <see cref="OperationStatus.DestinationTooSmall"/>
    /// when the destination filled first: call again with the rest of the source.
    /// </returns>
    /// <exception cref="InvalidOperationException">The stream has ended and <paramref name="source"/> is not empty: <see cref="Reset"/> first.</exception>
    public OperationStatus Compress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten, bool isFinalBlock) =>
        _engine.Encode(source, destination, out bytesConsumed, out bytesWritten, isFinalBlock ? CompressEngine.Action.Finish : CompressEngine.Action.Run);

    /// <summary>
    /// Writes everything taken so far, so that what is written decodes up to it, as zlib's
    /// <c>Z_SYNC_FLUSH</c> does: the block gathered, then an empty stored block, which ends on a byte. The
    /// stream goes on, its matches reaching back across the flush.
    /// </summary>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> once all of it is written; <see cref="OperationStatus.DestinationTooSmall"/>
    /// when the destination filled first: flush again.
    /// </returns>
    public OperationStatus Flush(Span<byte> destination, out int bytesWritten) =>
        _engine.Encode([], destination, out _, out bytesWritten, _engine.StreamEnded ? CompressEngine.Action.Finish : CompressEngine.Action.Flush);

    long IPooledCodec.RetainedBytes => _engine.RetainedBytes;

    void IPooledCodec.Trim(long limit)
    {
    }

    void IPooledCodec.Reset() => Reset();
}
