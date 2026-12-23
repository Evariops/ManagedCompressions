using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Xz;

/// <summary>
/// A <see cref="Stream"/> that compresses into, or decompresses from, another one: compression through
/// an <see cref="XzEncoder"/>, the bytes of liblzma's <c>lzma_stream_encoder</c>; decompression through
/// an <see cref="XzDecoder"/>, every stream of the data with the padding between and after them, as the
/// <c>xz</c> program reads a file.
/// </summary>
/// <remarks>
/// <para>
/// Compressing, the stream writes one <c>.xz</c> stream, which <see cref="Flush()"/> ends an LZMA2
/// chunk of (<c>LZMA_SYNC_FLUSH</c>; with a branch filter, which liblzma refuses that flush for, or in
/// blocks, a block) and disposing ends (<c>LZMA_FINISH</c>), even when nothing was written: the stream
/// then holds no block. With a <see cref="XzCompressionOptions.BlockSize"/>, or a
/// <see cref="XzCompressionOptions.MaxDegreeOfParallelism"/> above 1, the stream holds the blocks of
/// liblzma's multithreaded encoder, as <c>xz -T</c> writes them: compressed on the writing thread, or
/// on the thread pool, that many at once, a write waiting only once twice as many are in flight
/// (<see cref="XzEncoder"/>).
/// <see cref="CompressionLevel.Fastest"/> and <see cref="CompressionLevel.NoCompression"/>
/// are preset 0, <see cref="CompressionLevel.Optimal"/> preset 6, xz's default, and
/// <see cref="CompressionLevel.SmallestSize"/> preset 9.
/// </para>
/// <para>
/// Decompressing, a read returns as soon as it has content, rather than wait for more of the
/// underlying stream. The end of the underlying stream ends this one between streams, after padding of
/// a multiple of four bytes; anywhere else, the read throws <see cref="InvalidDataException"/>, as for
/// any data that is not <c>.xz</c>, with the verdict liblzma gives at the end of its input. An
/// underlying stream that holds nothing at all reads as empty, as .NET's streams and the other
/// libraries' read it, where the <c>xz</c> program refuses it. With a
/// <see cref="XzDecompressionOptions.MaxDegreeOfParallelism"/> above 1, the blocks of <c>xz -T</c>
/// decode on the thread pool while the next ones are read (<see cref="XzDecoder"/>). Such a block may
/// not be read live: unless it is decoded by the time the stream looks, the stream reads on before it
/// gives the block's content, which over a connection waits for the writer's next bytes, as liblzma's
/// <c>lzma_stream_decoder_mt</c> does. Read a connection whose writer has a
/// <see cref="XzCompressionOptions.BlockSize"/> on one thread.
/// </para>
/// <para>
/// A stream created without an encoder or a decoder of the caller's takes one of its settings from a pool
/// the library keeps, and puts it back, reset, once disposed of cleanly: a stream per request or per file
/// reuses the hash tables and buffers of the streams before it rather than allocate its own, 16 MiB of
/// hash tables for an encoder at preset 6. One whose options have filters, a block size or several
/// threads is the exception: it creates its encoder. A reused codec writes and reads the same bytes as
/// a new one. The pool keeps a few codecs per setting, the window and trees of a large content let go
/// of, none holding more than 24 MiB (an encoder at presets 7 to 9 is not kept) and no more of all
/// settings together than of one, those returned longest ago let go of first, and lets go of those no
/// stream took between two gen 2 collections.
/// </para>
/// <para>
/// Not thread-safe, as streams are not: one operation at a time, synchronous or asynchronous. Another
/// one meanwhile, on any thread, throws <see cref="InvalidOperationException"/>, rather than run the
/// codec twice at once; a disposal meanwhile leaves the running operation its codec and buffers.
/// System.IO.Compression's streams throw so for asynchronous operations.
/// </para>
/// </remarks>
public sealed class XzStream : Stream
{
    /// <summary>The input read from the underlying stream at a time: an LZMA chunk and its header.</summary>
    private const int InputSize = (64 * 1024) + 64;

    /// <summary>The output handed to the underlying stream at a time.</summary>
    private const int OutputSize = 64 * 1024;

    /// <summary>The content <see cref="CopyTo(Stream, int)"/> decodes at a time: half an LZMA2 chunk's most.</summary>
    private const int CopySize = 1 << 20;

    private readonly XzDecoder? _decoder;
    private readonly XzEncoder? _encoder;

    /// <summary>The settings of the codec the stream took from <see cref="CodecPool{TKey, TCodec}"/>, if it did; the encoder knows its own.</summary>
    private readonly DecoderKey? _pooledDecoder;
    private readonly bool _pooledEncoder;
    private readonly bool _leaveOpen;
    private Stream? _stream;
    private byte[]? _buffer;
    private int _inputStart;
    private int _inputEnd;
    private bool _ended;

    /// <summary>Whether the underlying stream has given a byte yet: one that gives none reads as empty.</summary>
    private bool _inputSeen;

    /// <summary>1 while an operation runs, synchronous or asynchronous, disposal included; 0 otherwise.</summary>
    private int _operation;

    /// <summary>
    /// Whether the underlying stream threw from a write: what it was given is lost, whole or in part, for
    /// good. The disposal then leaves the output without its end, which a reader refuses, rather than
    /// end one that lacks some of its bytes.
    /// </summary>
    private bool _outputLost;

    /// <summary>
    /// Compresses into <paramref name="stream"/> at xz's default preset, or decompresses from it; the
    /// stream disposes of <paramref name="stream"/> with itself.
    /// </summary>
    /// <param name="stream">Where the compressed data goes, or comes from.</param>
    /// <param name="mode">Whether the stream compresses or decompresses.</param>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written, or read, as the mode needs.</exception>
    public XzStream(Stream stream, CompressionMode mode)
        : this(stream, mode, leaveOpen: false)
    {
    }

    /// <summary>Compresses into <paramref name="stream"/> at xz's default preset, or decompresses from it.</summary>
    /// <param name="stream">Where the compressed data goes, or comes from.</param>
    /// <param name="mode">Whether the stream compresses or decompresses.</param>
    /// <param name="leaveOpen">Whether <paramref name="stream"/> stays open once this stream is disposed of.</param>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written, or read, as the mode needs.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is not a compression mode.</exception>
    public XzStream(Stream stream, CompressionMode mode, bool leaveOpen)
        : this(stream, mode switch
        {
            CompressionMode.Decompress => DecoderKey.Of(null),
            CompressionMode.Compress => null,
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Not a compression mode."),
        }, mode == CompressionMode.Compress ? XzEncoder.Settings.Of(6) : null, leaveOpen)
    {
    }

    /// <summary>Compresses into <paramref name="stream"/> at <paramref name="level"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> is not a level.</exception>
    public XzStream(Stream stream, CompressionLevel level, bool leaveOpen = false)
        : this(stream, null, XzEncoder.Settings.Of(Preset(level)), leaveOpen)
    {
    }

    /// <summary>Compresses into <paramref name="stream"/> with <paramref name="options"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written, or the options are invalid.</exception>
    public XzStream(Stream stream, XzCompressionOptions options, bool leaveOpen = false)
        : this(stream, null, Encoder(stream, options ?? throw new ArgumentNullException(nameof(options)), out bool pooled), leaveOpen)
    {
        _pooledEncoder = pooled;
    }

    /// <summary>
    /// Compresses into <paramref name="stream"/> with <paramref name="encoder"/>, which the stream resets
    /// and then uses, and which must not serve anything else meanwhile.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> or <paramref name="encoder"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written.</exception>
    public XzStream(Stream stream, XzEncoder encoder, bool leaveOpen = false)
        : this(stream, null, encoder ?? throw new ArgumentNullException(nameof(encoder)), leaveOpen)
    {
    }

    /// <summary>Decompresses from <paramref name="stream"/> with <paramref name="options"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be read.</exception>
    public XzStream(Stream stream, XzDecompressionOptions options, bool leaveOpen = false)
        : this(stream, DecoderKey.Of(options ?? throw new ArgumentNullException(nameof(options))), null, leaveOpen)
    {
    }

    /// <summary>
    /// Decompresses from <paramref name="stream"/> with <paramref name="decoder"/>, which the stream
    /// resets and then uses, and which must not serve anything else meanwhile.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> or <paramref name="decoder"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be read.</exception>
    public XzStream(Stream stream, XzDecoder decoder, bool leaveOpen = false)
        : this(stream, decoder ?? throw new ArgumentNullException(nameof(decoder)), null, leaveOpen)
    {
    }

    /// <summary>A stream with a codec of <see cref="CodecPool{TKey, TCodec}"/>, returned there when the stream is disposed of.</summary>
    private XzStream(Stream stream, DecoderKey? decoderKey, XzEncoder.Settings? encoder, bool leaveOpen)
        : this(
            Checked(stream, read: decoderKey is not null),
            decoderKey is { } key ? CodecPool<DecoderKey, XzDecoder>.Rent(key) ?? new XzDecoder(key.Options()) : null,
            encoder is { } settings ? Rent(settings) : null,
            leaveOpen)
    {
        _pooledDecoder = decoderKey;
        _pooledEncoder = encoder is not null;
    }

    private XzStream(Stream stream, XzDecoder? decoder, XzEncoder? encoder, bool leaveOpen)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (decoder is not null && !stream.CanRead)
        {
            throw new ArgumentException("The stream cannot be read.", nameof(stream));
        }

        if (encoder is not null && !stream.CanWrite)
        {
            throw new ArgumentException("The stream cannot be written.", nameof(stream));
        }

        _stream = stream;
        _decoder = decoder;
        _encoder = encoder;
        _decoder?.Reset();
        _encoder?.Reset();
        _leaveOpen = leaveOpen;
    }

    private static XzEncoder Rent(XzEncoder.Settings settings) =>
        CodecPool<XzEncoder.Settings, XzEncoder>.Rent(settings) ?? new XzEncoder(settings.Options());

    /// <summary>An encoder with <paramref name="options"/>, the pool's (<paramref name="pooled"/>) when it keeps those of such settings.</summary>
    private static XzEncoder Encoder(Stream stream, XzCompressionOptions options, out bool pooled)
    {
        Checked(stream, read: false);
        XzEncoder.Settings? settings = XzEncoder.Settings.Of(options);
        pooled = settings is not null;
        return settings is { } key ? Rent(key) : new XzEncoder(options);
    }

    /// <summary>
    /// <paramref name="stream"/>, checked before a codec is rented for it, so that a refusal takes none
    /// from the pool: one rented first would be left to the collector.
    /// </summary>
    private static Stream Checked(Stream stream, bool read)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return read ? stream.CanRead ? stream : throw new ArgumentException("The stream cannot be read.", nameof(stream))
            : stream.CanWrite ? stream : throw new ArgumentException("The stream cannot be written.", nameof(stream));
    }

    /// <summary>The underlying stream.</summary>
    /// <exception cref="ObjectDisposedException">The stream is disposed of.</exception>
    public Stream BaseStream => _stream ?? throw new ObjectDisposedException(nameof(XzStream));

    /// <inheritdoc/>
    public override bool CanRead => _stream is not null && _decoder is not null;

    /// <inheritdoc/>
    public override bool CanWrite => _stream is not null && _encoder is not null;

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
    /// <exception cref="InvalidDataException">The data is not valid <c>.xz</c>, or ends inside a stream.</exception>
    /// <exception cref="InvalidOperationException">The stream compresses.</exception>
    public override int Read(Span<byte> buffer)
    {
        EnsureNoOperation();
        Stream stream = EnsureOpen();
        XzDecoder decoder = _decoder ?? throw new InvalidOperationException("A compression stream cannot be read.");
        if (buffer.IsEmpty)
        {
            return 0;
        }

        Begin();
        try
        {
            while (true)
            {
                if (_inputStart == _inputEnd && !_ended)
                {
                    _buffer ??= ArrayPool<byte>.Shared.Rent(InputSize);
                    Filled(stream.Read(_buffer, 0, InputSize));
                }

                if (Decode(decoder, buffer, out int written))
                {
                    return written;
                }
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
    /// <exception cref="InvalidDataException">The data is not valid <c>.xz</c>, or ends inside a stream.</exception>
    /// <exception cref="InvalidOperationException">The stream compresses.</exception>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Stream stream = EnsureOpen();
        XzDecoder decoder = _decoder ?? throw new InvalidOperationException("A compression stream cannot be read.");
        Begin();
        try
        {
            if (buffer.IsEmpty)
            {
                return 0;
            }

            while (true)
            {
                if (_inputStart == _inputEnd && !_ended)
                {
                    _buffer ??= ArrayPool<byte>.Shared.Rent(InputSize);
                    Filled(await stream.ReadAsync(_buffer.AsMemory(0, InputSize), cancellationToken).ConfigureAwait(false));
                    ThrowIfDisposed();
                }

                if (Decode(decoder, buffer.Span, out int written))
                {
                    return written;
                }
            }
        }
        finally
        {
            End();
        }
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidDataException">The data is not valid <c>.xz</c>, or ends inside a stream.</exception>
    public override int ReadByte()
    {
        Span<byte> one = stackalloc byte[1];
        return Read(one) == 0 ? -1 : one[0];
    }

    /// <summary>Decompresses the rest of the data into <paramref name="destination"/>, a megabyte of content at a time.</summary>
    /// <exception cref="InvalidDataException">The data is not valid <c>.xz</c>, or ends inside a stream.</exception>
    /// <exception cref="NotSupportedException">The stream compresses.</exception>
    public override void CopyTo(Stream destination, int bufferSize)
    {
        ValidateCopyToArguments(destination, bufferSize);
        EnsureNoOperation();
        Stream stream = EnsureOpen();
        XzDecoder decoder = _decoder ?? throw new NotSupportedException("A compression stream cannot be read.");
        Begin();
        try
        {
            byte[] content = ArrayPool<byte>.Shared.Rent(CopySize);
            try
            {
                while (true)
                {
                    if (_inputStart == _inputEnd && !_ended)
                    {
                        _buffer ??= ArrayPool<byte>.Shared.Rent(InputSize);
                        Filled(stream.Read(_buffer, 0, InputSize));
                    }

                    if (Decode(decoder, content.AsSpan(0, CopySize), out int written))
                    {
                        if (written == 0)
                        {
                            return;
                        }

                        destination.Write(content, 0, written);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(content);
            }
        }
        finally
        {
            End();
        }
    }

    /// <inheritdoc cref="CopyTo(Stream, int)"/>
    public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
    {
        ValidateCopyToArguments(destination, bufferSize);
        Stream stream = EnsureOpen();
        XzDecoder decoder = _decoder ?? throw new NotSupportedException("A compression stream cannot be read.");
        Begin();
        byte[]? content = null;
        try
        {
            // Rented once the operation has begun, inside the try that ends it.
            content = ArrayPool<byte>.Shared.Rent(CopySize);
            while (true)
            {
                if (_inputStart == _inputEnd && !_ended)
                {
                    _buffer ??= ArrayPool<byte>.Shared.Rent(InputSize);
                    Filled(await stream.ReadAsync(_buffer.AsMemory(0, InputSize), cancellationToken).ConfigureAwait(false));
                    ThrowIfDisposed();
                }

                if (Decode(decoder, content.AsSpan(0, CopySize), out int written))
                {
                    if (written == 0)
                    {
                        return;
                    }

                    await destination.WriteAsync(content.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                    ThrowIfDisposed();
                }
            }
        }
        finally
        {
            if (content is not null)
            {
                ArrayPool<byte>.Shared.Return(content);
            }

            End();
        }
    }

    /// <inheritdoc/>
    public override void WriteByte(byte value) => Write([value]);

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        Write(buffer.AsSpan(offset, count));
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">The stream decompresses.</exception>
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        EnsureNoOperation();
        Stream stream = EnsureOpen();
        XzEncoder encoder = _encoder ?? throw new InvalidOperationException("A decompression stream cannot be written.");
        Begin();
        try
        {
            _buffer ??= ArrayPool<byte>.Shared.Rent(OutputSize);
            FinishFlush(stream, encoder);
            while (!buffer.IsEmpty)
            {
                encoder.Compress(buffer, _buffer.AsSpan(0, OutputSize), out int consumed, out int written, isFinalBlock: false);
                buffer = buffer[consumed..];
                if (written > 0)
                {
                    bool lost = _outputLost;
                    _outputLost = true;
                    stream.Write(_buffer, 0, written);
                    _outputLost = lost;
                }
            }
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
    /// <exception cref="InvalidOperationException">The stream decompresses.</exception>
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Stream stream = EnsureOpen();
        XzEncoder encoder = _encoder ?? throw new InvalidOperationException("A decompression stream cannot be written.");
        Begin();
        try
        {
            _buffer ??= ArrayPool<byte>.Shared.Rent(OutputSize);
            await FinishFlushAsync(stream, encoder, cancellationToken).ConfigureAwait(false);
            while (!buffer.IsEmpty)
            {
                encoder.Compress(buffer.Span, _buffer.AsSpan(0, OutputSize), out int consumed, out int written, isFinalBlock: false);
                buffer = buffer[consumed..];
                if (written > 0)
                {
                    bool lost = _outputLost;
                    _outputLost = true;
                    await stream.WriteAsync(_buffer.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                    _outputLost = lost;
                    ThrowIfDisposed();
                }
            }
        }
        finally
        {
            End();
        }
    }

    /// <summary>Writes out what the encoder holds, and flushes the underlying stream: <c>LZMA_SYNC_FLUSH</c>.</summary>
    public override void Flush()
    {
        ThrowIfDisposed();
        EnsureNoOperation();

        // Taken once, as a write takes them: a disposal meanwhile lets go of the fields, not of the call's.
        if (_encoder is not { } encoder || _stream is not { } stream)
        {
            return;
        }

        Begin();
        try
        {
            byte[] buffer = _buffer ??= ArrayPool<byte>.Shared.Rent(OutputSize);
            OperationStatus status;
            do
            {
                status = encoder.Flush(buffer.AsSpan(0, OutputSize), out int written);
                if (written > 0)
                {
                    bool lost = _outputLost;
                    _outputLost = true;
                    stream.Write(buffer, 0, written);
                    _outputLost = lost;
                }
            }
            while (status == OperationStatus.DestinationTooSmall);

            stream.Flush();
        }
        finally
        {
            End();
        }
    }

    /// <inheritdoc/>
    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (_encoder is null || _stream is not { } stream)
        {
            return;
        }

        Begin();
        try
        {
            _buffer ??= ArrayPool<byte>.Shared.Rent(OutputSize);
            OperationStatus status;
            do
            {
                status = _encoder.Flush(_buffer.AsSpan(0, OutputSize), out int written);
                if (written > 0)
                {
                    bool lost = _outputLost;
                    _outputLost = true;
                    await stream.WriteAsync(_buffer.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                    _outputLost = lost;
                    ThrowIfDisposed();
                }
            }
            while (status == OperationStatus.DestinationTooSmall);

            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            End();
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Disposed of while an operation runs, asynchronously or on another thread, the stream leaves that
    /// operation its buffer and its codec, which the garbage collector then takes, rather than return
    /// them to their pools, where the underlying stream could still be filling or sending the buffer, and
    /// another stream would take the codec the operation still uses; nor does it end the
    /// stream, whose bytes would go through the same buffer. Nor does it end a stream a write threw
    /// into while compressing, a block's compression on a worker included, or once the underlying stream
    /// threw from a write, cancelled or failed: that content is lost, and the stream is left cut short,
    /// which readers refuse, rather than whole without it.
    /// </remarks>
    protected override void Dispose(bool disposing)
    {
        bool holds = TryBeginDisposal();
        bool ended = false;
        try
        {
            if (disposing && holds && !_outputLost && _stream is { } stream && _encoder is { Failed: false })
            {
                // The stream's end: its last block, index and footer. Not after a write that threw, while
                // compressing or from the underlying stream, which lost content: the stream is left cut
                // short, which readers refuse.
                _buffer ??= ArrayPool<byte>.Shared.Rent(OutputSize);
                FinishFlush(stream, _encoder);
                OperationStatus status;
                do
                {
                    status = _encoder.Compress([], _buffer.AsSpan(0, OutputSize), out _, out int written, isFinalBlock: true);
                    if (written > 0)
                    {
                        stream.Write(_buffer, 0, written);
                    }
                }
                while (status == OperationStatus.DestinationTooSmall);
            }

            ended = _encoder?.Failed != true && !_outputLost;
        }
        finally
        {
            try
            {
                if (disposing)
                {
                    Release(ended, holds)?.Dispose();
                }
            }
            finally
            {
                if (holds)
                {
                    End();
                }
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// The rest of a flush that the underlying stream interrupted, by an exception or a cancellation:
    /// the encoder takes no other call until it is done, so the next write, flush or end finishes it
    /// first, as the other streams go on after such a flush. Nothing when no flush is in progress.
    /// </summary>
    private void FinishFlush(Stream stream, XzEncoder encoder)
    {
        if (!encoder.ActionInProgress)
        {
            return;
        }

        OperationStatus status;
        do
        {
            status = encoder.Flush(_buffer.AsSpan(0, OutputSize), out int written);
            if (written > 0)
            {
                bool lost = _outputLost;
                _outputLost = true;
                stream.Write(_buffer!, 0, written);
                _outputLost = lost;
            }
        }
        while (status == OperationStatus.DestinationTooSmall);
    }

    /// <inheritdoc cref="FinishFlush"/>
    private async ValueTask FinishFlushAsync(Stream stream, XzEncoder encoder, CancellationToken cancellationToken)
    {
        if (!encoder.ActionInProgress)
        {
            return;
        }

        OperationStatus status;
        do
        {
            status = encoder.Flush(_buffer.AsSpan(0, OutputSize), out int written);
            if (written > 0)
            {
                bool lost = _outputLost;
                _outputLost = true;
                await stream.WriteAsync(_buffer.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                _outputLost = lost;
            }
        }
        while (status == OperationStatus.DestinationTooSmall);
    }

    /// <inheritdoc cref="Dispose(bool)"/>
    public override async ValueTask DisposeAsync()
    {
        bool holds = TryBeginDisposal();
        bool ended = false;
        try
        {
            if (holds && !_outputLost && _stream is { } stream && _encoder is { Failed: false })
            {
                _buffer ??= ArrayPool<byte>.Shared.Rent(OutputSize);
                await FinishFlushAsync(stream, _encoder, default).ConfigureAwait(false);
                OperationStatus status;
                do
                {
                    status = _encoder.Compress([], _buffer.AsSpan(0, OutputSize), out _, out int written, isFinalBlock: true);
                    if (written > 0)
                    {
                        await stream.WriteAsync(_buffer.AsMemory(0, written)).ConfigureAwait(false);
                    }
                }
                while (status == OperationStatus.DestinationTooSmall);
            }

            ended = _encoder?.Failed != true && !_outputLost;
        }
        finally
        {
            Stream? stream;
            try
            {
                stream = Release(ended, holds);
            }
            finally
            {
                if (holds)
                {
                    End();
                }
            }

            if (stream is not null)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }

            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The stream, let go of: returned to be disposed of unless left open; the buffer returned, and the
    /// codec the stream took from <see cref="CodecPool{TKey, TCodec}"/>, when it <paramref name="ended"/>
    /// cleanly. Once only. Disposed of during an asynchronous operation, the stream leaves that operation
    /// its buffer and its codec.
    /// </summary>
    private Stream? Release(bool ended, bool holds)
    {
        Stream? stream = _stream;
        if (stream is null)
        {
            return null;
        }

        _stream = null;
        if (!holds)
        {
            return _leaveOpen ? null : stream;
        }

        if (_buffer is not null)
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = null;
        }

        if (ended)
        {
            if (_pooledEncoder)
            {
                CodecPool<XzEncoder.Settings, XzEncoder>.Return(_encoder!.PoolKey, _encoder);
            }
            else if (_pooledDecoder is { } key)
            {
                CodecPool<DecoderKey, XzDecoder>.Return(key, _decoder!);
            }
        }

        return _leaveOpen ? null : stream;
    }

    /// <summary>A decoder's settings, those of <see cref="XzDecompressionOptions"/>: the key of the decoders kept for streams.</summary>
    private readonly record struct DecoderKey(long MaxDictionarySize, bool IgnoreChecks, bool RejectUnsupportedChecks, int Degree, long MaxParallelMemory)
    {
        public static DecoderKey? Of(XzDecompressionOptions? options) => new DecoderKey(
            options?.MaxDictionarySize ?? XzDecompressionOptions.DefaultMaxDictionarySize,
            options?.IgnoreChecks ?? false,
            options?.RejectUnsupportedChecks ?? false,
            options?.Degree ?? 1,
            options?.MaxParallelMemory ?? XzDecompressionOptions.DefaultMaxParallelMemory);

        public XzDecompressionOptions Options() => new()
        {
            MaxDictionarySize = MaxDictionarySize,
            IgnoreChecks = IgnoreChecks,
            RejectUnsupportedChecks = RejectUnsupportedChecks,
            MaxDegreeOfParallelism = Degree,
            MaxParallelMemory = MaxParallelMemory,
        };
    }

    private static int Preset(CompressionLevel level) => level switch
    {
        CompressionLevel.Optimal => 6,
        CompressionLevel.Fastest or CompressionLevel.NoCompression => 0,
        CompressionLevel.SmallestSize => 9,
        _ => throw new ArgumentOutOfRangeException(nameof(level), level, "Not a compression level."),
    };

    private void Filled(int read)
    {
        _inputStart = 0;
        _inputEnd = read;
        _ended = read == 0;
        _inputSeen |= read > 0;
    }

    /// <summary>Decodes what input there is into <paramref name="buffer"/>: whether the read is over, with what it wrote.</summary>
    private bool Decode(XzDecoder decoder, Span<byte> buffer, out int written)
    {
        OperationStatus status = decoder.Decompress(_buffer.AsSpan(_inputStart, _inputEnd - _inputStart), buffer, out int consumed, out written);
        _inputStart += consumed;
        if (status == OperationStatus.InvalidData)
        {
            throw Refusal(decoder.LastError);
        }

        if (written > 0)
        {
            return true;
        }

        if (_inputStart < _inputEnd || !_ended)
        {
            return false;
        }

        if (!_inputSeen)
        {
            // Nothing at all, rather than data cut short: read as empty, as .NET's streams and the other
            // libraries' read it. The decoder, whose verdict would be liblzma's refusal, is not asked.
            return true;
        }

        // The end of the underlying stream: between streams, or a verdict, which is final. A read after
        // it finds the decoder refusing, with the same verdict.
        XzError error = decoder.EndOfInput();
        return error == XzError.None ? true : throw Refusal(error);
    }

    /// <summary>The exception for the decoder's verdict, the same however many reads ask.</summary>
    private static InvalidDataException Refusal(XzError error) => new(error == XzError.Truncated
        ? "The .xz data ends inside a stream."
        : $"The data is not valid .xz: {error}.");

    private Stream EnsureOpen() => _stream ?? throw new ObjectDisposedException(nameof(XzStream));

    /// <summary>After an await: the stream disposed of meanwhile fails the operation, whose buffer and codec it left to it.</summary>
    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_stream is null, this);

    /// <summary>
    /// Starts an operation, the only one: another one running, on another thread or asynchronously,
    /// makes it throw. The stream disposed of meanwhile does too, once the operation holds the codec,
    /// so that none runs with a codec gone back to the pool.
    /// </summary>
    private void Begin()
    {
        if (Interlocked.Exchange(ref _operation, 1) != 0)
        {
            ThrowOperationActive();
        }

        if (_stream is null)
        {
            End();
            ThrowIfDisposed();
        }
    }

    private void End() => Volatile.Write(ref _operation, 0);

    /// <summary>Starts the stream's disposal: whether it holds the codec, no operation running.</summary>
    private bool TryBeginDisposal() => Interlocked.CompareExchange(ref _operation, 1, 0) == 0;

    private void EnsureNoOperation()
    {
        if (Volatile.Read(ref _operation) != 0)
        {
            ThrowOperationActive();
        }
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void ThrowOperationActive() =>
        throw new InvalidOperationException("Another operation is still running on this stream, on another thread or asynchronously: one at a time.");
}
