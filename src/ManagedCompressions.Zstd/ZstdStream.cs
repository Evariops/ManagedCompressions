using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using ManagedCompressions.Internal;
using ManagedCompressions.Zstd.Internal;

namespace ManagedCompressions.Zstd;

/// <summary>
/// A <see cref="Stream"/> that compresses into, or decompresses from, another one, shaped as
/// System.IO.Compression's <c>ZstandardStream</c>: compression through a <see cref="ZstdEncoder"/>, the
/// frames of libzstd's streaming compressor, byte for byte; decompression through a
/// <see cref="ZstdDecoder"/>, frame after frame, skippable ones skipped.
/// </summary>
/// <remarks>
/// <para>
/// Compressing, the stream writes one frame, which <see cref="Flush()"/> ends a block of
/// (<c>ZSTD_e_flush</c>) and disposing ends (<c>ZSTD_e_end</c>), even when nothing was written:
/// the frame is then empty. Its bytes are those of <c>ZstandardStream</c> for the same writes and flushes.
/// </para>
/// <para>
/// Decompressing, a read returns as soon as it has content, rather than wait for more of the
/// underlying stream. The end of the underlying stream ends this one, between frames; inside a frame,
/// it is a truncation, and the read throws <see cref="InvalidDataException"/>, as for any data that is
/// not Zstandard. An underlying stream that holds nothing at all ends before the first frame, and reads as
/// empty, as .NET's streams read it.
/// </para>
/// <para>
/// A stream created without an encoder or a decoder of the caller's takes one, of its settings, from a
/// pool the library keeps, and puts it back, reset, once disposed of cleanly: a stream per request or
/// per file reuses the tables and buffers of the streams before it rather than allocate its own, some
/// megabytes for an encoder. A reused codec writes and reads the same bytes as a new one. The pool keeps
/// a few codecs per setting, a <see cref="ZstdDictionary"/> among them but not a dictionary's bytes,
/// none holding more than 16 MiB and no more of all settings together than of one, those returned
/// longest ago let go of first, and lets go of those no stream took between two gen 2 collections.
/// </para>
/// <para>
/// Not thread-safe, as streams are not: one operation at a time, synchronous or asynchronous. Another
/// one meanwhile, on any thread, throws <see cref="InvalidOperationException"/>, rather than run the
/// codec twice at once; a disposal meanwhile leaves the running operation its codec and buffers.
/// System.IO.Compression's streams throw so for asynchronous operations.
/// </para>
/// </remarks>
public sealed class ZstdStream : Stream
{
    /// <summary>The input read from the underlying stream at a time: a block and its header.</summary>
    private const int InputSize = (128 * 1024) + 3;

    /// <summary>
    /// The output handed to the encoder at a time: room for any block it compresses, the largest a
    /// byte over 128 KiB (<see cref="ZstdEncoder"/> gathers a pledged block of exactly that size a byte
    /// further), so that it compresses straight into it.
    /// </summary>
    private static readonly int OutputSize = (int)ZstdEncoder.GetMaxCompressedLength((128 * 1024) + 1);

    private readonly ZstdDecoder? _decoder;
    private readonly ZstdEncoder? _encoder;

    /// <summary>
    /// The settings the encoder was taken from <see cref="CodecPool"/> under, and goes back under once the
    /// stream ends; null when the encoder is the caller's, or a dictionary's.
    /// </summary>
    private readonly CodecPool.EncoderKey? _pooledEncoder;

    /// <summary>As <see cref="_pooledEncoder"/>, for the decoder.</summary>
    private readonly CodecPool.DecoderKey? _pooledDecoder;

    private readonly bool _leaveOpen;
    private Stream? _stream;
    private byte[]? _input;
    private int _inputStart;
    private int _inputEnd;
    private bool _ended;
    private byte[]? _output;

    /// <summary>1 while an operation runs, synchronous or asynchronous, disposal included; 0 otherwise.</summary>
    private int _operation;

    /// <summary>
    /// Whether a call failed in its middle, for good. Compressing: the underlying stream threw from a write,
    /// which took its bytes in part or not at all, or the encoder threw, from an allocation. Nothing more is
    /// written then: the next writes and flushes throw, and the disposal leaves the output without its end,
    /// which a reader refuses, rather than end one that lacks some of its bytes. Decompressing: the decoder
    /// threw, and the next reads do, which would otherwise go on without what it had decoded. Set for the
    /// time of each such call.
    /// </summary>
    private bool _broken;

    /// <summary>
    /// Compresses into <paramref name="stream"/>, at the default level, or decompresses from it; the stream
    /// disposes of <paramref name="stream"/> with itself.
    /// </summary>
    /// <param name="stream">Where the compressed data goes, or comes from.</param>
    /// <param name="mode">Whether the stream compresses or decompresses.</param>
    public ZstdStream(Stream stream, CompressionMode mode)
        : this(stream, mode, leaveOpen: false)
    {
    }

    /// <summary>Compresses into <paramref name="stream"/>, at the default level, or decompresses from it.</summary>
    /// <param name="stream">Where the compressed data goes, or comes from.</param>
    /// <param name="mode">Whether the stream compresses or decompresses.</param>
    /// <param name="leaveOpen">Whether <paramref name="stream"/> stays open when this stream is disposed of.</param>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written, or read, as the mode needs.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is neither mode.</exception>
    public ZstdStream(Stream stream, CompressionMode mode, bool leaveOpen)
    {
        if (mode is not (CompressionMode.Compress or CompressionMode.Decompress))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown compression mode.");
        }

        // The stream checked before a codec is taken from the pool, which a refused stream would not give back.
        _stream = Open(stream, mode == CompressionMode.Compress);
        if (mode == CompressionMode.Compress)
        {
            _pooledEncoder = CodecPool.EncoderKey.Of(ZstdCompressor.DefaultLevel);
            _encoder = CodecPool.RentEncoder(_pooledEncoder.Value, null);
        }
        else
        {
            _pooledDecoder = new CodecPool.DecoderKey(ZstdDecompressionOptions.DefaultMaxWindowLog, null);
            _decoder = CodecPool.RentDecoder(_pooledDecoder.Value);
        }

        _leaveOpen = leaveOpen;
    }

    /// <summary>
    /// Compresses into <paramref name="stream"/> at <paramref name="level"/>: <see cref="CompressionLevel.Optimal"/>
    /// the default level, <see cref="CompressionLevel.Fastest"/> level 1, <see cref="CompressionLevel.SmallestSize"/>
    /// level 22, and <see cref="CompressionLevel.NoCompression"/> the fastest level of all, which stores the
    /// content nearly as it is, as System.IO.Compression's <c>ZstandardStream</c> maps them.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> is not a level.</exception>
    public ZstdStream(Stream stream, CompressionLevel level, bool leaveOpen = false)
    {
        CodecPool.EncoderKey key = CodecPool.EncoderKey.Of(Level(level));
        _stream = Open(stream, compress: true);
        _pooledEncoder = key;
        _encoder = CodecPool.RentEncoder(key, null);
        _leaveOpen = leaveOpen;
    }

    /// <summary>Compresses into <paramref name="stream"/> with <paramref name="options"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written.</exception>
    public ZstdStream(Stream stream, ZstdCompressionOptions options, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        _stream = Open(stream, compress: true);
        _pooledEncoder = CodecPool.EncoderKey.Of(options);
        _encoder = _pooledEncoder is { } key ? CodecPool.RentEncoder(key, options) : new ZstdEncoder(options);
        _leaveOpen = leaveOpen;
    }

    /// <summary>
    /// Compresses into <paramref name="stream"/> with <paramref name="encoder"/>, which the stream uses from
    /// its current state, and gives back to its owner reset, once disposed of.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> or <paramref name="encoder"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written.</exception>
    public ZstdStream(Stream stream, ZstdEncoder encoder, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(encoder);
        _stream = Open(stream, compress: true);
        _encoder = encoder;
        _leaveOpen = leaveOpen;
    }

    /// <summary>Decompresses <paramref name="stream"/> with <paramref name="options"/>: a dictionary, a window limit.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be read.</exception>
    /// <exception cref="InvalidDataException">The dictionary has the zstd format but invalid tables.</exception>
    public ZstdStream(Stream stream, ZstdDecompressionOptions options, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.PreparedDictionary is not null && !options.Dictionary.IsEmpty)
        {
            throw new ArgumentException("A dictionary is given as bytes or prepared, not both.", nameof(options));
        }

        _stream = Open(stream, compress: false);
        _pooledDecoder = CodecPool.DecoderKey.Of(options);
        _decoder = _pooledDecoder is { } key ? CodecPool.RentDecoder(key) : new ZstdDecoder(options);
        _leaveOpen = leaveOpen;
    }

    /// <summary>
    /// Decompresses <paramref name="stream"/> with <paramref name="decoder"/>, which the stream uses from
    /// its current state, and gives back to its owner reset, once disposed of.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> or <paramref name="decoder"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be read.</exception>
    public ZstdStream(Stream stream, ZstdDecoder decoder, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        _stream = Open(stream, compress: false);
        _decoder = decoder;
        _leaveOpen = leaveOpen;
    }

    /// <summary>The stream the compressed data goes to, or comes from.</summary>
    public Stream BaseStream => _stream ?? throw new ObjectDisposedException(nameof(ZstdStream));

    /// <inheritdoc/>
    public override bool CanRead => _decoder is not null && _stream is { CanRead: true };

    /// <inheritdoc/>
    public override bool CanWrite => _encoder is not null && _stream is { CanWrite: true };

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

    /// <summary>
    /// Pledges the size of the content the stream compresses, which the frame then declares, as
    /// <see cref="ZstdEncoder.SetSourceLength"/>; a content of another size is refused, with an
    /// <see cref="InvalidDataException"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
    /// <exception cref="InvalidOperationException">The stream decompresses, or has begun its frame.</exception>
    public void SetSourceLength(long length)
    {
        ObjectDisposedException.ThrowIf(_stream is null, this);
        if (_encoder is null)
        {
            throw new InvalidOperationException("A decompression stream has no source length to set.");
        }

        Begin();
        try
        {
            _encoder.SetSourceLength(length);
        }
        finally
        {
            End();
        }
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">The stream compresses.</exception>
    public override int Read(Span<byte> buffer)
    {
        Stream stream = Reading();
        if (buffer.IsEmpty)
        {
            return 0;
        }

        Begin();
        try
        {
            BrokenStream.ThrowIfContentLost(_broken);
            while (true)
            {
                if (Decode(buffer, out int written))
                {
                    return written;
                }

                Fill(stream.Read(InputBuffer().Span));
            }
        }
        finally
        {
            End();
        }
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">The stream compresses.</exception>
    public override int ReadByte()
    {
        Span<byte> one = stackalloc byte[1];
        return Read(one) == 0 ? -1 : one[0];
    }

    /// <summary>
    /// Decompresses the rest of the stream into <paramref name="destination"/>, written straight from
    /// the decoder's window rather than copied through a buffer first.
    /// </summary>
    /// <exception cref="NotSupportedException">The stream compresses.</exception>
    public override void CopyTo(Stream destination, int bufferSize)
    {
        ValidateCopyToArguments(destination, bufferSize);
        Stream stream = Copying();
        Begin();
        try
        {
            BrokenStream.ThrowIfContentLost(_broken);
            while (true)
            {
                OperationStatus status = DecodeInWindow(out ReadOnlyMemory<byte> content);
                if (!content.IsEmpty)
                {
                    destination.Write(content.Span);
                }

                if (status == OperationStatus.NeedMoreData)
                {
                    if (_ended)
                    {
                        return;
                    }

                    Fill(stream.Read(InputBuffer().Span));
                }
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
        Stream stream = Copying();
        Begin();
        try
        {
            BrokenStream.ThrowIfContentLost(_broken);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                OperationStatus status = DecodeInWindow(out ReadOnlyMemory<byte> content);
                if (!content.IsEmpty)
                {
                    await destination.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                    ThrowIfDisposed();
                }

                if (status == OperationStatus.NeedMoreData)
                {
                    if (_ended)
                    {
                        return;
                    }

                    int read = await stream.ReadAsync(InputBuffer(), cancellationToken).ConfigureAwait(false);
                    ThrowIfDisposed();
                    Fill(read);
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
    /// <exception cref="InvalidOperationException">The stream compresses.</exception>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Stream stream = Reading();
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty)
        {
            return 0;
        }

        Begin();
        try
        {
            BrokenStream.ThrowIfContentLost(_broken);
            while (true)
            {
                if (Decode(buffer.Span, out int written))
                {
                    return written;
                }

                int read = await stream.ReadAsync(InputBuffer(), cancellationToken).ConfigureAwait(false);
                ThrowIfDisposed();
                Fill(read);
            }
        }
        finally
        {
            End();
        }
    }

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        Write(buffer.AsSpan(offset, count));
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">The stream decompresses.</exception>
    /// <exception cref="InvalidDataException">The content goes past the source length set.</exception>
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Stream stream = Writing();
        Begin();
        try
        {
            BrokenStream.ThrowIfOutputLost(_broken);
            while (true)
            {
                OperationStatus status = Encode(buffer, out int consumed, out int written);
                WriteOutput(stream, written);
                buffer = buffer.Slice(consumed);
                if (status == OperationStatus.Done)
                {
                    return;
                }
            }
        }
        finally
        {
            End();
        }
    }

    /// <inheritdoc/>
    public override void WriteByte(byte value) => Write([value]);

    /// <inheritdoc/>
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">The stream decompresses.</exception>
    /// <exception cref="InvalidDataException">The content goes past the source length set.</exception>
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Stream stream = Writing();
        cancellationToken.ThrowIfCancellationRequested();
        Begin();
        try
        {
            BrokenStream.ThrowIfOutputLost(_broken);
            while (true)
            {
                OperationStatus status = Encode(buffer.Span, out int consumed, out int written);
                if (written > 0)
                {
                    _broken = true;
                    await stream.WriteAsync(_output.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                    _broken = false;
                    ThrowIfDisposed();
                }

                buffer = buffer.Slice(consumed);
                if (status == OperationStatus.Done)
                {
                    return;
                }
            }
        }
        finally
        {
            End();
        }
    }

    /// <summary>
    /// Compressing, ends a block with what was written so far (<c>ZSTD_e_flush</c>), so that it can be
    /// decoded without the rest, and flushes the underlying stream. Decompressing, does nothing.
    /// </summary>
    public override void Flush()
    {
        ThrowIfDisposed();
        EnsureNoOperation();
        if (_encoder is null)
        {
            return;
        }

        Stream stream = _stream;
        Begin();
        try
        {
            BrokenStream.ThrowIfOutputLost(_broken);
            OperationStatus status;
            do
            {
                status = EncodeFlush(out int written);
                WriteOutput(stream, written);
            }
            while (status != OperationStatus.Done);

            stream.Flush();
        }
        finally
        {
            End();
        }
    }

    /// <inheritdoc cref="Flush()"/>
    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        EnsureNoOperation();
        cancellationToken.ThrowIfCancellationRequested();
        if (_encoder is null)
        {
            return;
        }

        Stream stream = _stream;
        Begin();
        try
        {
            BrokenStream.ThrowIfOutputLost(_broken);
            OperationStatus status;
            do
            {
                status = EncodeFlush(out int written);
                if (written > 0)
                {
                    _broken = true;
                    await stream.WriteAsync(_output.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                    _broken = false;
                    ThrowIfDisposed();
                }
            }
            while (status != OperationStatus.Done);

            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            End();
        }
    }

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>
    /// Compressing, ends the frame (<c>ZSTD_e_end</c>), then releases the underlying stream, unless it is
    /// left open.
    /// </summary>
    /// <exception cref="InvalidDataException">The content differs from the source length set.</exception>
    /// <remarks>
    /// Disposed of while a read or a write runs, asynchronously or on another thread, the stream leaves
    /// that operation its buffers and its codec, which the garbage collector then takes, rather than
    /// return them to their pools, where the underlying stream could still be filling or sending the
    /// buffers, and another stream would take the codec the operation still uses; nor does it end the
    /// frame, whose bytes would go through the same codec and buffer. An asynchronous operation then fails
    /// with an <see cref="ObjectDisposedException"/> once the underlying stream completes it. Nor does it
    /// end the frame once the underlying stream threw from a write, cancelled or failed: that write's
    /// bytes are lost, and the frame is left cut short, which readers refuse, rather than whole without
    /// them.
    /// </remarks>
    protected override void Dispose(bool disposing)
    {
        bool holds = TryBeginDisposal();
        bool ended = false;
        try
        {
            if (disposing && holds && !_broken && _stream is { } stream && _encoder is not null)
            {
                OperationStatus status;
                do
                {
                    status = EndFrame(out int written);
                    WriteOutput(stream, written);
                }
                while (status != OperationStatus.Done);
            }

            ended = !_broken;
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

    /// <inheritdoc cref="Dispose(bool)"/>
    public override async ValueTask DisposeAsync()
    {
        bool holds = TryBeginDisposal();
        bool ended = false;
        try
        {
            if (holds && !_broken && _stream is { } stream && _encoder is not null)
            {
                OperationStatus status;
                do
                {
                    status = EndFrame(out int written);
                    if (written > 0)
                    {
                        await stream.WriteAsync(_output.AsMemory(0, written)).ConfigureAwait(false);
                    }
                }
                while (status != OperationStatus.Done);
            }

            ended = !_broken;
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

    private static Stream Open(Stream stream, bool compress)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (compress ? !stream.CanWrite : !stream.CanRead)
        {
            throw new ArgumentException(compress ? "The stream cannot be written." : "The stream cannot be read.", nameof(stream));
        }

        return stream;
    }

    /// <summary>System.IO.Compression's <c>ZstandardStream</c> mapping of <see cref="CompressionLevel"/>.</summary>
    private static int Level(CompressionLevel level) => level switch
    {
        CompressionLevel.Optimal => ZstdCompressor.DefaultLevel,
        CompressionLevel.Fastest => 1,
        CompressionLevel.NoCompression => ZstdCompressor.MinLevel,
        CompressionLevel.SmallestSize => ZstdCompressor.MaxLevel,
        _ => throw new ArgumentOutOfRangeException(nameof(level), level, "Unknown compression level."),
    };

    private Stream Reading()
    {
        ThrowIfDisposed();
        EnsureNoOperation();
        return _decoder is not null ? _stream : throw new InvalidOperationException("A compression stream cannot be read.");
    }

    /// <summary>
    /// <see cref="Reading"/> for a copy: a stream that compresses does not support it, which is how
    /// <see cref="Stream.CopyTo(Stream, int)"/> and System.IO.Compression's streams refuse it.
    /// </summary>
    private Stream Copying()
    {
        ThrowIfDisposed();
        EnsureNoOperation();
        return _decoder is not null ? _stream : throw new NotSupportedException("A compression stream cannot be read.");
    }

    private Stream Writing()
    {
        ThrowIfDisposed();
        EnsureNoOperation();
        return _encoder is not null ? _stream : throw new InvalidOperationException("A decompression stream cannot be written.");
    }

    [MemberNotNull(nameof(_stream))]
    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_stream is null, this);

    /// <summary>Whether a read, write, flush or copy is running, synchronous or asynchronous, or the disposal.</summary>
    private bool OperationActive => Volatile.Read(ref _operation) != 0;

    /// <summary>
    /// An operation begins: none may run beside it, synchronous or asynchronous, which a second one would
    /// corrupt, the codec and the buffers being the stream's own. The stream disposed of meanwhile makes it
    /// throw, once it holds the codec, so that none runs with a codec gone back to the pool.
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
        if (OperationActive)
        {
            ThrowOperationActive();
        }
    }

    [DoesNotReturn]
    private static void ThrowOperationActive() =>
        throw new InvalidOperationException("Another operation is still running on this stream, on another thread or asynchronously: one at a time.");

    /// <summary>
    /// The stream, let go of: returned to be disposed of unless left open; the buffers returned, and the
    /// codec the stream took from <see cref="CodecPool"/>, when it <paramref name="ended"/> cleanly. Once
    /// only: a stream let go of has nothing left to release. Disposed of during an asynchronous operation,
    /// the stream leaves that operation its buffers and its codec, which then go to the garbage collector.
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

        Return(ref _input);
        Return(ref _output);
        if (_pooledEncoder is null && _pooledDecoder is null)
        {
            // Its owner's, given back at rest: left in the middle of a frame, by a lost write or a read that
            // stopped before the end, it would go on with that frame in the next stream.
            _encoder?.Reset();
            _decoder?.Reset();
        }
        else if (ended)
        {
            if (_pooledEncoder is { } key)
            {
                CodecPool.Return(key, _encoder!);
            }
            else if (_pooledDecoder is { } decoderKey)
            {
                CodecPool.Return(decoderKey, _decoder!);
            }
        }

        return _leaveOpen ? null : stream;

        static void Return(ref byte[]? buffer)
        {
            if (buffer is { } rented)
            {
                buffer = null;
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>
    /// What the encoder wrote, passed on: nothing when it wrote nothing, as most writes smaller than a
    /// block do, rather than an empty write the underlying stream would still pay for.
    /// </summary>
    private void WriteOutput(Stream stream, int written)
    {
        if (written > 0)
        {
            _broken = true;
            stream.Write(_output.AsSpan(0, written));
            _broken = false;
        }
    }

    /// <summary>The output buffer, for the encoder to compress into.</summary>
    private Span<byte> OutputBuffer() => (_output ??= ArrayPool<byte>.Shared.Rent(OutputSize)).AsSpan(0, OutputSize);

    /// <summary><see cref="ZstdEncoder.Compress"/>, not final, into the output buffer.</summary>
    private OperationStatus Encode(ReadOnlySpan<byte> source, out int consumed, out int written)
    {
        _broken = true;
        OperationStatus status = _encoder!.Compress(source, OutputBuffer(), out consumed, out written, isFinalBlock: false);
        _broken = false;
        return Checked(status);
    }

    /// <summary><see cref="ZstdEncoder.Flush"/>, into the output buffer.</summary>
    private OperationStatus EncodeFlush(out int written)
    {
        _broken = true;
        OperationStatus status = _encoder!.Flush(OutputBuffer(), out written);
        _broken = false;
        return Checked(status);
    }

    /// <summary>The final <see cref="ZstdEncoder.Compress"/>, of nothing more, into the output buffer.</summary>
    private OperationStatus EndFrame(out int written)
    {
        _broken = true;
        OperationStatus status = _encoder!.Compress(default, OutputBuffer(), out _, out written, isFinalBlock: true);
        _broken = false;
        return Checked(status);
    }

    /// <summary>The encoder's status, but its refusal of a content that differs from the source length set.</summary>
    private static OperationStatus Checked(OperationStatus status) =>
        status != OperationStatus.InvalidData
            ? status
            : throw new InvalidDataException("The content differs from the source length set, which the frame declares.");

    /// <summary>
    /// Decodes what the input holds into <paramref name="buffer"/>.
    /// </summary>
    /// <returns>
    /// Whether the read can return: some content written, the stream ended, or the buffer full; false
    /// when the input must be filled first.
    /// </returns>
    private bool Decode(Span<byte> buffer, out int written)
    {
        written = 0;
        while (true)
        {
            _broken = true;
            OperationStatus status = _decoder!.Decompress(
                _input.AsSpan(_inputStart, _inputEnd - _inputStart), buffer.Slice(written), out int consumed, out int wrote);
            _broken = false;
            _inputStart += consumed;
            written += wrote;
            switch (status)
            {
                case OperationStatus.Done:
                    // The next frame, while there is input and room for its content.
                    if (written == buffer.Length || (_inputStart == _inputEnd && (written > 0 || _ended)))
                    {
                        return written > 0 || _ended;
                    }

                    break;

                case OperationStatus.DestinationTooSmall:
                    return true;

                case OperationStatus.NeedMoreData:
                    if (written > 0)
                    {
                        return true;
                    }

                    if (_ended)
                    {
                        return _decoder.InFrame
                            ? throw new InvalidDataException("The Zstandard stream ends inside a frame.")
                            : true;
                    }

                    return false;

                default:
                    throw new InvalidDataException($"The data is not valid Zstandard: {_decoder.LastError}.");
            }
        }
    }

    /// <summary>
    /// Decodes what the input holds into the decoder's window, for <see cref="CopyTo(Stream, int)"/>.
    /// </summary>
    /// <returns>
    /// <see cref="OperationStatus.NeedMoreData"/> when the input must be filled first, unless the
    /// stream has ended between frames; any other status, to be called again.
    /// </returns>
    private OperationStatus DecodeInWindow(out ReadOnlyMemory<byte> content)
    {
        _broken = true;
        OperationStatus status = _decoder!.DecompressInWindow(_input.AsSpan(_inputStart, _inputEnd - _inputStart), out int consumed, out content);
        _broken = false;
        _inputStart += consumed;
        switch (status)
        {
            case OperationStatus.Done:
            case OperationStatus.DestinationTooSmall:
                return status;

            case OperationStatus.NeedMoreData:
                // The window's content is out before the decoder asks for more: none comes with it.
                return _ended && _decoder.InFrame
                    ? throw new InvalidDataException("The Zstandard stream ends inside a frame.")
                    : status;

            default:
                throw new InvalidDataException($"The data is not valid Zstandard: {_decoder.LastError}.");
        }
    }

    /// <summary>The input buffer, emptied, for the next read of the underlying stream.</summary>
    private Memory<byte> InputBuffer()
    {
        _input ??= ArrayPool<byte>.Shared.Rent(InputSize);
        _inputStart = 0;
        _inputEnd = 0;
        return _input.AsMemory(0, InputSize);
    }

    /// <summary>Takes the result of a read of the underlying stream: its byte count, 0 at its end.</summary>
    private void Fill(int read)
    {
        _inputEnd = read;
        _ended = read == 0;
    }
}
