using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ManagedCompressions.Brotli.Internal;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Brotli;

/// <summary>
/// Decompresses a Brotli stream piece by piece, in fully managed code, as
/// <see cref="System.IO.Compression.BrotliDecoder"/> does: any size, from input that comes in pieces of
/// any size, into destinations of any size.
/// </summary>
/// <remarks>
/// <para>
/// The decoder keeps the stream's window, the last 1 KiB to 16 MiB of content, and up to twice the window
/// and a meta-block besides, so that it moves the window once per window of content at most. It reads
/// each byte of input once, whatever pieces the stream comes in: of the input, it keeps the part of a
/// meta-block's header it has yet to read whole (a prefix code, a few hundred bytes at most), and once the
/// commands start, the last 64 bytes, or the part of a command the input ends inside, a thousand literals
/// or so at most; an uncompressed meta-block's bytes are content as they arrive. It accepts and refuses the
/// streams <see cref="BrotliDecompressor"/> does, with the same <see cref="LastError"/>.
/// </para>
/// <para>
/// A call that throws, for want of memory, loses what it had taken of its source: the decoder refuses every
/// call after it, with an <see cref="InvalidOperationException"/>, until <see cref="Reset"/>, rather than take
/// the same bytes twice.
/// </para>
/// <para>
/// A decoder keeps its buffers from one stream to the next, after <see cref="Reset"/>. It is not
/// thread-safe: use one per thread.
/// </para>
/// </remarks>
public sealed unsafe class BrotliStreamDecoder : IDisposable, IPooledCodec
{
    private const int CompactThreshold = 1 << 16;

    /// <summary>
    /// The most of the source taken at a time, when the decoder needs input: a call whose destination
    /// fills copies that much at most of a source it hands back, however long the source.
    /// </summary>
    private const int SourcePiece = 1 << 16;

    private readonly BrotliDecompressor _decoder = new();
    private byte[] _input = [];
    private long _inputLength;
    private byte[] _history = [];
    private int _delivered;
    private bool _started;
    private bool _finished;
    private bool _failed;

    /// <summary>Whether a call threw: what it took is unknown to the caller, and the stream goes no further.</summary>
    private bool _broken;

    /// <summary>Creates a decoder.</summary>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit.</exception>
    public BrotliStreamDecoder() => Platform.Require();

    /// <summary>Why the stream was refused: brotli's error code; <see cref="BrotliError.None"/> otherwise.</summary>
    public BrotliError LastError => _decoder.LastError;

    /// <summary>Whether the stream is decoded and all of its content written.</summary>
    public bool IsFinished => _finished && _delivered == _decoder.StreamPosition;

    /// <summary>The input the decoder keeps between calls, for the tests.</summary>
    internal long BufferedInput => _inputLength;

    /// <summary>For the tests: the bytes of source copied into the input buffer since the decoder was made.</summary>
    internal long CopiedInput { get; private set; }

    /// <summary>For the tests: the bytes of content decoded more than once since the decoder was made.</summary>
    internal long DecodedAgain => _decoder.StreamDroppedContent;

    /// <summary>The bytes the decoder holds: its tables, and the buffers it rented.</summary>
    internal long RetainedBytes => (long)_input.Length + _history.Length + _decoder.RetainedBytes;

    long IPooledCodec.RetainedBytes => RetainedBytes;

    /// <summary>Returns the buffers to <see cref="ArrayPool{T}.Shared"/>; the decoder takes new ones if it is used again.</summary>
    public void Dispose()
    {
        ReturnBuffers();
        Reset();
    }

    /// <summary>
    /// Returns the input and history buffers to <see cref="ArrayPool{T}.Shared"/>, whatever their size,
    /// rather than hold them while the decoder waits for another stream: it keeps its tables, and rents
    /// its buffers again for its next stream.
    /// </summary>
    void IPooledCodec.Trim(long limit) => ReturnBuffers();

    void IPooledCodec.Reset() => Reset();

    private void ReturnBuffers()
    {
        byte[] input = _input;
        byte[] history = _history;
        _input = [];
        _history = [];
        Return(input);
        Return(history);
    }

    /// <summary>An array back to the pool, once no field names it: it may be another's from here on.</summary>
    private static void Return(byte[] array)
    {
        if (array.Length != 0)
        {
            ArrayPool<byte>.Shared.Return(array);
        }
    }

    /// <summary>
    /// Starts a new stream, the buffers kept, and forgets why the last one was refused. The one way on, but
    /// for <see cref="Dispose"/>, for a decoder a call threw from.
    /// </summary>
    public void Reset()
    {
        _decoder.Reset();
        _started = false;
        _inputLength = 0;
        _delivered = 0;
        _finished = false;
        _failed = false;
        _broken = false;
    }

    /// <summary>
    /// Decodes <paramref name="source"/>, the stream's next bytes, into <paramref name="destination"/>, as
    /// <see cref="System.IO.Compression.BrotliDecoder.Decompress(ReadOnlySpan{byte}, Span{byte}, out int, out int)"/> does.
    /// </summary>
    /// <param name="source">The stream's next bytes.</param>
    /// <param name="destination">Where the content's next bytes are written.</param>
    /// <param name="bytesConsumed">The bytes of the source taken: all of them, but those past the stream's end.</param>
    /// <param name="bytesWritten">The bytes of content written.</param>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> once the stream is decoded and its content written;
    /// <see cref="OperationStatus.NeedMoreData"/> when the source is taken and the stream goes on: call
    /// again with its next bytes; <see cref="OperationStatus.DestinationTooSmall"/> when the destination is
    /// full: call again with more room, and the rest of the source; <see cref="OperationStatus.InvalidData"/>
    /// when the stream is invalid, which <see cref="LastError"/> says why.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// An earlier call threw, an <see cref="OutOfMemoryException"/> for one, which left the stream cut short:
    /// <see cref="Reset"/> begins another.
    /// </exception>
    public OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten)
    {
        if (_broken)
        {
            throw new InvalidOperationException("A call threw while decompressing: the stream is cut short, and goes no further until a reset.");
        }

        OperationStatus status;
        try
        {
            status = DecompressCore(source, destination, out bytesConsumed, out bytesWritten);
        }
        catch
        {
            _broken = true;
            throw;
        }

        // The decoder's tables, read through pointers, are pinned arrays only this one holds: it stays
        // alive until the call is done, whatever the code after the loop uses of it.
        GC.KeepAlive(this);
        return status;
    }

    private OperationStatus DecompressCore(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten)
    {
        bytesConsumed = 0;
        bytesWritten = 0;
        if (!_started)
        {
            _decoder.StreamReset();
            _started = true;
        }

        if (_failed)
        {
            return OperationStatus.InvalidData;
        }

        // The source is taken a piece at a time, as the decoder needs it: content decoded and not written
        // yet goes out first, so a caller that hands the whole rest of its source with each destination
        // has it copied once, not at each call.
        int appended = 0;
        OperationStatus status;
        while (true)
        {
            // The content decoded and not written yet, first.
            int pending = _decoder.StreamPosition - _delivered;
            if (pending > 0)
            {
                int n = Math.Min(pending, destination.Length - bytesWritten);
                _history.AsSpan(_delivered, n).CopyTo(destination[bytesWritten..]);
                _delivered += n;
                bytesWritten += n;
                if (n < pending)
                {
                    status = OperationStatus.DestinationTooSmall;
                    break;
                }
            }

            if (_finished)
            {
                status = OperationStatus.Done;
                break;
            }

            BrotliDecompressor.StreamResult result;
            fixed (byte* input = _input)
            fixed (byte* history = _history)
            {
                result = _decoder.StreamStep(input, _inputLength, history, _history.Length);
            }

            if (result == BrotliDecompressor.StreamResult.Progress)
            {
                continue;
            }

            if (result == BrotliDecompressor.StreamResult.NeedRoom)
            {
                MakeRoom();
                continue;
            }

            if (result == BrotliDecompressor.StreamResult.Finished)
            {
                _finished = true;
                continue;
            }

            if (result == BrotliDecompressor.StreamResult.Failed)
            {
                _failed = true;
                status = OperationStatus.InvalidData;
                break;
            }

            if (appended < source.Length)
            {
                // The input read is dropped first: the buffer holds a few pieces, whatever the source's length.
                Compact();
                int piece = Math.Min(SourcePiece, source.Length - appended);
                Append(source.Slice(appended, piece));
                appended += piece;
                continue;
            }

            // The content this step decoded, before asking for more input.
            status = OperationStatus.NeedMoreData;
            int decoded = _decoder.StreamPosition - _delivered;
            int room = Math.Min(decoded, destination.Length - bytesWritten);
            _history.AsSpan(_delivered, room).CopyTo(destination[bytesWritten..]);
            _delivered += room;
            bytesWritten += room;
            if (room < decoded)
            {
                status = OperationStatus.DestinationTooSmall;
            }

            break;
        }

        bytesConsumed = appended;
        if (_finished)
        {
            // Nothing past the stream's end.
            long unused = _inputLength - _decoder.StreamEnd;
            bytesConsumed = (int)Math.Max(0, appended - unused);
            _inputLength = _decoder.StreamEnd;
        }
        else if (status == OperationStatus.DestinationTooSmall)
        {
            // Back to the caller, the input the state does not hold yet: it comes again with the rest.
            long giveBack = Math.Min(appended, _inputLength - _decoder.StreamFrontier);
            _inputLength -= giveBack;
            bytesConsumed = appended - (int)giveBack;
        }

        Compact();
        return status;
    }

    /// <summary>The source after the input kept, the buffer doubled when it is full.</summary>
    private void Append(ReadOnlySpan<byte> source)
    {
        long needed = _inputLength + source.Length;
        if (needed > _input.Length)
        {
            long size = Math.Max(needed, Math.Max(_input.Length * 2L, 4096));
            byte[] input = ArrayPool<byte>.Shared.Rent(checked((int)Math.Min(size, Array.MaxLength)));
            _input.AsSpan(0, (int)_inputLength).CopyTo(input);
            byte[] old = _input;
            _input = input;
            Return(old);
        }

        source.CopyTo(_input.AsSpan((int)_inputLength));
        _inputLength = needed;
        CopiedInput += source.Length;
    }

    /// <summary>The input the state no longer reads dropped, once it is enough to be worth a copy.</summary>
    private void Compact()
    {
        long frontier = Math.Min(_decoder.StreamFrontier, _inputLength);
        if (frontier >= CompactThreshold || (frontier > 0 && frontier * 2 >= _inputLength))
        {
            _input.AsSpan((int)frontier, (int)(_inputLength - frontier)).CopyTo(_input);
            _inputLength -= frontier;
            _decoder.StreamDropInput(frontier);
        }
    }

    /// <summary>
    /// Room for the next meta-block in the history: the content past the window dropped when that leaves
    /// room for the meta-block and for a window more, so that the window moves once per window of
    /// content at most; otherwise a buffer twice as large, which keeps the window. The buffer grows with
    /// the content, as brotli's ring buffer does, not with the window: a stream of a few bytes may declare
    /// the largest.
    /// </summary>
    private void MakeRoom()
    {
        int need = _decoder.StreamRoomNeeded;
        int pos = _decoder.StreamPosition;
        int keep = Math.Min(pos, _decoder.StreamWindow);
        int drop = pos - keep;
        if (drop > 0 && _history.Length - keep >= Math.Max(need, keep))
        {
            _history.AsSpan(drop, keep).CopyTo(_history);
        }
        else
        {
            long size = Math.Max((long)keep + need, _history.Length * 2L);
            byte[] history = ArrayPool<byte>.Shared.Rent(checked((int)Math.Min(size, Array.MaxLength)));
            _history.AsSpan(drop, keep).CopyTo(history);
            byte[] old = _history;
            _history = history;
            Return(old);
        }

        _decoder.StreamDropHistory(drop);
        _delivered -= drop;
    }
}
