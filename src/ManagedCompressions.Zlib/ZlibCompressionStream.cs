using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Zlib;

/// <summary>
/// A <see cref="Stream"/> that compresses into, or decompresses from, another one, in raw DEFLATE, zlib or
/// gzip: a managed <c>DeflateStream</c>, <c>ZLibStream</c> and <c>GZipStream</c> in one, the format
/// <see cref="ZlibFormat"/> names.
/// </summary>
/// <remarks>
/// <para>
/// Compressing, the stream writes one stream through a <see cref="ZlibStreamEncoder"/>, which
/// <see cref="Flush()"/> makes decodable up to there (a sync flush) and disposing ends, even when nothing
/// was written. <see cref="CompressionLevel.NoCompression"/> is level 0, <see cref="CompressionLevel.Fastest"/>
/// level 1, <see cref="CompressionLevel.Optimal"/> level 6 and <see cref="CompressionLevel.SmallestSize"/>
/// level 9, as .NET maps them.
/// </para>
/// <para>
/// Decompressing, a read returns as soon as it has content, rather than wait for more of the underlying
/// stream. A read of less than 64 KiB decodes that much of what has arrived, and the next reads take
/// the rest: reads of a hundred bytes go about as fast as large ones. A gzip stream may hold several
/// members, read one after the other as one content, as <c>GZipStream</c> reads them; what follows the
/// last member and does not begin another, padding or other data, ends the stream and is left unread, as
/// gzip and <c>GZipStream</c> leave it. Invalid data throws <see cref="InvalidDataException"/>, with
/// zlib-ng's reason, and so does a stream that the underlying stream ends inside: unlike .NET's streams,
/// which end quietly there, a truncated stream is an error. An underlying stream that holds nothing at
/// all reads as empty, as .NET's streams and the other libraries' streams read it: an empty HTTP body
/// that says it is compressed. A zlib stream that needs a preset dictionary is refused.
/// Once the stream has ended, a seekable underlying stream is moved back to just after it.
/// </para>
/// <para>
/// A stream takes an encoder or a decoder of its settings from a pool the library keeps, and puts it back,
/// reset, once disposed of cleanly: a stream per request or per file reuses the tables and buffers of the
/// streams before it rather than allocate its own. A reused codec writes and reads the same bytes as a new
/// one. The pool keeps a few codecs per setting, no more of all settings together than of one, those
/// returned longest ago let go of first, and lets go of those no stream took between two gen 2
/// collections. Its buffer, 64 KiB, or 128 KiB once a read is small, is rented from the shared array pool.
/// </para>
/// <para>
/// Not thread-safe, as streams are not: one operation at a time, synchronous or asynchronous. Another one
/// meanwhile, on any thread, throws <see cref="InvalidOperationException"/>, rather than run the codec
/// twice at once; a disposal meanwhile leaves the running operation its codec and buffers.
/// </para>
/// </remarks>
public sealed class ZlibCompressionStream : Stream
{
    /// <summary>
    /// The input read from the underlying stream at a time, the output handed to it, and the least content
    /// decoded at a time. A smaller read takes its part of it, and the next ones the rest: the decoder
    /// slows down over the last few hundred bytes of a room, and copies its first matches from its history.
    /// </summary>
    private const int BufferSize = 64 * 1024;

    /// <summary>The content <see cref="CopyTo(Stream, int)"/> decodes at a time.</summary>
    private const int CopySize = 256 * 1024;

    /// <summary>The two bytes a gzip member begins with (RFC 1952, ID1 and ID2).</summary>
    private const byte GzipId1 = 0x1F;
    private const byte GzipId2 = 0x8B;

    private readonly ZlibStreamDecoder? _decoder;
    private readonly ZlibStreamEncoder? _encoder;

    private readonly bool _leaveOpen;
    private Stream? _stream;

    /// <summary>The input or the output, and after it, once a read was small, the content decoded ahead.</summary>
    private byte[]? _buffer;
    private int _inputStart;
    private int _inputEnd;

    /// <summary>The content decoded and not read yet, in <see cref="_buffer"/>.</summary>
    private int _contentStart;
    private int _contentEnd;
    private bool _ended;

    /// <summary>Whether the decoder has ended the stream, the underlying stream moved back if it can be.</summary>
    private bool _finished;

    /// <summary>Whether a gzip member has ended: the input after it begins another, or is not gzip's and ends the stream.</summary>
    private bool _memberEnded;

    /// <summary>
    /// Whether the input after a gzip member is, so far, the first of a member's two identification
    /// bytes alone: the next read keeps it, and the byte that follows tells whether a member begins.
    /// </summary>
    private bool _awaitsSecondByte;

    /// <summary>Whether the underlying stream has given a byte yet: one that gives none reads as empty.</summary>
    private bool _inputSeen;

    /// <summary>Whether an operation runs, synchronous or asynchronous, disposal included.</summary>
    private bool _operation;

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
    /// Compresses into <paramref name="stream"/> at the default level, or decompresses from it.
    /// </summary>
    /// <param name="stream">Where the compressed data goes, or comes from.</param>
    /// <param name="mode">Whether the stream compresses or decompresses.</param>
    /// <param name="format">The container: raw DEFLATE, zlib or gzip.</param>
    /// <param name="leaveOpen">Whether <paramref name="stream"/> stays open once this stream is disposed of.</param>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written, or read, as the mode needs.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> or <paramref name="format"/> is out of its range.</exception>
    public ZlibCompressionStream(Stream stream, CompressionMode mode, ZlibFormat format = ZlibFormat.Zlib, bool leaveOpen = false)
        : this(stream, format, mode switch
        {
            CompressionMode.Decompress => null,
            CompressionMode.Compress => EncoderKey.Of(ZlibCompressor.DefaultLevel, format),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Not a compression mode."),
        }, leaveOpen)
    {
    }

    /// <summary>Compresses into <paramref name="stream"/> at <paramref name="level"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> or <paramref name="format"/> is out of its range.</exception>
    public ZlibCompressionStream(Stream stream, CompressionLevel level, ZlibFormat format = ZlibFormat.Zlib, bool leaveOpen = false)
        : this(stream, format, EncoderKey.Of(Level(level), format), leaveOpen)
    {
    }

    /// <summary>Compresses into <paramref name="stream"/> with <paramref name="options"/>, which are read once, here.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="format"/> is out of its range.</exception>
    public ZlibCompressionStream(Stream stream, ZlibCompressionOptions options, ZlibFormat format = ZlibFormat.Zlib, bool leaveOpen = false)
        : this(stream, format, EncoderKey.Of(options ?? throw new ArgumentNullException(nameof(options)), format), leaveOpen)
    {
    }

    /// <summary>A stream with a codec of <see cref="CodecPool{TKey, TCodec}"/>, returned there when the stream is disposed of.</summary>
    private ZlibCompressionStream(Stream stream, ZlibFormat format, EncoderKey? encoder, bool leaveOpen)
        : this(
            Checked(stream, read: encoder is null),
            encoder is null ? RentDecoder(format) : null,
            encoder is { } key ? RentEncoder(key) : null,
            leaveOpen)
    {
    }

    private ZlibCompressionStream(Stream stream, ZlibStreamDecoder? decoder, ZlibStreamEncoder? encoder, bool leaveOpen)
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
    public Stream BaseStream => _stream ?? throw new ObjectDisposedException(nameof(ZlibCompressionStream));

    /// <summary>The container: raw DEFLATE, zlib or gzip.</summary>
    public ZlibFormat Format => _decoder?.Format ?? _encoder!.Format;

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
    /// <exception cref="InvalidDataException">The data is not a valid stream of the format, or ends inside one.</exception>
    /// <exception cref="InvalidOperationException">The stream compresses.</exception>
    public override int Read(Span<byte> buffer)
    {
        EnsureNoOperation();
        Stream stream = EnsureOpen();
        ZlibStreamDecoder decoder = _decoder ?? throw new InvalidOperationException("A compression stream cannot be read.");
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
                if (AwaitsInput)
                {
                    RentBuffer(ahead: buffer.Length < BufferSize);
                    int kept = KeepInput(_buffer);
                    Filled(kept, stream.Read(_buffer, kept, BufferSize - kept));
                }

                if (DecodeOrTake(decoder, stream, buffer, out int written))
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
    /// <exception cref="InvalidDataException">The data is not a valid stream of the format, or ends inside one.</exception>
    /// <exception cref="InvalidOperationException">The stream compresses.</exception>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Stream stream = EnsureOpen();
        ZlibStreamDecoder decoder = _decoder ?? throw new InvalidOperationException("A compression stream cannot be read.");
        cancellationToken.ThrowIfCancellationRequested();
        Begin();
        try
        {
            BrokenStream.ThrowIfContentLost(_broken);
            if (buffer.IsEmpty)
            {
                return 0;
            }

            while (true)
            {
                if (AwaitsInput)
                {
                    RentBuffer(ahead: buffer.Length < BufferSize);
                    int kept = KeepInput(_buffer);
                    Filled(kept, await stream.ReadAsync(_buffer.AsMemory(kept, BufferSize - kept), cancellationToken).ConfigureAwait(false));
                    ThrowIfDisposed();
                }

                if (DecodeOrTake(decoder, stream, buffer.Span, out int written))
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
    /// <exception cref="InvalidDataException">The data is not a valid stream of the format, or ends inside one.</exception>
    public override int ReadByte()
    {
        Span<byte> one = stackalloc byte[1];
        return Read(one) == 0 ? -1 : one[0];
    }

    /// <summary>Decompresses the rest of the data into <paramref name="destination"/>, 256 KiB of content at a time.</summary>
    /// <exception cref="InvalidDataException">The data is not a valid stream of the format, or ends inside one.</exception>
    /// <exception cref="NotSupportedException">The stream compresses.</exception>
    public override void CopyTo(Stream destination, int bufferSize)
    {
        ValidateCopyToArguments(destination, bufferSize);
        EnsureNoOperation();
        Stream stream = EnsureOpen();
        ZlibStreamDecoder decoder = _decoder ?? throw new NotSupportedException("A compression stream cannot be read.");
        Begin();
        byte[]? content = null;
        try
        {
            BrokenStream.ThrowIfContentLost(_broken);
            // Rented once the operation has begun, inside the try that ends it.
            content = ArrayPool<byte>.Shared.Rent(CopySize);
            while (true)
            {
                if (AwaitsInput)
                {
                    _buffer ??= ArrayPool<byte>.Shared.Rent(BufferSize);
                    int kept = KeepInput(_buffer);
                    Filled(kept, stream.Read(_buffer, kept, BufferSize - kept));
                }

                if (DecodeOrTake(decoder, stream, content.AsSpan(0, CopySize), out int written))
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
            if (content is not null)
            {
                ArrayPool<byte>.Shared.Return(content);
            }

            End();
        }
    }

    /// <inheritdoc cref="CopyTo(Stream, int)"/>
    public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
    {
        ValidateCopyToArguments(destination, bufferSize);
        Stream stream = EnsureOpen();
        ZlibStreamDecoder decoder = _decoder ?? throw new NotSupportedException("A compression stream cannot be read.");
        Begin();
        byte[]? content = null;
        try
        {
            BrokenStream.ThrowIfContentLost(_broken);
            // Rented once the operation has begun, inside the try that ends it.
            content = ArrayPool<byte>.Shared.Rent(CopySize);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (AwaitsInput)
                {
                    _buffer ??= ArrayPool<byte>.Shared.Rent(BufferSize);
                    int kept = KeepInput(_buffer);
                    Filled(kept, await stream.ReadAsync(_buffer.AsMemory(kept, BufferSize - kept), cancellationToken).ConfigureAwait(false));
                    ThrowIfDisposed();
                }

                if (DecodeOrTake(decoder, stream, content.AsSpan(0, CopySize), out int written))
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
        ZlibStreamEncoder encoder = _encoder ?? throw new InvalidOperationException("A decompression stream cannot be written.");
        Begin();
        try
        {
            BrokenStream.ThrowIfOutputLost(_broken);
            RentOutput();
            while (!buffer.IsEmpty)
            {
                _broken = true;
                encoder.Compress(buffer, _buffer.AsSpan(0, BufferSize), out int consumed, out int written, isFinalBlock: false);
                _broken = false;
                buffer = buffer[consumed..];
                if (written > 0)
                {
                    _broken = true;
                    stream.Write(_buffer, 0, written);
                    _broken = false;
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
        ZlibStreamEncoder encoder = _encoder ?? throw new InvalidOperationException("A decompression stream cannot be written.");
        cancellationToken.ThrowIfCancellationRequested();
        Begin();
        try
        {
            BrokenStream.ThrowIfOutputLost(_broken);
            RentOutput();
            while (!buffer.IsEmpty)
            {
                _broken = true;
                encoder.Compress(buffer.Span, _buffer.AsSpan(0, BufferSize), out int consumed, out int written, isFinalBlock: false);
                _broken = false;
                buffer = buffer[consumed..];
                if (written > 0)
                {
                    _broken = true;
                    await stream.WriteAsync(_buffer.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                    _broken = false;
                    ThrowIfDisposed();
                }
            }
        }
        finally
        {
            End();
        }
    }

    /// <summary>Writes out everything written so far, decodable (a sync flush), and flushes the underlying stream.</summary>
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
            BrokenStream.ThrowIfOutputLost(_broken);
            byte[] buffer = RentOutput();
            OperationStatus status;
            do
            {
                _broken = true;
                status = encoder.Flush(buffer.AsSpan(0, BufferSize), out int written);
                _broken = false;
                if (written > 0)
                {
                    _broken = true;
                    stream.Write(buffer, 0, written);
                    _broken = false;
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
        cancellationToken.ThrowIfCancellationRequested();
        if (_encoder is null || _stream is not { } stream)
        {
            return;
        }

        Begin();
        try
        {
            BrokenStream.ThrowIfOutputLost(_broken);
            RentOutput();
            OperationStatus status;
            do
            {
                _broken = true;
                status = _encoder.Flush(_buffer.AsSpan(0, BufferSize), out int written);
                _broken = false;
                if (written > 0)
                {
                    _broken = true;
                    await stream.WriteAsync(_buffer.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                    _broken = false;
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
    /// another stream would take the codec the operation still uses; nor does it end the stream, whose
    /// bytes would go through the same buffer. Nor does it end the stream once the underlying one threw
    /// from a write, cancelled or failed: that write's bytes are lost, and the stream is left cut short,
    /// which readers refuse, rather than whole without them.
    /// </remarks>
    protected override void Dispose(bool disposing)
    {
        bool holds = TryBeginDisposal();
        bool ended = false;
        try
        {
            if (disposing && holds && !_broken && _stream is { } stream && _encoder is not null)
            {
                // The stream's end: its last block and its trailer.
                RentOutput();
                OperationStatus status;
                do
                {
                    _broken = true;
                    status = _encoder.Compress([], _buffer.AsSpan(0, BufferSize), out _, out int written, isFinalBlock: true);
                    _broken = false;
                    if (written > 0)
                    {
                        stream.Write(_buffer, 0, written);
                    }
                }
                while (status == OperationStatus.DestinationTooSmall);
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
                RentOutput();
                OperationStatus status;
                do
                {
                    _broken = true;
                    status = _encoder.Compress([], _buffer.AsSpan(0, BufferSize), out _, out int written, isFinalBlock: true);
                    _broken = false;
                    if (written > 0)
                    {
                        await stream.WriteAsync(_buffer.AsMemory(0, written)).ConfigureAwait(false);
                    }
                }
                while (status == OperationStatus.DestinationTooSmall);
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

    /// <summary>The output buffer, rented when a write first needs it: a rental that fails loses that write's content.</summary>
    [MemberNotNull(nameof(_buffer))]
    private byte[] RentOutput()
    {
        if (_buffer is null)
        {
            _broken = true;
            _buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            _broken = false;
        }

        return _buffer;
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
            if (_encoder is not null)
            {
                CodecPool<EncoderKey, ZlibStreamEncoder>.Return(EncoderKey.Of(_encoder), _encoder);
            }
            else
            {
                CodecPool<ZlibFormat, ZlibStreamDecoder>.Return(_decoder!.Format, _decoder);
            }
        }

        return _leaveOpen ? null : stream;
    }

    /// <summary>An encoder's settings, those of <see cref="ZlibCompressionOptions"/> and the format: the key of the encoders kept for streams.</summary>
    private readonly record struct EncoderKey(int Level, int WindowLog, int MemoryLevel, ZlibStrategy Strategy, ZlibFormat Format)
    {
        private static readonly ZlibCompressionOptions Defaults = new();

        /// <summary>The key of a level, the defaults otherwise, without an options object for each stream.</summary>
        public static EncoderKey Of(int level, ZlibFormat format) => Of(Defaults, format) with { Level = level };

        public static EncoderKey Of(ZlibCompressionOptions options, ZlibFormat format) =>
            new(options.Level, options.WindowLog, options.EffectiveMemoryLevel, options.Strategy, format);

        public static EncoderKey Of(ZlibStreamEncoder encoder) =>
            new(encoder.Level, encoder.WindowLog, encoder.MemoryLevel, encoder.Strategy, encoder.Format);

        public ZlibCompressionOptions Options() => new()
        {
            Level = Level,
            WindowLog = WindowLog,
            MemoryLevel = MemoryLevel,
            Strategy = Strategy,
        };
    }

    /// <summary>The pool's encoder of these settings, or a new one, which refuses what is not a format: the pool keeps none of it.</summary>
    private static ZlibStreamEncoder RentEncoder(EncoderKey key) =>
        CodecPool<EncoderKey, ZlibStreamEncoder>.Rent(key) ?? new ZlibStreamEncoder(key.Options(), key.Format);

    private static ZlibStreamDecoder RentDecoder(ZlibFormat format)
    {
        if ((uint)format > (uint)ZlibFormat.Gzip)
        {
            throw new ArgumentOutOfRangeException(nameof(format), format, "Not a ZlibFormat.");
        }

        return CodecPool<ZlibFormat, ZlibStreamDecoder>.Rent(format) ?? new ZlibStreamDecoder(format);
    }

    private static int Level(CompressionLevel level) => level switch
    {
        CompressionLevel.Optimal => 6,
        CompressionLevel.Fastest => 1,
        CompressionLevel.NoCompression => 0,
        CompressionLevel.SmallestSize => 9,
        _ => throw new ArgumentOutOfRangeException(nameof(level), level, "Not a compression level."),
    };

    /// <summary>Whether a read needs more of the underlying stream: no content nor input left, or one byte that the next must follow.</summary>
    private bool AwaitsInput => _contentStart == _contentEnd && !_ended && !_finished && (_inputStart == _inputEnd || _awaitsSecondByte);

    /// <summary>
    /// The buffer of the input, with room after it for the content of small reads when they decode
    /// <paramref name="ahead"/>: the input moves with it to a larger one at the first of them.
    /// </summary>
    [MemberNotNull(nameof(_buffer))]
    private void RentBuffer(bool ahead)
    {
        int size = ahead ? 2 * BufferSize : BufferSize;
        if (_buffer is not null && _buffer.Length >= size)
        {
            return;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
        if (_buffer is not null)
        {
            _buffer.AsSpan(0, _inputEnd).CopyTo(buffer);
            ArrayPool<byte>.Shared.Return(_buffer);
        }

        _buffer = buffer;
    }

    /// <summary>
    /// What a read gives out: the content decoded ahead that is left, or else what <see cref="Decode"/>
    /// decodes, straight into <paramref name="buffer"/> unless it is small.
    /// </summary>
    private bool DecodeOrTake(ZlibStreamDecoder decoder, Stream stream, Span<byte> buffer, out int written)
    {
        bool over = true;
        if (_contentStart == _contentEnd)
        {
            if (buffer.Length >= BufferSize)
            {
                return Decode(decoder, stream, buffer, ahead: false, out written);
            }

            RentBuffer(ahead: true);
            over = Decode(decoder, stream, _buffer.AsSpan(BufferSize, BufferSize), ahead: true, out int content);
            _contentStart = BufferSize;
            _contentEnd = BufferSize + content;
        }

        written = Math.Min(buffer.Length, _contentEnd - _contentStart);
        _buffer.AsSpan(_contentStart, written).CopyTo(buffer);
        _contentStart += written;
        return over;
    }

    /// <summary>
    /// Moves the input kept for the next read, the byte that awaits its second, to the start of
    /// <paramref name="buffer"/>: how many bytes, after which the underlying stream is read.
    /// </summary>
    private int KeepInput(byte[] buffer)
    {
        if (!_awaitsSecondByte)
        {
            return 0;
        }

        buffer[0] = buffer[_inputStart];
        return 1;
    }

    private void Filled(int kept, int read)
    {
        _inputStart = 0;
        _inputEnd = kept + read;
        _ended = read == 0;
        _inputSeen |= read > 0;
        _awaitsSecondByte = false;
    }

    /// <summary>
    /// Decodes what input there is into <paramref name="buffer"/>: whether the read is over, with what it
    /// wrote. A gzip member that ends is followed by the next when the input after it begins one. Content
    /// decoded <paramref name="ahead"/> of a refusal is given out first: the reads it is for come before it.
    /// </summary>
    private bool Decode(ZlibStreamDecoder decoder, Stream stream, Span<byte> buffer, bool ahead, out int written)
    {
        written = 0;
        if (_finished)
        {
            return true;
        }

        if (_memberEnded)
        {
            int after = _inputEnd - _inputStart;
            if (after == 0)
            {
                if (_ended)
                {
                    Finish(stream);
                    return true;
                }

                return false;
            }

            // Another member begins with gzip's two identification bytes. Anything else is not gzip's,
            // padding or another format's data: the stream has ended, as gzip and GZipStream end it.
            byte first = _buffer![_inputStart];
            if (first != GzipId1 || (after == 1 ? _ended : _buffer[_inputStart + 1] != GzipId2))
            {
                Finish(stream);
                return true;
            }

            if (after == 1)
            {
                _awaitsSecondByte = true;
                return false;
            }

            decoder.Reset();
            _memberEnded = false;
        }

        _broken = true;
        OperationStatus status = decoder.Decompress(_buffer.AsSpan(_inputStart, _inputEnd - _inputStart), buffer, out int consumed, out written);
        _broken = false;
        if (status == OperationStatus.InvalidData && ahead && written > 0)
        {
            // The input stays: the decoder takes no more of it, and refuses it again at the next read.
            return true;
        }

        _inputStart += consumed;
        switch (status)
        {
            case OperationStatus.InvalidData:
                throw decoder.LastError == ZlibError.NeedDictionary
                    ? new InvalidDataException("The zlib stream needs a preset dictionary, which this stream does not take.")
                    : new InvalidDataException($"The data is not a valid {decoder.Format} stream: {decoder.LastError}.");

            case OperationStatus.Done:
                if (decoder.Format == ZlibFormat.Gzip && (_inputStart < _inputEnd || !_ended))
                {
                    // Another member may follow, read from a new decoder's state once there is input.
                    _memberEnded = true;
                    return written > 0;
                }

                Finish(stream);
                return true;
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
            // Nothing at all, as an empty HTTP body that says it is compressed: read as empty, as .NET's
            // streams read it. A stream cut short inside its data is refused.
            Finish(stream);
            return true;
        }

        throw new InvalidDataException($"The {decoder.Format} stream ends before its end.");
    }

    /// <summary>The stream has ended: the underlying stream, if it can, moved back to just after it.</summary>
    private void Finish(Stream stream)
    {
        _finished = true;
        if (_inputStart < _inputEnd && stream.CanSeek)
        {
            stream.Seek(_inputStart - _inputEnd, SeekOrigin.Current);
            _inputStart = _inputEnd;
        }
    }

    private Stream EnsureOpen() => _stream ?? throw new ObjectDisposedException(nameof(ZlibCompressionStream));

    /// <summary>After an await: the stream disposed of meanwhile fails the operation, whose buffer and codec it left to it.</summary>
    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_stream is null, this);

    /// <summary>
    /// Starts an operation, the only one: another one running, on another thread or asynchronously,
    /// makes it throw. The stream disposed of meanwhile does too, once the operation holds the codec, so
    /// that none runs with a codec gone back to the pool.
    /// </summary>
    private void Begin()
    {
        if (Interlocked.Exchange(ref _operation, true))
        {
            ThrowOperationActive();
        }

        if (_stream is null)
        {
            End();
            ThrowIfDisposed();
        }
    }

    private void End() => Volatile.Write(ref _operation, false);

    /// <summary>Starts the stream's disposal: whether it holds the codec, no operation running.</summary>
    private bool TryBeginDisposal() => !Interlocked.CompareExchange(ref _operation, true, false);

    private void EnsureNoOperation()
    {
        if (Volatile.Read(ref _operation))
        {
            ThrowOperationActive();
        }
    }

    [DoesNotReturn]
    private static void ThrowOperationActive() =>
        throw new InvalidOperationException("Another operation is still running on this stream, on another thread or asynchronously: one at a time.");
}
