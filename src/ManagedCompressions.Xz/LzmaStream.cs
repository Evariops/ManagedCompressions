using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using ManagedCompressions.Internal;
using ManagedCompressions.Xz.Internal;

namespace ManagedCompressions.Xz;

/// <summary>
/// A <see cref="Stream"/> that compresses into, or decompresses from, another one in the <c>.lzma</c>
/// format (LZMA_Alone): compression through an <see cref="LzmaEncoder"/>, the bytes of liblzma's
/// <c>lzma_alone_encoder</c>; decompression through an <see cref="LzmaDecoder"/>, as the <c>xz</c>
/// program reads a <c>.lzma</c> file.
/// </summary>
/// <remarks>
/// <para>
/// Compressing, the stream writes one <c>.lzma</c> file, which disposing ends (<c>LZMA_FINISH</c>),
/// even when nothing was written. The format has no flush: <see cref="Flush()"/> flushes the underlying
/// stream with what the encoder has handed out. <see cref="CompressionLevel.Fastest"/> and
/// <see cref="CompressionLevel.NoCompression"/> are preset 0, <see cref="CompressionLevel.Optimal"/>
/// preset 6 and <see cref="CompressionLevel.SmallestSize"/> preset 9, as <see cref="XzStream"/>'s.
/// </para>
/// <para>
/// Decompressing, a read returns as soon as it has content, rather than wait for more of the
/// underlying stream. The underlying stream must end with the file: anywhere else, or with data after
/// it, the read throws <see cref="InvalidDataException"/>, as for any data that is not <c>.lzma</c>.
/// An underlying stream that holds nothing at all reads as empty, as .NET's streams and the other
/// libraries' read it, where the <c>xz</c> program refuses it.
/// </para>
/// <para>
/// A stream created without an encoder or a decoder of the caller's takes one of its settings from a pool
/// the library keeps, and puts it back, reset, once disposed of cleanly: a stream per request or per file
/// reuses the hash tables and buffers of the streams before it rather than allocate its own, 16 MiB of
/// hash tables for an encoder at preset 6. A reused codec writes and reads the same bytes as a new one.
/// The pool keeps a few codecs per setting, the window and trees of a large content let go of, none
/// holding more than 24 MiB (an encoder at presets 7 to 9 is not kept) and no more of all settings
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
public sealed class LzmaStream : Stream
{
    /// <summary>The input read from the underlying stream at a time.</summary>
    private const int InputSize = (64 * 1024) + 64;

    /// <summary>The output handed to the underlying stream at a time.</summary>
    private const int OutputSize = 64 * 1024;

    /// <summary>The content <see cref="CopyTo(Stream, int)"/> decodes at a time.</summary>
    private const int CopySize = 1 << 20;

    private readonly LzmaDecoder? _decoder;
    private readonly LzmaEncoder? _encoder;

    /// <summary>The settings of the codec the stream took from <see cref="CodecPool{TKey, TCodec}"/>, if it did: the decoder's largest dictionary; the encoder knows its own.</summary>
    private readonly long? _pooledDecoder;
    private readonly bool _pooledEncoder;
    private readonly bool _leaveOpen;
    private Stream? _stream;
    private byte[]? _buffer;
    private int _inputStart;
    private int _inputEnd;
    private bool _ended;

    /// <summary>Whether the underlying stream has given a byte yet: one that gives none reads as empty.</summary>
    private bool _inputSeen;

    /// <summary>Compressing, the output gathered in <see cref="_buffer"/> and not written yet.</summary>
    private int _outputLength;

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
    /// Compresses into <paramref name="stream"/> at preset 6, or decompresses from it; the
    /// stream disposes of <paramref name="stream"/> with itself.
    /// </summary>
    /// <param name="stream">Where the compressed data goes, or comes from.</param>
    /// <param name="mode">Whether the stream compresses or decompresses.</param>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written, or read, as the mode needs.</exception>
    public LzmaStream(Stream stream, CompressionMode mode)
        : this(stream, mode, leaveOpen: false)
    {
    }

    /// <summary>Compresses into <paramref name="stream"/> at preset 6, or decompresses from it.</summary>
    /// <param name="stream">Where the compressed data goes, or comes from.</param>
    /// <param name="mode">Whether the stream compresses or decompresses.</param>
    /// <param name="leaveOpen">Whether <paramref name="stream"/> stays open once this stream is disposed of.</param>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written, or read, as the mode needs.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is not a compression mode.</exception>
    public LzmaStream(Stream stream, CompressionMode mode, bool leaveOpen)
        : this(stream, mode switch
        {
            CompressionMode.Decompress => (long?)XzDecompressionOptions.DefaultMaxDictionarySize,
            CompressionMode.Compress => null,
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Not a compression mode."),
        }, mode == CompressionMode.Compress ? LzmaOptions.PresetOptions(6) : null, leaveOpen)
    {
    }

    /// <summary>Compresses into <paramref name="stream"/> at <paramref name="level"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> is not a level.</exception>
    public LzmaStream(Stream stream, CompressionLevel level, bool leaveOpen = false)
        : this(stream, null, LzmaOptions.PresetOptions(Preset(level)), leaveOpen)
    {
    }

    /// <summary>Compresses into <paramref name="stream"/> with <paramref name="options"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written, or the options are invalid.</exception>
    public LzmaStream(Stream stream, LzmaOptions options, bool leaveOpen = false)
        : this(stream, null, (options ?? throw new ArgumentNullException(nameof(options))).ToEncoderOptions(), leaveOpen)
    {
    }

    /// <summary>
    /// Compresses into <paramref name="stream"/> with <paramref name="encoder"/>, which the stream resets
    /// and then uses, and which must not serve anything else meanwhile.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> or <paramref name="encoder"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written.</exception>
    public LzmaStream(Stream stream, LzmaEncoder encoder, bool leaveOpen = false)
        : this(stream, null, encoder ?? throw new ArgumentNullException(nameof(encoder)), leaveOpen)
    {
    }

    /// <summary>Decompresses from <paramref name="stream"/> with <paramref name="options"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be read.</exception>
    public LzmaStream(Stream stream, XzDecompressionOptions options, bool leaveOpen = false)
        : this(stream, (options ?? throw new ArgumentNullException(nameof(options))).MaxDictionarySize, null, leaveOpen)
    {
    }

    /// <summary>
    /// Decompresses from <paramref name="stream"/> with <paramref name="decoder"/>, which the stream
    /// resets and then uses, and which must not serve anything else meanwhile.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> or <paramref name="decoder"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be read.</exception>
    public LzmaStream(Stream stream, LzmaDecoder decoder, bool leaveOpen = false)
        : this(stream, decoder ?? throw new ArgumentNullException(nameof(decoder)), null, leaveOpen)
    {
    }

    /// <summary>A stream with a codec of <see cref="CodecPool{TKey, TCodec}"/>, returned there when the stream is disposed of.</summary>
    private LzmaStream(Stream stream, long? maxDictionarySize, LzmaEncoderOptions? encoder, bool leaveOpen)
        : this(
            Checked(stream, read: maxDictionarySize is not null),
            maxDictionarySize is long max
                ? CodecPool<long, LzmaDecoder>.Rent(max) ?? new LzmaDecoder(new XzDecompressionOptions { MaxDictionarySize = max })
                : null,
            encoder is { } key ? CodecPool<LzmaEncoderOptions, LzmaEncoder>.Rent(key) ?? new LzmaEncoder(new LzmaOptions(key)) : null,
            leaveOpen)
    {
        _pooledDecoder = maxDictionarySize;
        _pooledEncoder = encoder is not null;
    }

    private LzmaStream(Stream stream, LzmaDecoder? decoder, LzmaEncoder? encoder, bool leaveOpen)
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
    public Stream BaseStream => _stream ?? throw new ObjectDisposedException(nameof(LzmaStream));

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
    /// <exception cref="InvalidDataException">The data is not valid <c>.lzma</c>, ends inside the file, or goes on after it.</exception>
    /// <exception cref="InvalidOperationException">The stream compresses.</exception>
    public override int Read(Span<byte> buffer)
    {
        EnsureNoOperation();
        Stream stream = EnsureOpen();
        LzmaDecoder decoder = _decoder ?? throw new InvalidOperationException("A compression stream cannot be read.");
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
    /// <exception cref="InvalidDataException">The data is not valid <c>.lzma</c>, ends inside the file, or goes on after it.</exception>
    /// <exception cref="InvalidOperationException">The stream compresses.</exception>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Stream stream = EnsureOpen();
        LzmaDecoder decoder = _decoder ?? throw new InvalidOperationException("A compression stream cannot be read.");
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
    /// <exception cref="InvalidDataException">The data is not valid <c>.lzma</c>, or does not end with the underlying stream.</exception>
    public override int ReadByte()
    {
        Span<byte> one = stackalloc byte[1];
        return Read(one) == 0 ? -1 : one[0];
    }

    /// <summary>Decompresses the rest of the file into <paramref name="destination"/>, a megabyte of content at a time.</summary>
    /// <exception cref="InvalidDataException">The data is not valid <c>.lzma</c>, or does not end with the underlying stream.</exception>
    /// <exception cref="NotSupportedException">The stream compresses.</exception>
    public override void CopyTo(Stream destination, int bufferSize)
    {
        ValidateCopyToArguments(destination, bufferSize);
        EnsureNoOperation();
        Stream stream = EnsureOpen();
        LzmaDecoder decoder = _decoder ?? throw new NotSupportedException("A compression stream cannot be read.");
        Begin();
        try
        {
            BrokenStream.ThrowIfContentLost(_broken);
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
        LzmaDecoder decoder = _decoder ?? throw new NotSupportedException("A compression stream cannot be read.");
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
        LzmaEncoder encoder = _encoder ?? throw new InvalidOperationException("A decompression stream cannot be written.");
        Begin();
        try
        {
            BrokenStream.ThrowIfOutputLost(_broken);
            RentOutput();
            while (!buffer.IsEmpty)
            {
                buffer = buffer[Encode(encoder, buffer, isFinalBlock: false, out _)..];
                if (_outputLength == OutputSize)
                {
                    _broken = true;
                    stream.Write(_buffer, 0, OutputSize);
                    _broken = false;
                    _outputLength = 0;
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

    /// <summary>
    /// Compresses into the room left in the output buffer, the output gathered there until it is full:
    /// the encoder hands out a little at each call, which would be as many small writes.
    /// </summary>
    private int Encode(LzmaEncoder encoder, ReadOnlySpan<byte> source, bool isFinalBlock, out OperationStatus status)
    {
        _broken = true;
        status = encoder.Compress(source, _buffer.AsSpan(_outputLength, OutputSize - _outputLength), out int consumed, out int written, isFinalBlock);
        _broken = false;
        _outputLength += written;
        return consumed;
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
        LzmaEncoder encoder = _encoder ?? throw new InvalidOperationException("A decompression stream cannot be written.");
        cancellationToken.ThrowIfCancellationRequested();
        Begin();
        try
        {
            BrokenStream.ThrowIfOutputLost(_broken);
            RentOutput();
            while (!buffer.IsEmpty)
            {
                buffer = buffer[Encode(encoder, buffer.Span, isFinalBlock: false, out _)..];
                if (_outputLength == OutputSize)
                {
                    _broken = true;
                    await stream.WriteAsync(_buffer.AsMemory(0, OutputSize), cancellationToken).ConfigureAwait(false);
                    _broken = false;
                    ThrowIfDisposed();
                    _outputLength = 0;
                }
            }
        }
        finally
        {
            End();
        }
    }

    /// <summary>
    /// Flushes the underlying stream with what the encoder has handed out: <c>.lzma</c> has no flush, and
    /// the encoder holds the last bytes it has taken until more come or the file ends.
    /// </summary>
    public override void Flush()
    {
        ThrowIfDisposed();
        EnsureNoOperation();
        Begin();
        try
        {
            // Taken once, as a write takes them: a disposal meanwhile lets go of the fields, not of the call's.
            if (_encoder is not null && _stream is { } stream)
            {
                BrokenStream.ThrowIfOutputLost(_broken);
                if (_outputLength > 0)
                {
                    _broken = true;
                    stream.Write(_buffer!, 0, _outputLength);
                    _broken = false;
                    _outputLength = 0;
                }

                stream.Flush();
            }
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
        cancellationToken.ThrowIfCancellationRequested();
        if (_encoder is null || _stream is not { } stream)
        {
            return;
        }

        Begin();
        try
        {
            BrokenStream.ThrowIfOutputLost(_broken);
            if (_outputLength > 0)
            {
                _broken = true;
                await stream.WriteAsync(_buffer.AsMemory(0, _outputLength), cancellationToken).ConfigureAwait(false);
                _broken = false;
                ThrowIfDisposed();
                _outputLength = 0;
            }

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
    /// file, whose bytes would go through the same buffer. Nor does it end the file once the underlying
    /// stream threw from a write, cancelled or failed: some of that write's bytes may be lost, or taken
    /// and then written again, and the file is left cut short, which readers refuse, rather than whole
    /// and wrong.
    /// </remarks>
    protected override void Dispose(bool disposing)
    {
        bool holds = TryBeginDisposal();
        bool ended = false;
        try
        {
            if (disposing && holds && !_broken && _stream is { } stream && _encoder is not null)
            {
                // The file's end: the last symbols, the end of payload marker.
                RentOutput();
                OperationStatus status;
                do
                {
                    Encode(_encoder, [], isFinalBlock: true, out status);
                    if (_outputLength > 0)
                    {
                        stream.Write(_buffer, 0, _outputLength);
                        _outputLength = 0;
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
                    Encode(_encoder, [], isFinalBlock: true, out status);
                    if (_outputLength > 0)
                    {
                        await stream.WriteAsync(_buffer.AsMemory(0, _outputLength)).ConfigureAwait(false);
                        _outputLength = 0;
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
            _buffer = ArrayPool<byte>.Shared.Rent(OutputSize);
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
            if (_pooledEncoder)
            {
                CodecPool<LzmaEncoderOptions, LzmaEncoder>.Return(_encoder!.Options, _encoder);
            }
            else if (_pooledDecoder is long max)
            {
                CodecPool<long, LzmaDecoder>.Return(max, _decoder!);
            }
        }

        return _leaveOpen ? null : stream;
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
    private bool Decode(LzmaDecoder decoder, Span<byte> buffer, out int written)
    {
        _broken = true;
        OperationStatus status = decoder.Decompress(_buffer.AsSpan(_inputStart, _inputEnd - _inputStart), buffer, out int consumed, out written);
        _broken = false;
        _inputStart += consumed;
        if (status == OperationStatus.InvalidData)
        {
            // A verdict the end of the input gave is final too: read again, the same refusal.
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

        // The end of the underlying stream: the file's, or a verdict.
        XzError error = decoder.EndOfInput();
        return error == XzError.None ? true : throw Refusal(error);
    }

    private static InvalidDataException Refusal(XzError error) => new(error == XzError.Truncated
        ? "The .lzma data ends inside the file."
        : $"The data is not valid .lzma: {error}.");

    private Stream EnsureOpen() => _stream ?? throw new ObjectDisposedException(nameof(LzmaStream));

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

    [DoesNotReturn]
    private static void ThrowOperationActive() =>
        throw new InvalidOperationException("Another operation is still running on this stream, on another thread or asynchronously: one at a time.");
}
