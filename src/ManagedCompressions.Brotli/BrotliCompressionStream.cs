using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Brotli;

/// <summary>
/// A <see cref="Stream"/> that compresses what is written to it into a Brotli stream, or decompresses the
/// Brotli stream it reads, in fully managed code, as <see cref="BrotliStream"/> does.
/// </summary>
/// <remarks>
/// <para>
/// Writing compresses through <see cref="BrotliStreamEncoder"/>: the bytes <see cref="BrotliStream"/> writes
/// for the same writes, flushes and quality, except that at qualities 0 and 1 writes under 64 KiB are
/// gathered first, up to 64 KiB, a flush or the end. Brotli compresses each call at those qualities into
/// meta-blocks of its own, so that <see cref="BrotliStream"/> writes several times the size for writes
/// of a few bytes. Disposing the stream ends the Brotli stream. Reading
/// decompresses through <see cref="BrotliStreamDecoder"/>, and throws <see cref="InvalidDataException"/> for
/// an invalid or truncated stream; an underlying stream that holds nothing at all reads as empty, as with
/// <see cref="BrotliStream"/>. Nothing is written to the underlying stream when the encoder has nothing to
/// write.
/// </para>
/// <para>
/// The content ends where the Brotli stream ends, whatever follows it in the underlying stream, as with
/// <see cref="BrotliStream"/>. A seekable underlying stream is then moved back to just after the Brotli
/// stream, as .NET 11's <see cref="BrotliStream"/> moves it, so that what follows can be read from there.
/// </para>
/// <para>
/// The stream takes its encoder or decoder from a pool the library keeps, and puts it back, reset, once
/// disposed of cleanly: a stream per request or per file reuses the tables and buffers of the streams
/// before it rather than allocate its own: some 10 MiB for an encoder at the default quality. A reused
/// codec writes and reads the same bytes as a new one. The pool keeps a few codecs per quality, window
/// and mode, no more of all of them together than of one, those returned longest ago let go of first,
/// and lets go of those no stream took between two gen 2 collections. It keeps at most 48 MiB
/// of an encoder, and one at the default quality and window holds 10 to 45 MiB: one that holds more,
/// after some 4 MiB of content at quality 9 for one, lets go of its tables, which its next stream builds
/// again. In a process with little memory, under 6 GiB with 16 processors and 1.5 GiB with 4, it keeps at
/// most 24 MiB of one. The buffer between the codec and the underlying stream is rented from the shared array pool.
/// </para>
/// <para>
/// Not thread-safe, as streams are not: one operation at a time, synchronous or asynchronous. Another
/// one meanwhile, on any thread, throws <see cref="InvalidOperationException"/>, rather than run the
/// codec twice at once; a disposal meanwhile leaves the running operation its codec and buffers.
/// System.IO.Compression's streams throw so for asynchronous operations.
/// </para>
/// <para>
/// The name does not clash with <see cref="BrotliStream"/>, so that both namespaces can be imported.
/// </para>
/// </remarks>
public sealed class BrotliCompressionStream : Stream
{
    /// <summary>The size of the buffer between the codec and the underlying stream, .NET's.</summary>
    private const int BufferSize = 65520;

    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly BrotliStreamEncoder? _encoder;
    private readonly BrotliStreamDecoder? _decoder;
    private byte[]? _buffer;
    private int _bufferOffset;

    /// <summary>
    /// Decompressing, the input in the buffer from <see cref="_bufferOffset"/>; compressing, the content
    /// gathered and not compressed yet (<see cref="Gathered"/>).
    /// </summary>
    private int _bufferCount;
    private bool _endOfInput;

    /// <summary>
    /// Decompressing, whether the underlying stream has given a byte yet; compressing, whether it threw
    /// from a write (<see cref="OutputLost"/>).
    /// </summary>
    private bool _inputSeen;
    private bool _disposed;

    /// <summary>1 while an operation runs, synchronous or asynchronous, disposal included; 0 otherwise.</summary>
    private int _operation;

    /// <summary>A stream that compresses at .NET's default quality, 4, or decompresses.</summary>
    /// <param name="stream">The underlying stream.</param>
    /// <param name="mode">Whether to compress into <paramref name="stream"/> or decompress from it.</param>
    /// <param name="leaveOpen">Whether to leave <paramref name="stream"/> open once this stream is disposed.</param>
    public BrotliCompressionStream(Stream stream, CompressionMode mode, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
        _leaveOpen = leaveOpen;
        switch (mode)
        {
            case CompressionMode.Compress:
                if (!stream.CanWrite)
                {
                    throw new ArgumentException("The stream cannot be written.", nameof(stream));
                }

                _encoder = RentEncoder(new EncoderKey(BrotliCompressor.DefaultQuality, BrotliCompressor.DefaultWindowLog, BrotliMode.Generic));
                break;
            case CompressionMode.Decompress:
                if (!stream.CanRead)
                {
                    throw new ArgumentException("The stream cannot be read.", nameof(stream));
                }

                _decoder = CodecPool<DecoderKey, BrotliStreamDecoder>.Rent(default) ?? new BrotliStreamDecoder();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Not a compression mode.");
        }
    }

    /// <summary>
    /// A stream that compresses at the quality of <paramref name="level"/>, as <see cref="BrotliStream"/>
    /// maps it: <see cref="CompressionLevel.NoCompression"/> 0, <see cref="CompressionLevel.Fastest"/> 1,
    /// <see cref="CompressionLevel.Optimal"/> 4 and <see cref="CompressionLevel.SmallestSize"/> 11.
    /// </summary>
    public BrotliCompressionStream(Stream stream, CompressionLevel level, bool leaveOpen = false)
        : this(stream, Quality(level), BrotliCompressor.DefaultWindowLog, BrotliMode.Generic, leaveOpen)
    {
    }

    /// <summary>A stream that compresses at a quality, a window and a mode.</summary>
    /// <param name="stream">The underlying stream.</param>
    /// <param name="quality">From <see cref="BrotliCompressor.MinQuality"/> to <see cref="BrotliCompressor.MaxQuality"/>.</param>
    /// <param name="windowLog">The window, as a power of two, from <see cref="BrotliCompressor.MinWindowLog"/> to <see cref="BrotliCompressor.MaxWindowLog"/>.</param>
    /// <param name="mode">What the input is.</param>
    /// <param name="leaveOpen">Whether to leave <paramref name="stream"/> open once this stream is disposed.</param>
    public BrotliCompressionStream(Stream stream, int quality, int windowLog = BrotliCompressor.DefaultWindowLog, BrotliMode mode = BrotliMode.Generic, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanWrite)
        {
            throw new ArgumentException("The stream cannot be written.", nameof(stream));
        }

        _stream = stream;
        _leaveOpen = leaveOpen;
        _encoder = RentEncoder(new EncoderKey(quality, windowLog, mode));
    }

    /// <summary>The underlying stream.</summary>
    /// <exception cref="ObjectDisposedException">The stream is disposed of.</exception>
    public Stream BaseStream => _disposed ? throw new ObjectDisposedException(nameof(BrotliCompressionStream)) : _stream;

    /// <inheritdoc/>
    public override bool CanRead => !_disposed && _decoder is not null && _stream.CanRead;

    /// <inheritdoc/>
    public override bool CanWrite => !_disposed && _encoder is not null && _stream.CanWrite;

    /// <inheritdoc/>
    public override bool CanSeek => false;

    /// <inheritdoc/>
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc/>
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    /// <inheritdoc/>
    public override int ReadByte()
    {
        Span<byte> one = stackalloc byte[1];
        return Read(one) == 0 ? -1 : one[0];
    }

    /// <inheritdoc/>
    public override int Read(Span<byte> buffer)
    {
        BrotliStreamDecoder decoder = DecoderOrThrow();
        if (buffer.IsEmpty)
        {
            return 0;
        }

        Begin();
        try
        {
            byte[] input = RentBuffer();
            while (true)
            {
                if (TryDecode(decoder, buffer, out int written))
                {
                    return written;
                }

                int read = _stream.Read(input, 0, BufferSize);
                NoteRead(read);
            }
        }
        finally
        {
            End();
        }
    }

    /// <inheritdoc/>
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    /// <inheritdoc/>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        BrotliStreamDecoder decoder = DecoderOrThrow();
        if (buffer.IsEmpty)
        {
            return 0;
        }

        Begin();
        try
        {
            byte[] input = RentBuffer();
            while (true)
            {
                if (TryDecode(decoder, buffer.Span, out int written))
                {
                    return written;
                }

                int read = await _stream.ReadAsync(input.AsMemory(0, BufferSize), cancellationToken).ConfigureAwait(false);
                ObjectDisposedException.ThrowIf(_disposed, this);
                NoteRead(read);
            }
        }
        finally
        {
            End();
        }
    }

    /// <summary>
    /// Decodes the input buffered into <paramref name="destination"/>: true with the bytes written, or with
    /// 0 at the stream's end; false when the decoder needs more input.
    /// </summary>
    private bool TryDecode(BrotliStreamDecoder decoder, Span<byte> destination, out int written)
    {
        OperationStatus status = decoder.Decompress(_buffer.AsSpan(_bufferOffset, _bufferCount), destination, out int consumed, out written);
        _bufferOffset += consumed;
        _bufferCount -= consumed;
        switch (status)
        {
            case OperationStatus.InvalidData:
                throw new InvalidDataException($"The data is not valid Brotli: {decoder.LastError}.");
            case OperationStatus.NeedMoreData when written == 0:
                if (_endOfInput)
                {
                    // An underlying stream that ends before its first byte reads as empty, as BrotliStream and
                    // ZstdStream read it; one that ends inside the Brotli stream cuts it short.
                    return !_inputSeen ? true : throw new InvalidDataException("The Brotli stream ends before its end.");
                }

                return false;
            case OperationStatus.Done:
                Finish();
                return true;
            default:
                return true;
        }
    }

    /// <summary>
    /// The Brotli stream has ended: the underlying stream, if it can, moved back to just after it, over
    /// the bytes read past the end, which are whatever follows the Brotli stream there.
    /// </summary>
    private void Finish()
    {
        if (_bufferCount > 0 && _stream.CanSeek)
        {
            _stream.Seek(-_bufferCount, SeekOrigin.Current);
            _bufferCount = 0;
        }
    }

    private void NoteRead(int read)
    {
        _bufferOffset = 0;
        _bufferCount = read;
        _endOfInput = read == 0;
        _inputSeen |= read > 0;
    }

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        Write(buffer.AsSpan(offset, count));
    }

    /// <inheritdoc/>
    public override void WriteByte(byte value) => Write([value]);

    /// <inheritdoc/>
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        BrotliStreamEncoder encoder = EncoderOrThrow();
        Begin();
        try
        {
            byte[] output = RentBuffer();
            FinishFlush(encoder, output);
            if (Gathers)
            {
                if (buffer.Length < BufferSize - Gathered)
                {
                    buffer.CopyTo(output.AsSpan(BufferSize + Gathered));
                    Gathered += buffer.Length;
                    return;
                }

                if (Gathered > 0)
                {
                    int fill = BufferSize - Gathered;
                    buffer[..fill].CopyTo(output.AsSpan(BufferSize + Gathered));
                    buffer = buffer[fill..];
                    Gathered = BufferSize;
                    CompressGathered(encoder, output);
                }

                if (buffer.Length < BufferSize)
                {
                    buffer.CopyTo(output.AsSpan(BufferSize));
                    Gathered = buffer.Length;
                    return;
                }
            }

            Compress(encoder, output, buffer);
        }
        finally
        {
            End();
        }
    }

    /// <inheritdoc/>
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    /// <inheritdoc/>
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        BrotliStreamEncoder encoder = EncoderOrThrow();
        Begin();
        try
        {
            byte[] output = RentBuffer();
            await FinishFlushAsync(encoder, output, cancellationToken).ConfigureAwait(false);
            if (Gathers)
            {
                if (buffer.Length < BufferSize - Gathered)
                {
                    buffer.Span.CopyTo(output.AsSpan(BufferSize + Gathered));
                    Gathered += buffer.Length;
                    return;
                }

                if (Gathered > 0)
                {
                    int fill = BufferSize - Gathered;
                    buffer.Span[..fill].CopyTo(output.AsSpan(BufferSize + Gathered));
                    buffer = buffer[fill..];
                    Gathered = BufferSize;
                    await CompressGatheredAsync(encoder, output, cancellationToken).ConfigureAwait(false);
                }

                if (buffer.Length < BufferSize)
                {
                    buffer.Span.CopyTo(output.AsSpan(BufferSize));
                    Gathered = buffer.Length;
                    return;
                }
            }

            await CompressAsync(encoder, output, buffer, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            End();
        }
    }

    /// <summary>
    /// The rest of a flush that the underlying stream interrupted, by an exception or a cancellation: the
    /// encoder takes no input until it is written, so the next write writes it first, as the other
    /// streams go on after such a flush. Nothing when no flush is in progress.
    /// </summary>
    private void FinishFlush(BrotliStreamEncoder encoder, byte[] output)
    {
        while (encoder.FlushInProgress)
        {
            ThrowIfInvalid(encoder.Flush(output.AsSpan(0, BufferSize), out int written));
            if (written > 0)
            {
                bool lost = OutputLost;
                OutputLost = true;
                _stream.Write(output, 0, written);
                OutputLost = lost;
            }
        }
    }

    /// <inheritdoc cref="FinishFlush"/>
    private async ValueTask FinishFlushAsync(BrotliStreamEncoder encoder, byte[] output, CancellationToken cancellationToken)
    {
        while (encoder.FlushInProgress)
        {
            ThrowIfInvalid(encoder.Flush(output.AsSpan(0, BufferSize), out int written));
            if (written > 0)
            {
                bool lost = OutputLost;
                OutputLost = true;
                await _stream.WriteAsync(output.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                OutputLost = lost;
                ObjectDisposedException.ThrowIf(_disposed, this);
            }
        }
    }

    /// <summary>Writes everything written so far into the underlying stream, ending on a byte boundary, then flushes it.</summary>
    public override void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureNoOperation();
        Begin();
        try
        {
            if (_encoder is not null)
            {
                byte[] output = RentBuffer();
                FinishFlush(_encoder, output);
                CompressGathered(_encoder, output);
                OperationStatus status;
                do
                {
                    status = _encoder.Flush(output.AsSpan(0, BufferSize), out int written);
                    ThrowIfInvalid(status);
                    if (written > 0)
                    {
                        bool lost = OutputLost;
                        OutputLost = true;
                        _stream.Write(output, 0, written);
                        OutputLost = lost;
                    }
                }
                while (status == OperationStatus.DestinationTooSmall);

                _stream.Flush();
            }
        }
        finally
        {
            End();
        }
    }

    /// <inheritdoc/>
    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureNoOperation();
        if (_encoder is not null)
        {
            Begin();
            try
            {
                byte[] output = RentBuffer();
                await FinishFlushAsync(_encoder, output, cancellationToken).ConfigureAwait(false);
                await CompressGatheredAsync(_encoder, output, cancellationToken).ConfigureAwait(false);
                OperationStatus status;
                do
                {
                    status = _encoder.Flush(output.AsSpan(0, BufferSize), out int written);
                    ThrowIfInvalid(status);
                    if (written > 0)
                    {
                        bool lost = OutputLost;
                        OutputLost = true;
                        await _stream.WriteAsync(output.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                        OutputLost = lost;
                        ObjectDisposedException.ThrowIf(_disposed, this);
                    }
                }
                while (status == OperationStatus.DestinationTooSmall);

                await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                End();
            }
        }
    }

    /// <summary>
    /// Ends the Brotli stream when compressing, puts the codec back in the pool, then disposes of the
    /// underlying stream unless it is left open.
    /// </summary>
    /// <remarks>
    /// Disposed of while a read or a write runs, asynchronously or on another thread, the stream does not
    /// end the Brotli stream, whose bytes would go through the codec and the buffer that operation still
    /// uses, nor give that codec and buffer back to their pools, where another stream would take them:
    /// they go to the garbage collector. An asynchronous operation then fails with an
    /// <see cref="ObjectDisposedException"/> once the underlying stream completes it. Nor does it end the
    /// Brotli stream once the underlying stream threw from a write, cancelled or failed: that write's
    /// bytes are lost, and the Brotli stream is left cut short, which readers refuse, rather than whole
    /// without them. An encoder whose stream was not ended does not go back to the pool either.
    /// </remarks>
    protected override void Dispose(bool disposing)
    {
        bool holds = TryBeginDisposal();
        bool ended = false;
        try
        {
            if (disposing && !_disposed && holds && !OutputLost && _encoder is not null)
            {
                byte[] output = RentBuffer();
                FinishFlush(_encoder, output);
                CompressGathered(_encoder, output);
                OperationStatus status;
                do
                {
                    status = _encoder.Compress(default, output.AsSpan(0, BufferSize), out _, out int written, isFinalBlock: true);
                    ThrowIfInvalid(status);
                    if (written > 0)
                    {
                        _stream.Write(output, 0, written);
                    }
                }
                while (status == OperationStatus.DestinationTooSmall);
            }

            ended = !OutputLost;
        }
        finally
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                if (holds)
                {
                    Release(ended);
                }

                if (!_leaveOpen)
                {
                    _stream.Dispose();
                }
            }

            if (holds)
            {
                End();
            }

            base.Dispose(disposing);
        }
    }

    /// <inheritdoc cref="Dispose(bool)"/>
    public override async ValueTask DisposeAsync()
    {
        bool holds = TryBeginDisposal();
        bool ended = false;
        try
        {
            if (!_disposed && holds && !OutputLost && _encoder is not null)
            {
                byte[] output = RentBuffer();
                await FinishFlushAsync(_encoder, output, default).ConfigureAwait(false);
                await CompressGatheredAsync(_encoder, output, default).ConfigureAwait(false);
                OperationStatus status;
                do
                {
                    status = _encoder.Compress(default, output.AsSpan(0, BufferSize), out _, out int written, isFinalBlock: true);
                    ThrowIfInvalid(status);
                    if (written > 0)
                    {
                        await _stream.WriteAsync(output.AsMemory(0, written)).ConfigureAwait(false);
                    }
                }
                while (status == OperationStatus.DestinationTooSmall);
            }

            ended = !OutputLost;
        }
        finally
        {
            if (!_disposed)
            {
                _disposed = true;
                if (holds)
                {
                    Release(ended);
                }

                if (!_leaveOpen)
                {
                    await _stream.DisposeAsync().ConfigureAwait(false);
                }
            }

            if (holds)
            {
                End();
            }

            // Stream's own, which suppresses finalization; the stream, disposed of, does nothing more.
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The settings of the encoders the pool keeps for streams.</summary>
    private readonly record struct EncoderKey(int Quality, int WindowLog, BrotliMode Mode);

    /// <summary>The decoders the pool keeps, which have no settings.</summary>
    private readonly record struct DecoderKey;

    /// <summary>An encoder of these settings from the pool, or a new one, which checks them.</summary>
    private static BrotliStreamEncoder RentEncoder(EncoderKey key) =>
        CodecPool<EncoderKey, BrotliStreamEncoder>.Rent(key) ?? new BrotliStreamEncoder(key.Quality, key.WindowLog, key.Mode);

    /// <summary>The buffer between the codec and the underlying stream, rented when an operation first needs it.</summary>
    private byte[] RentBuffer() => _buffer ??= ArrayPool<byte>.Shared.Rent(Gathers ? 2 * BufferSize : BufferSize);

    /// <summary>
    /// Whether the stream gathers what it is given before compressing it: at qualities 0 and 1, where
    /// brotli makes a meta-block of each call, the small writes of a stream would each take one, and the
    /// output could grow larger than the content. The second half of the buffer holds them, up to
    /// <see cref="BufferSize"/> bytes; they are compressed once it is full, at a flush, or at the end.
    /// </summary>
    private bool Gathers => _encoder is { Quality: <= 1 };

    /// <summary>
    /// The content written and not compressed yet, at qualities 0 and 1, in the second half of the
    /// buffer (<see cref="Gathers"/>): <see cref="_bufferCount"/>, which only a decompressing stream uses
    /// otherwise, so that a stream allocates no more for it.
    /// </summary>
    private ref int Gathered => ref _bufferCount;

    /// <summary>
    /// Whether the underlying stream threw from a write: what it was given is lost, whole or in part, for
    /// good. The disposal then leaves the output without its end, which a reader refuses, rather than
    /// end one that lacks some of its bytes. Never of a decompressing stream: it is kept in
    /// <see cref="_inputSeen"/>, which only that one uses otherwise, so that a stream allocates no more
    /// for it.
    /// </summary>
    private bool OutputLost
    {
        get => _encoder is not null && _inputSeen;
        set => _inputSeen = value;
    }

    /// <summary><paramref name="source"/> through the encoder, its output into the underlying stream.</summary>
    private void Compress(BrotliStreamEncoder encoder, byte[] output, ReadOnlySpan<byte> source)
    {
        OperationStatus status;
        do
        {
            status = encoder.Compress(source, output.AsSpan(0, BufferSize), out int consumed, out int written, isFinalBlock: false);
            ThrowIfInvalid(status);
            source = source[consumed..];
            if (written > 0)
            {
                bool lost = OutputLost;
                OutputLost = true;
                _stream.Write(output, 0, written);
                OutputLost = lost;
            }
        }
        while (status == OperationStatus.DestinationTooSmall || !source.IsEmpty);
    }

    /// <inheritdoc cref="Compress"/>
    private async ValueTask CompressAsync(BrotliStreamEncoder encoder, byte[] output, ReadOnlyMemory<byte> source, CancellationToken cancellationToken)
    {
        OperationStatus status;
        do
        {
            status = encoder.Compress(source.Span, output.AsSpan(0, BufferSize), out int consumed, out int written, isFinalBlock: false);
            ThrowIfInvalid(status);
            source = source[consumed..];
            if (written > 0)
            {
                bool lost = OutputLost;
                OutputLost = true;
                await _stream.WriteAsync(output.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                OutputLost = lost;
                ObjectDisposedException.ThrowIf(_disposed, this);
            }
        }
        while (status == OperationStatus.DestinationTooSmall || !source.IsEmpty);
    }

    /// <summary>The content gathered (<see cref="Gathers"/>), compressed; nothing when there is none.</summary>
    private void CompressGathered(BrotliStreamEncoder encoder, byte[] output)
    {
        int gathered = Gathered;
        if (gathered > 0)
        {
            // Taken first: the content is the encoder's even when the underlying stream throws.
            Gathered = 0;
            Compress(encoder, output, output.AsSpan(BufferSize, gathered));
        }
    }

    /// <inheritdoc cref="CompressGathered"/>
    private async ValueTask CompressGatheredAsync(BrotliStreamEncoder encoder, byte[] output, CancellationToken cancellationToken)
    {
        int gathered = Gathered;
        if (gathered > 0)
        {
            Gathered = 0;
            await CompressAsync(encoder, output, output.AsMemory(BufferSize, gathered), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The buffer back to the shared array pool, and the codec back to <see cref="CodecPool{TKey, TCodec}"/>
    /// when the stream <paramref name="ended"/> cleanly. Called by the disposal that holds the stream only:
    /// no operation runs with them any more.
    /// </summary>
    private void Release(bool ended)
    {
        if (_buffer is { } buffer)
        {
            _buffer = null;
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (!ended)
        {
            return;
        }

        if (_encoder is not null)
        {
            CodecPool<EncoderKey, BrotliStreamEncoder>.Return(new EncoderKey(_encoder.Quality, _encoder.WindowLog, _encoder.Mode), _encoder);
        }
        else if (_decoder is not null)
        {
            CodecPool<DecoderKey, BrotliStreamDecoder>.Return(default, _decoder);
        }
    }

    private static int Quality(CompressionLevel level) => level switch
    {
        CompressionLevel.NoCompression => 0,
        CompressionLevel.Fastest => 1,
        CompressionLevel.Optimal => BrotliCompressor.DefaultQuality,
        CompressionLevel.SmallestSize => BrotliCompressor.MaxQuality,
        _ => throw new ArgumentOutOfRangeException(nameof(level), level, "Not a compression level."),
    };

    private static void ThrowIfInvalid(OperationStatus status)
    {
        if (status == OperationStatus.InvalidData)
        {
            throw new InvalidOperationException("The Brotli encoder refused the call.");
        }
    }

    private BrotliStreamDecoder DecoderOrThrow()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureNoOperation();
        return _decoder ?? throw new InvalidOperationException("A compression stream cannot be read.");
    }

    private BrotliStreamEncoder EncoderOrThrow()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureNoOperation();
        return _encoder ?? throw new InvalidOperationException("A decompression stream cannot be written.");
    }

    /// <summary>Whether a read, write or flush is running, synchronous or asynchronous, or the disposal.</summary>
    private bool OperationActive => Volatile.Read(ref _operation) != 0;

    /// <summary>
    /// An operation begins: none may run beside it, synchronous or asynchronous, the codec and the buffer
    /// being the stream's own. The stream disposed of meanwhile makes it throw, once it holds the codec.
    /// </summary>
    private void Begin()
    {
        if (Interlocked.Exchange(ref _operation, 1) != 0)
        {
            ThrowOperationActive();
        }

        if (_disposed)
        {
            End();
            ObjectDisposedException.ThrowIf(true, this);
        }
    }

    private void End() => Volatile.Write(ref _operation, 0);

    /// <summary>Starts the stream's disposal: whether it holds the codec, no operation running.</summary>
    private bool TryBeginDisposal() => Interlocked.CompareExchange(ref _operation, 1, 0) == 0;

    private void EnsureNoOperation()
    {
        if (OperationActive)
        {
            ThrowOperationActive();
        }
    }

    [DoesNotReturn]
    private static void ThrowOperationActive() =>
        throw new InvalidOperationException("Another operation is still running on this stream, on another thread or asynchronously: one at a time.");
}
