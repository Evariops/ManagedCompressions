using System;
using System.Buffers;
using ManagedCompressions.Internal;
using ManagedCompressions.Zlib.Internal;

namespace ManagedCompressions.Zlib;

/// <summary>
/// Decompresses raw DEFLATE (RFC 1951), zlib (RFC 1950) or gzip (RFC 1952) streams in fully managed code.
/// </summary>
/// <remarks>
/// <para>
/// An instance keeps its decode tables from one stream to the next, so that it allocates nothing once
/// created. It is not thread-safe: use one per thread.
/// </para>
/// <para>
/// <see cref="Decompress(ReadOnlySpan{byte}, Span{byte}, out int, out int)"/> decodes one whole stream
/// per call, from the start of the source into the start of the destination, which must hold all of
/// its content: none of the three formats records its size up front. When the source ends before the
/// stream does, or the destination cannot hold it, it reports so with nothing consumed or written
/// counted (the destination holds the content decoded until then): call again with the whole stream,
/// or with a larger destination.
/// </para>
/// <para>
/// It accepts and refuses the streams zlib-ng's <c>inflate</c> does, the zlib .NET ships, and reports
/// the check that failed as <see cref="LastError"/>, the one zlib-ng reports. Like .NET's decoders, it
/// takes no preset dictionary, and a gzip stream is one member.
/// </para>
/// </remarks>
public sealed class ZlibDecompressor
{
    private readonly DecodeEngine _engine;

    /// <summary>Creates a decoder for a format.</summary>
    /// <param name="format">The container the streams come in.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="format"/> is not a <see cref="ZlibFormat"/>.</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public ZlibDecompressor(ZlibFormat format = ZlibFormat.Zlib)
    {
        Platform.Require();
        if ((uint)format > (uint)ZlibFormat.Gzip)
        {
            throw new ArgumentOutOfRangeException(nameof(format), format, "Not a ZlibFormat.");
        }

        Format = format;
        _engine = new DecodeEngine(format, streaming: false);
    }

    /// <summary>The container the streams come in.</summary>
    public ZlibFormat Format { get; }

    /// <summary>
    /// Why the last call refused its stream: the check that failed, where the status it returned says
    /// what to do next. <see cref="ZlibError.None"/> after a call that returned
    /// <see cref="OperationStatus.Done"/>.
    /// </summary>
    public ZlibError LastError { get; private set; }

    /// <summary>
    /// Decompresses the stream that starts <paramref name="source"/> into the start of
    /// <paramref name="destination"/>.
    /// </summary>
    /// <param name="source">A stream, possibly followed by other data, which is left alone.</param>
    /// <param name="destination">Where the stream's content is written; it must hold all of it.</param>
    /// <param name="bytesConsumed">The size of the stream, once it is decoded; otherwise 0.</param>
    /// <param name="bytesWritten">The size of the stream's content, once it is decoded; otherwise 0.</param>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> once the stream is decoded;
    /// <see cref="OperationStatus.NeedMoreData"/> when the source ends inside the stream;
    /// <see cref="OperationStatus.DestinationTooSmall"/> when the content does not fit;
    /// <see cref="OperationStatus.InvalidData"/> when the stream is not valid.
    /// </returns>
    /// <remarks>
    /// The verdicts are zlib-ng's, for an <c>inflate</c> called once with the whole source and the whole
    /// destination: a symbol that cannot be decoded is reported before a destination that is full, and a
    /// source that ends with a destination exactly full reports the destination.
    /// </remarks>
    public OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten)
    {
        _engine.Reset();
        ZlibError error = _engine.Decode(source, destination, out int consumed, out int written);
        if (error == ZlibError.Truncated && written == destination.Length)
        {
            // zlib-ng stops at the end of the input; with no room left either, .NET reports the room.
            error = ZlibError.DestinationTooSmall;
        }

        LastError = error;
        if (error == ZlibError.None)
        {
            bytesConsumed = consumed;
            bytesWritten = written;
            return OperationStatus.Done;
        }

        bytesConsumed = 0;
        bytesWritten = 0;
        return error switch
        {
            ZlibError.Truncated => OperationStatus.NeedMoreData,
            ZlibError.DestinationTooSmall => OperationStatus.DestinationTooSmall,
            _ => OperationStatus.InvalidData,
        };
    }

    /// <summary>
    /// Decompresses <paramref name="source"/>, which must be one whole stream and nothing else, into the
    /// start of <paramref name="destination"/>, as .NET 11's <c>ZLibDecoder.TryDecompress</c> does: false
    /// when the stream is truncated, invalid, followed by other data, or does not fit. An empty content fits
    /// in an empty destination, for which .NET's returns false whatever the source.
    /// </summary>
    public bool TryDecompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
    {
        if (Decompress(source, destination, out int consumed, out bytesWritten) == OperationStatus.Done && consumed == source.Length)
        {
            return true;
        }

        bytesWritten = 0;
        return false;
    }

    /// <summary>Clears <see cref="LastError"/>; the decoder holds no other state between calls.</summary>
    public void Reset() => LastError = ZlibError.None;
}
