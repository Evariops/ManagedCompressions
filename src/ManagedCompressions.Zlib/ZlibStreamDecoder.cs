using System;
using System.Buffers;
using ManagedCompressions.Internal;
using ManagedCompressions.Zlib.Internal;

namespace ManagedCompressions.Zlib;

/// <summary>
/// Decompresses a raw DEFLATE (RFC 1951), zlib (RFC 1950) or gzip (RFC 1952) stream piece by piece, as it
/// arrives, into destinations of any size, in fully managed code.
/// </summary>
/// <remarks>
/// <para>
/// Each call decodes as much as the source and the destination allow. When it returns
/// <see cref="OperationStatus.NeedMoreData"/>, it has taken the whole source, even the start of a code it
/// could not finish yet, which it keeps: hand it the bytes that follow. When it returns
/// <see cref="OperationStatus.DestinationTooSmall"/>, it has taken what it decoded, and leaves the rest of
/// the source: hand it the rest again, with more room. When it returns <see cref="OperationStatus.Done"/>,
/// it has taken the stream up to its last byte and nothing after it, whatever the pieces were.
/// </para>
/// <para>
/// A match may reach into the content of the calls before: the decoder keeps the last 32 KiB of it,
/// DEFLATE's farthest distance. Whatever the pieces and the rooms, the content and the verdict are those
/// of the whole stream: the stream is valid or refused as zlib-ng's <c>inflate</c> takes or refuses it,
/// with zlib-ng's reason (<see cref="LastError"/>), and a refusal is given again at every call after it.
/// </para>
/// <para>
/// A decoder keeps its tables and its history buffer from one stream to the next, after
/// <see cref="Reset"/>, which forgets the stream before. It holds 96 KiB, whatever the stream, and it is
/// not thread-safe: use one per thread. Like .NET's decoders, it takes no preset dictionary, and a gzip
/// stream is one member.
/// </para>
/// </remarks>
public sealed class ZlibStreamDecoder : IPooledCodec
{
    private readonly DecodeEngine _engine;

    /// <summary>Creates a decoder.</summary>
    /// <param name="format">The container the stream comes in.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="format"/> is not a <see cref="ZlibFormat"/>.</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public ZlibStreamDecoder(ZlibFormat format = ZlibFormat.Zlib)
    {
        Platform.Require();
        if ((uint)format > (uint)ZlibFormat.Gzip)
        {
            throw new ArgumentOutOfRangeException(nameof(format), format, "Not a ZlibFormat.");
        }

        Format = format;
        _engine = new DecodeEngine(format, streaming: true);
    }

    /// <summary>The container the stream comes in.</summary>
    public ZlibFormat Format { get; }

    /// <summary>
    /// What the last call stopped at, as <see cref="ZlibDecompressor.LastError"/> reports it:
    /// <see cref="ZlibError.Truncated"/> when it needs more of the stream,
    /// <see cref="ZlibError.DestinationTooSmall"/> when it needs room, the check that failed when it refused
    /// the stream, <see cref="ZlibError.None"/> once the stream has ended.
    /// </summary>
    public ZlibError LastError { get; private set; }

    /// <summary>Whether the stream has ended, its trailer checked: the calls after take nothing more.</summary>
    public bool IsFinished => _engine.Finished;

    /// <summary>Forgets the stream, decoded or not: the decoder of a new one.</summary>
    public void Reset()
    {
        _engine.Reset();
        LastError = ZlibError.None;
    }

    /// <summary>Decodes the next piece of the stream.</summary>
    /// <param name="source">The next bytes of the stream, possibly followed by other data once it ends.</param>
    /// <param name="destination">Where the content goes, from its start.</param>
    /// <param name="bytesConsumed">The bytes of <paramref name="source"/> taken.</param>
    /// <param name="bytesWritten">The bytes of content written.</param>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> once the stream has ended, its trailer checked;
    /// <see cref="OperationStatus.NeedMoreData"/> when the source is taken and the stream goes on;
    /// <see cref="OperationStatus.DestinationTooSmall"/> when the destination is full and the content goes on;
    /// <see cref="OperationStatus.InvalidData"/> when the stream is not valid, then at every call until
    /// <see cref="Reset"/>.
    /// </returns>
    public OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten)
    {
        ZlibError error = _engine.Decode(source, destination, out bytesConsumed, out bytesWritten);
        LastError = error;
        return error switch
        {
            ZlibError.None => OperationStatus.Done,
            ZlibError.Truncated => OperationStatus.NeedMoreData,
            ZlibError.DestinationTooSmall => OperationStatus.DestinationTooSmall,
            _ => OperationStatus.InvalidData,
        };
    }

    long IPooledCodec.RetainedBytes => _engine.RetainedBytes;

    void IPooledCodec.Trim(long limit)
    {
    }

    void IPooledCodec.Reset() => Reset();
}
