using System;
using System.Buffers;

namespace ManagedCompressions.Zlib.Tests.Support;

/// <summary>A streaming decoder, as .NET 11's <c>DeflateDecoder</c> is one.</summary>
internal interface IStreamDecoder : IDisposable
{
    /// <summary>Why the last call refused the stream; <see cref="ZlibError.None"/> where unknown.</summary>
    ZlibError LastError { get; }

    OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten);

    void Reset();
}

/// <summary>A streaming encoder, as .NET 11's <c>DeflateEncoder</c> is one.</summary>
internal interface IStreamEncoder : IDisposable
{
    OperationStatus Compress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten, bool isFinalBlock);

    OperationStatus Flush(Span<byte> destination, out int bytesWritten);

    void Reset();
}

/// <summary>
/// zlib-ng's <c>inflate</c> driven as .NET 11's <c>DeflateDecoder</c>, <c>ZLibDecoder</c> and
/// <c>GZipDecoder</c> drive it, its codes mapped as they map them, with the reason zlib-ng gives.
/// </summary>
internal sealed class NativeZlibStreamDecoder(ZlibFormat format) : IStreamDecoder
{
    private readonly NativeZlib.Inflater _inflater = new(format);
    private bool _finished;

    public ZlibError LastError { get; private set; }

    public OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten)
    {
        bytesConsumed = 0;
        bytesWritten = 0;
        LastError = ZlibError.None;
        if (_finished)
        {
            return OperationStatus.Done;
        }

        if (destination.IsEmpty && !source.IsEmpty)
        {
            return OperationStatus.DestinationTooSmall;
        }

        int result = _inflater.Inflate(source, destination, out bytesConsumed, out bytesWritten, out string? message);
        switch (result)
        {
            case NativeZlib.StreamEnd:
                _finished = true;
                return OperationStatus.Done;
            case NativeZlib.Ok or NativeZlib.BufError:
                return bytesWritten == destination.Length ? OperationStatus.DestinationTooSmall : OperationStatus.NeedMoreData;
            case NativeZlib.NeedDict:
                LastError = ZlibError.NeedDictionary;
                return OperationStatus.InvalidData;
            case NativeZlib.DataError:
                LastError = Oracle.ErrorOf(message);
                return OperationStatus.InvalidData;
            default:
                throw new InvalidOperationException($"inflate returned {result}");
        }
    }

    /// <summary><c>inflateReset2</c>, as .NET's <c>Reset</c> calls it.</summary>
    public void Reset()
    {
        _inflater.Reset();
        _finished = false;
        LastError = ZlibError.None;
    }

    public void Dispose() => _inflater.Dispose();
}

/// <summary>
/// zlib-ng's <c>deflate</c> driven as .NET 11's <c>DeflateEncoder</c>, <c>ZLibEncoder</c> and
/// <c>GZipEncoder</c> drive it, its codes mapped as they map them; a stream error throws
/// <see cref="InvalidOperationException"/>, where .NET throws its own.
/// </summary>
internal sealed class NativeZlibStreamEncoder(NativeZlib.Deflater deflater) : IStreamEncoder
{
    private bool _finished;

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

        int result = deflater.Deflate(source, destination, isFinalBlock ? NativeZlib.Finish : NativeZlib.NoFlush, out bytesConsumed, out bytesWritten);
        if (isFinalBlock && result == NativeZlib.StreamEnd)
        {
            _finished = true;
        }

        return result switch
        {
            NativeZlib.Ok when isFinalBlock => OperationStatus.DestinationTooSmall,
            NativeZlib.Ok => bytesConsumed == source.Length ? OperationStatus.Done : OperationStatus.DestinationTooSmall,
            NativeZlib.StreamEnd => OperationStatus.Done,
            NativeZlib.BufError => bytesWritten == destination.Length ? OperationStatus.DestinationTooSmall : OperationStatus.Done,
            _ => throw new InvalidOperationException($"deflate returned {result}"),
        };
    }

    public OperationStatus Flush(Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        if (_finished)
        {
            return OperationStatus.Done;
        }

        int result = deflater.Deflate(default, destination, NativeZlib.SyncFlush, out _, out bytesWritten);
        return result switch
        {
            NativeZlib.Ok or NativeZlib.BufError => bytesWritten == destination.Length ? OperationStatus.DestinationTooSmall : OperationStatus.Done,
            NativeZlib.StreamEnd => OperationStatus.Done,
            _ => throw new InvalidOperationException($"deflate returned {result}"),
        };
    }

    /// <summary><c>deflateReset</c>, as .NET 11's <c>Reset</c> calls it: .NET 11's library only (<see cref="NativeZlib.HasDeflateReset"/>).</summary>
    public void Reset()
    {
        deflater.Reset();
        _finished = false;
    }

    public void Dispose() => deflater.Dispose();
}
