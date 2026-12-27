using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Lz4;

/// <summary>
/// A <see cref="Stream"/> that compresses into, or decompresses from, another one, in the LZ4 frame
/// format: compression through an <see cref="Lz4FrameEncoder"/>, lz4frame's bytes; decompression
/// through an <see cref="Lz4FrameDecoder"/>, frame after frame, skippable ones skipped, as the
/// <c>lz4</c> program reads them. Shaped as ManagedCompressions.Zstd's <c>ZstdStream</c>.
/// </summary>
/// <remarks>
/// <para>
/// Compressing, the stream writes one frame, which <see cref="Flush()"/> ends a block of
/// (<c>LZ4F_flush</c>) and disposing ends (<c>LZ4F_compressEnd</c>), even when nothing was written: the
/// frame is then empty. Each write reaches the encoder in pieces of at most 1 MiB, each an
/// <c>LZ4F_compressUpdate</c>: the frame's bytes are lz4frame's for those calls.
/// </para>
/// <para>
/// Decompressing, a read returns as soon as it has content, rather than wait for more of the
/// underlying stream. The end of the underlying stream ends this one, between frames; inside a frame,
/// it is a truncation, and the read throws <see cref="InvalidDataException"/>, as for any data that is
/// not LZ4. An underlying stream that holds nothing at all ends before the first frame, and reads as
/// empty, as .NET's streams read it.
/// </para>
/// <para>
/// A stream created without an encoder or a decoder of the caller's, nor a dictionary, takes one of its
/// settings from a pool the library keeps, and puts it back once disposed of cleanly, as a new one: a
/// stream per request or per file reuses the buffers of the streams before it rather than allocate its
/// own, a block and 128 KiB for an encoder. A reused codec writes and reads the same bytes as a new one.
/// The pool keeps a few codecs per setting, none holding more than 16 MiB and no more of all settings
/// together than of one, those returned longest ago let go of first, and lets go of those no stream
/// took between two gen 2 collections.
/// </para>
/// <para>
/// Not thread-safe, as streams are not: one operation at a time, synchronous or asynchronous. Another
/// one meanwhile, on any thread, throws <see cref="InvalidOperationException"/>, rather than run the
/// codec twice at once; a disposal meanwhile leaves the running operation its codec and buffers.
/// System.IO.Compression's streams throw so for asynchronous operations.
/// </para>
/// </remarks>
public sealed class Lz4Stream : Stream
{
    /// <summary>The input read from the underlying stream at a time.</summary>
    private const int InputSize = 64 * 1024;

    /// <summary>The largest piece of a write handed to the encoder at a time.</summary>
    private const int WriteChunk = 1 << 20;

    /// <summary>The room <see cref="CopyTo(Stream, int)"/> decodes into: a block of the largest size, decoded there directly.</summary>
    private const int CopySize = 4 << 20;

    private readonly Lz4FrameDecoder? _decoder;

    /// <summary>For the tests: the decoder, null when the stream compresses.</summary>
    internal Lz4FrameDecoder? Decoder => _decoder;
    private readonly Lz4FrameEncoder? _encoder;

    /// <summary>The settings of the codec the stream took from <see cref="CodecPool{TKey, TCodec}"/>, if it did.</summary>
    private readonly EncoderKey? _pooledEncoder;
    private readonly DecoderKey? _pooledDecoder;
    private readonly bool _leaveOpen;
    private Stream? _stream;
    private byte[]? _input;
    private int _inputStart;
    private int _inputEnd;
    private bool _ended;
    private byte[]? _output;
    private int _outputSize;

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
    /// Compresses into <paramref name="stream"/>, with lz4frame's default preferences, or decompresses
    /// from it; the stream disposes of <paramref name="stream"/> with itself.
    /// </summary>
    public Lz4Stream(Stream stream, CompressionMode mode)
        : this(stream, mode, leaveOpen: false)
    {
    }

    /// <summary>Compresses into <paramref name="stream"/>, with lz4frame's default preferences, or decompresses from it.</summary>
    /// <param name="stream">Where the compressed data goes, or comes from.</param>
    /// <param name="mode">Whether the stream compresses or decompresses.</param>
    /// <param name="leaveOpen">Whether <paramref name="stream"/> stays open when this stream is disposed of.</param>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written, or read, as the mode needs.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is neither mode.</exception>
    public Lz4Stream(Stream stream, CompressionMode mode, bool leaveOpen)
    {
        if (mode is not (CompressionMode.Compress or CompressionMode.Decompress))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown compression mode.");
        }

        _stream = Open(stream, mode == CompressionMode.Compress);
        if (mode == CompressionMode.Compress)
        {
            _pooledEncoder = EncoderKey.Default;
            _encoder = Rent(EncoderKey.Default);
        }
        else
        {
            _pooledDecoder = DecoderKey.Default;
            _decoder = Rent(DecoderKey.Default);
        }

        _leaveOpen = leaveOpen;
    }

    /// <summary>
    /// Compresses into <paramref name="stream"/> at <paramref name="level"/>: <see cref="CompressionLevel.Optimal"/>
    /// and <see cref="CompressionLevel.Fastest"/> lz4's default, level 0; <see cref="CompressionLevel.SmallestSize"/>
    /// level 12; <see cref="CompressionLevel.NoCompression"/> the fastest level of all, which stores most
    /// blocks as they are.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> is not a level.</exception>
    public Lz4Stream(Stream stream, CompressionLevel level, bool leaveOpen = false)
    {
        int lz4Level = Level(level);
        _stream = Open(stream, compress: true);
        EncoderKey key = EncoderKey.Default with { Level = lz4Level };
        _pooledEncoder = key;
        _encoder = Rent(key);
        _leaveOpen = leaveOpen;
    }

    /// <summary>Compresses into <paramref name="stream"/> with <paramref name="options"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written.</exception>
    public Lz4Stream(Stream stream, Lz4FrameCompressionOptions options, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        _stream = Open(stream, compress: true);
        _pooledEncoder = EncoderKey.Of(options);
        _encoder = _pooledEncoder is { } key ? Rent(key) : new Lz4FrameEncoder(options);
        _leaveOpen = leaveOpen;
    }

    /// <summary>
    /// Compresses into <paramref name="stream"/> with <paramref name="encoder"/>, which the stream uses from
    /// its current state, and gives back to its owner reset, once disposed of.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> or <paramref name="encoder"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written.</exception>
    public Lz4Stream(Stream stream, Lz4FrameEncoder encoder, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(encoder);
        _stream = Open(stream, compress: true);
        _encoder = encoder;
        _leaveOpen = leaveOpen;
    }

    /// <summary>Decompresses <paramref name="stream"/> with <paramref name="options"/>: a dictionary, the checksums, legacy frames.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be read.</exception>
    public Lz4Stream(Stream stream, Lz4FrameDecompressionOptions options, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        _stream = Open(stream, compress: false);
        _pooledDecoder = DecoderKey.Of(options);
        _decoder = _pooledDecoder is { } key ? Rent(key) : new Lz4FrameDecoder(options);
        _leaveOpen = leaveOpen;
    }

    /// <summary>
    /// Decompresses <paramref name="stream"/> with <paramref name="decoder"/>, which the stream uses from
    /// its current state, and gives back to its owner reset, once disposed of.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> or <paramref name="decoder"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be read.</exception>
    public Lz4Stream(Stream stream, Lz4FrameDecoder decoder, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        _stream = Open(stream, compress: false);
        _decoder = decoder;
        _leaveOpen = leaveOpen;
    }

    /// <summary>The stream the compressed data goes to, or comes from.</summary>
    public Stream BaseStream => _stream ?? throw new ObjectDisposedException(nameof(Lz4Stream));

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
    /// Pledges the size of the content the stream compresses, as <see cref="Lz4FrameEncoder.SetSourceLength"/>,
    /// which the frame declares when the options ask for it; a content of another size is refused, with an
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
    /// Decompresses the rest of the stream into <paramref name="destination"/>, through a buffer as large
    /// as the largest block, which blocks decode straight into.
    /// </summary>
    /// <exception cref="NotSupportedException">The stream compresses.</exception>
    public override void CopyTo(Stream destination, int bufferSize)
    {
        ValidateCopyToArguments(destination, bufferSize);
        Stream stream = Copying();
        Begin();
        byte[]? buffer = null;
        try
        {
            BrokenStream.ThrowIfContentLost(_broken);
            // Rented once the operation has begun, inside the try that ends it.
            buffer = ArrayPool<byte>.Shared.Rent(CopySize);
            while (true)
            {
                bool done = Decode(buffer.AsSpan(0, CopySize), out int written);
                if (written > 0)
                {
                    destination.Write(buffer, 0, written);
                }
                else if (done)
                {
                    return;
                }

                if (!done)
                {
                    Fill(stream.Read(InputBuffer().Span));
                }
            }
        }
        finally
        {
            if (buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            End();
        }
    }

    /// <inheritdoc cref="CopyTo(Stream, int)"/>
    public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
    {
        ValidateCopyToArguments(destination, bufferSize);
        Stream stream = Copying();
        Begin();
        byte[]? buffer = null;
        try
        {
            BrokenStream.ThrowIfContentLost(_broken);
            // Rented once the operation has begun, inside the try that ends it.
            buffer = ArrayPool<byte>.Shared.Rent(CopySize);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool done = Decode(buffer.AsSpan(0, CopySize), out int written);
                if (written > 0)
                {
                    await destination.WriteAsync(buffer.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                    ThrowIfDisposed();
                }
                else if (done)
                {
                    return;
                }

                if (!done)
                {
                    int read = await stream.ReadAsync(InputBuffer(), cancellationToken).ConfigureAwait(false);
                    ThrowIfDisposed();
                    Fill(read);
                }
            }
        }
        finally
        {
            if (buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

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
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Stream stream = Writing();
        Begin();
        try
        {
            BrokenStream.ThrowIfOutputLost(_broken);
            while (!buffer.IsEmpty)
            {
                ReadOnlySpan<byte> piece = buffer[..Math.Min(buffer.Length, WriteChunk)];
                while (true)
                {
                    OperationStatus status = Encode(piece, out int consumed, out int written);
                    WriteOutput(stream, written);
                    piece = piece[consumed..];
                    buffer = buffer[consumed..];
                    if (status == OperationStatus.Done && piece.IsEmpty)
                    {
                        break;
                    }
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
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Stream stream = Writing();
        cancellationToken.ThrowIfCancellationRequested();
        Begin();
        try
        {
            BrokenStream.ThrowIfOutputLost(_broken);
            while (!buffer.IsEmpty)
            {
                ReadOnlyMemory<byte> piece = buffer[..Math.Min(buffer.Length, WriteChunk)];
                while (true)
                {
                    OperationStatus status = Encode(piece.Span, out int consumed, out int written);
                    if (written > 0)
                    {
                        _broken = true;
                        await stream.WriteAsync(_output.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                        _broken = false;
                        ThrowIfDisposed();
                    }

                    piece = piece[consumed..];
                    buffer = buffer[consumed..];
                    if (status == OperationStatus.Done && piece.IsEmpty)
                    {
                        break;
                    }
                }
            }
        }
        finally
        {
            End();
        }
    }

    /// <summary>
    /// Compressing, compresses what was written so far as a block (<c>LZ4F_flush</c>), so that it can be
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
    /// Compressing, ends the frame (<c>LZ4F_compressEnd</c>), then releases the underlying stream, unless
    /// it is left open.
    /// </summary>
    /// <exception cref="InvalidDataException">The content differs from the source length set.</exception>
    /// <remarks>
    /// Disposed of while a read or a write runs, asynchronously or on another thread, the stream leaves
    /// that operation its buffers and its codec, which the garbage collector then takes, rather than
    /// return them to their pools, where the underlying stream could still be filling or sending the
    /// buffers, and another stream would take the codec the operation still uses; nor does it end the
    /// frame, whose bytes would go through the same codec and buffer. An asynchronous operation then
    /// fails with an <see cref="ObjectDisposedException"/> once the underlying stream completes it. Nor
    /// does it end the frame once the underlying stream threw from a write, cancelled or failed: that
    /// write's bytes are lost, and the frame is left cut short, which readers refuse, rather than whole
    /// without them.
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

    private static int Level(CompressionLevel level) => level switch
    {
        CompressionLevel.Optimal => 0,
        CompressionLevel.Fastest => 0,
        CompressionLevel.NoCompression => Lz4Compressor.MinLevel,
        CompressionLevel.SmallestSize => Lz4Compressor.MaxLevel,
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

    private bool OperationActive => Volatile.Read(ref _operation) != 0;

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
        if (OperationActive)
        {
            ThrowOperationActive();
        }
    }

    [DoesNotReturn]
    private static void ThrowOperationActive() =>
        throw new InvalidOperationException("Another operation is still running on this stream, on another thread or asynchronously: one at a time.");

    /// <summary>
    /// The stream, let go of: returned to be disposed of unless left open; the buffers and the codec
    /// returned when the disposal <paramref name="holds"/> them, no operation using them. Once only.
    /// </summary>
    private Stream? Release(bool ended, bool holds)
    {
        Stream? stream = _stream;
        if (stream is null)
        {
            return null;
        }

        _stream = null;
        if (holds)
        {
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
                if (_pooledEncoder is { } encoderKey)
                {
                    CodecPool<EncoderKey, Lz4FrameEncoder>.Return(encoderKey, _encoder!);
                }
                else if (_pooledDecoder is { } decoderKey)
                {
                    CodecPool<DecoderKey, Lz4FrameDecoder>.Return(decoderKey, _decoder!);
                }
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

    private void WriteOutput(Stream stream, int written)
    {
        if (written > 0)
        {
            _broken = true;
            stream.Write(_output.AsSpan(0, written));
            _broken = false;
        }
    }

    /// <summary>The output buffer, for the encoder to compress into: room for a whole piece of a write.</summary>
    private Span<byte> OutputBuffer()
    {
        if (_output is null)
        {
            _outputSize = (int)_encoder!.GetMaxCompressedLength(WriteChunk);
            _output = ArrayPool<byte>.Shared.Rent(_outputSize);
        }

        return _output.AsSpan(0, _outputSize);
    }

    /// <summary><see cref="Lz4FrameEncoder.Compress"/>, not final, into the output buffer.</summary>
    private OperationStatus Encode(ReadOnlySpan<byte> source, out int consumed, out int written)
    {
        _broken = true;
        OperationStatus status = _encoder!.Compress(source, OutputBuffer(), out consumed, out written, isFinalBlock: false);
        _broken = false;
        return Checked(status);
    }

    /// <summary><see cref="Lz4FrameEncoder.Flush"/>, into the output buffer.</summary>
    private OperationStatus EncodeFlush(out int written)
    {
        _broken = true;
        OperationStatus status = _encoder!.Flush(OutputBuffer(), out written);
        _broken = false;
        return Checked(status);
    }

    /// <summary>The final <see cref="Lz4FrameEncoder.Compress"/>, of nothing more, into the output buffer.</summary>
    private OperationStatus EndFrame(out int written)
    {
        _broken = true;
        OperationStatus status = _encoder!.Compress(default, OutputBuffer(), out _, out written, isFinalBlock: true);
        _broken = false;
        return Checked(status);
    }

    private static OperationStatus Checked(OperationStatus status) =>
        status != OperationStatus.InvalidData
            ? status
            : throw new InvalidDataException("The content differs from the source length set, which the frame declares.");

    /// <summary>Decodes what the input holds into <paramref name="buffer"/>.</summary>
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
                _input.AsSpan(_inputStart, _inputEnd - _inputStart), buffer[written..], out int consumed, out int wrote);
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
                            ? throw new InvalidDataException("The LZ4 stream ends inside a frame.")
                            : true;
                    }

                    return false;

                default:
                    throw new InvalidDataException($"The data is not valid LZ4: {_decoder.LastError}.");
            }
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

    private static Lz4FrameEncoder Rent(EncoderKey key) => CodecPool<EncoderKey, Lz4FrameEncoder>.Rent(key) ?? new Lz4FrameEncoder(key.Options());

    private static Lz4FrameDecoder Rent(DecoderKey key) => CodecPool<DecoderKey, Lz4FrameDecoder>.Rent(key) ?? new Lz4FrameDecoder(key.Options());

    /// <summary>An encoder's settings, those of <see cref="Lz4FrameCompressionOptions"/> but a dictionary, whose encoders are not kept.</summary>
    private readonly record struct EncoderKey(
        int Level, Lz4BlockSize BlockSize, bool IndependentBlocks, bool ContentChecksum, bool BlockChecksum, bool WriteContentSize, uint DictionaryId,
        bool AutoFlush, bool FavorDecompressionSpeed)
    {
        /// <summary>The key of lz4frame's default preferences, which a stream created without options takes without an options object of its own.</summary>
        public static readonly EncoderKey Default = Of(new Lz4FrameCompressionOptions())!.Value;

        public static EncoderKey? Of(Lz4FrameCompressionOptions options) => options.Dictionary.IsEmpty
            ? new EncoderKey(options.Level, options.BlockSize, options.IndependentBlocks, options.ContentChecksum, options.BlockChecksum, options.WriteContentSize,
                options.DictionaryId, options.AutoFlush, options.FavorDecompressionSpeed)
            : null;

        public Lz4FrameCompressionOptions Options() => new()
        {
            Level = Level,
            BlockSize = BlockSize,
            IndependentBlocks = IndependentBlocks,
            ContentChecksum = ContentChecksum,
            BlockChecksum = BlockChecksum,
            WriteContentSize = WriteContentSize,
            DictionaryId = DictionaryId,
            AutoFlush = AutoFlush,
            FavorDecompressionSpeed = FavorDecompressionSpeed,
        };
    }

    /// <summary>
    /// A decoder's settings, those of <see cref="Lz4FrameDecompressionOptions"/> but a dictionary, whose
    /// decoders are not kept; the degree as the decoder takes it, 0 and less the processors.
    /// </summary>
    private readonly record struct DecoderKey(bool VerifyBlockChecksums, bool VerifyContentChecksum, bool LegacyFrames, int Degree)
    {
        /// <summary>The key of the default options, which a stream created without options takes without an options object of its own.</summary>
        public static readonly DecoderKey Default = Of(new Lz4FrameDecompressionOptions())!.Value;

        public static DecoderKey? Of(Lz4FrameDecompressionOptions options) => options.Dictionary.IsEmpty
            ? new DecoderKey(
                options.VerifyBlockChecksums,
                options.VerifyContentChecksum,
                options.LegacyFrames,
                options.MaxDegreeOfParallelism > 0 ? options.MaxDegreeOfParallelism : Environment.ProcessorCount)
            : null;

        public Lz4FrameDecompressionOptions Options() => new()
        {
            VerifyBlockChecksums = VerifyBlockChecksums,
            VerifyContentChecksum = VerifyContentChecksum,
            LegacyFrames = LegacyFrames,
            MaxDegreeOfParallelism = Degree,
        };
    }
}
