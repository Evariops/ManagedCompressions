using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;

namespace ManagedCompressions.Zlib;

/// <summary>
/// A <see cref="Stream"/> that compresses what is written to it into a raw DEFLATE, zlib or gzip stream,
/// or decompresses the one it reads, in fully managed code, as .NET 11's <see cref="DeflateStream"/>,
/// <see cref="ZLibStream"/> and <see cref="GZipStream"/> do.
/// </summary>
/// <remarks>
/// <para>
/// Writing compresses through <see cref="ZlibStreamEncoder"/>, in .NET's steps: the bytes .NET 11's streams
/// write for the same writes, flushes and level. Disposing the stream ends the compressed stream, even
/// when nothing was written to it.
/// </para>
/// <para>
/// Reading decompresses through <see cref="ZlibStreamDecoder"/>, as .NET 11's streams read, read by read,
/// and <see cref="CopyTo(Stream, int)"/> as theirs copies, the underlying stream's bytes handed to the
/// decoder as its own <c>CopyTo</c> gives them. Invalid data throws <see cref="InvalidDataException"/>, and
/// a zlib stream that needs a preset dictionary an <see cref="IOException"/>, as .NET's
/// <c>ZLibException</c> is one. A stream cut short ends where the underlying stream ends, without an
/// exception, unless .NET's <c>System.IO.Compression.UseStrictValidation</c> switch is set, as with .NET's
/// streams. A gzip stream may hold several members, one after the other, read as one content. Once the
/// stream has ended, a seekable underlying stream is moved back to just after it.
/// </para>
/// <para>
/// Not thread-safe, as streams are not: one operation at a time, synchronous or asynchronous. Another
/// one meanwhile, on any thread, throws <see cref="InvalidOperationException"/>, rather than run the
/// codec twice at once.
/// </para>
/// <para>
/// The name does not clash with System.IO.Compression's, so that both namespaces can be imported.
/// </para>
/// </remarks>
public sealed class ZlibCompressionStream : Stream
{
    /// <summary>The size of the buffer between the codec and the underlying stream, .NET's.</summary>
    private const int BufferSize = 8192;

    /// <summary>.NET's switch, by which a stream cut short throws.</summary>
    private static readonly bool StrictValidation =
        AppContext.TryGetSwitch("System.IO.Compression.UseStrictValidation", out bool strict) && strict;

    private readonly bool _leaveOpen;
    private readonly ZlibStreamEncoder? _encoder;
    private readonly ZlibStreamDecoder? _decoder;
    /// <summary>The buffer between the codec and the underlying stream, made at the first operation.</summary>
    private byte[]? _buffer;

    /// <summary>
    /// The input the decoder has yet to take: what the last read of the underlying stream gave, in
    /// <see cref="_buffer"/>, or what its <see cref="Stream.CopyTo(Stream, int)"/> handed last.
    /// </summary>
    private ReadOnlyMemory<byte> _input;

    /// <summary>
    /// .NET's <c>Inflater.Finished()</c>: the stream has ended, and the input left, if any, does not start
    /// another gzip member. New input clears it, to be looked at in turn.
    /// </summary>
    private bool _finished;

    /// <summary>Whether the underlying stream has given a byte yet: .NET's <c>NonEmptyInput()</c>.</summary>
    private bool _nonEmptyInput;

    /// <summary>Whether the underlying stream was moved back to the stream's end, or found already there.</summary>
    private bool _rewound;
    private bool _disposed;

    /// <summary>1 while an operation runs, 0 otherwise.</summary>
    private int _operation;

    /// <summary>A stream that compresses at .NET's default level, 6, or decompresses.</summary>
    /// <param name="stream">The underlying stream.</param>
    /// <param name="mode">Whether to compress into <paramref name="stream"/> or decompress from it.</param>
    /// <param name="format">The container the stream comes in.</param>
    /// <param name="leaveOpen">Whether to leave <paramref name="stream"/> open once this stream is disposed.</param>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written to, or read from.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> or <paramref name="format"/> is out of its range.</exception>
    public ZlibCompressionStream(Stream stream, CompressionMode mode, ZlibFormat format = ZlibFormat.Zlib, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        switch (mode)
        {
            case CompressionMode.Compress:
                if (!stream.CanWrite)
                {
                    throw new ArgumentException("the stream is not writable", nameof(stream));
                }

                _encoder = new ZlibStreamEncoder(new ZlibCompressionOptions(), format);
                break;
            case CompressionMode.Decompress:
                if (!stream.CanRead)
                {
                    throw new ArgumentException("the stream is not readable", nameof(stream));
                }

                _decoder = new ZlibStreamDecoder(format);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "not a compression mode");
        }

        BaseStream = stream;
        Format = format;
        _leaveOpen = leaveOpen;
    }

    /// <summary>
    /// A stream that compresses at the level of <paramref name="level"/>, as .NET maps it:
    /// <see cref="CompressionLevel.NoCompression"/> 0, <see cref="CompressionLevel.Fastest"/> 1,
    /// <see cref="CompressionLevel.Optimal"/> 6 and <see cref="CompressionLevel.SmallestSize"/> 9.
    /// </summary>
    /// <inheritdoc cref="ZlibCompressionStream(Stream, CompressionMode, ZlibFormat, bool)"/>
    public ZlibCompressionStream(Stream stream, CompressionLevel level, ZlibFormat format = ZlibFormat.Zlib, bool leaveOpen = false)
        : this(stream, new ZlibCompressionOptions { Level = LevelOf(level) }, format, leaveOpen)
    {
    }

    /// <summary>A stream that compresses with all of zlib's parameters.</summary>
    /// <param name="stream">The underlying stream.</param>
    /// <param name="options">The level, window, memory level and strategy.</param>
    /// <param name="format">The container the stream comes in.</param>
    /// <param name="leaveOpen">Whether to leave <paramref name="stream"/> open once this stream is disposed.</param>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written to.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="format"/> is not a <see cref="ZlibFormat"/>.</exception>
    public ZlibCompressionStream(Stream stream, ZlibCompressionOptions options, ZlibFormat format = ZlibFormat.Zlib, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(options);
        if (!stream.CanWrite)
        {
            throw new ArgumentException("the stream is not writable", nameof(stream));
        }

        _encoder = new ZlibStreamEncoder(options, format);
        BaseStream = stream;
        Format = format;
        _leaveOpen = leaveOpen;
    }

    /// <summary>The underlying stream.</summary>
    public Stream BaseStream { get; }

    /// <summary>The container the stream comes in.</summary>
    public ZlibFormat Format { get; }

    /// <inheritdoc/>
    public override bool CanRead => !_disposed && _decoder is not null && BaseStream.CanRead;

    /// <inheritdoc/>
    public override bool CanWrite => !_disposed && _encoder is not null && BaseStream.CanWrite;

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
        ZlibStreamDecoder decoder = DecoderOrThrow();
        Begin();
        try
        {
            byte[] input = _buffer ??= new byte[BufferSize];
            int read;
            while (true)
            {
                read = Inflate(decoder, buffer);
                if (read != 0 || Ended)
                {
                    break;
                }

                if (NeedsInput && !TakeInput(BaseStream.Read(input, 0, input.Length), buffer.IsEmpty))
                {
                    break;
                }

                if (buffer.IsEmpty)
                {
                    break;
                }
            }

            if (read == 0 && Ended)
            {
                Rewind();
            }

            return read;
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
        ZlibStreamDecoder decoder = DecoderOrThrow();
        cancellationToken.ThrowIfCancellationRequested();
        byte[] input = _buffer ??= new byte[BufferSize];
        Begin();
        try
        {
            int read;
            while (true)
            {
                read = Inflate(decoder, buffer.Span);
                if (read != 0 || Ended)
                {
                    break;
                }

                if (NeedsInput)
                {
                    int taken = await BaseStream.ReadAsync(input.AsMemory(), cancellationToken).ConfigureAwait(false);
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (!TakeInput(taken, buffer.IsEmpty))
                    {
                        break;
                    }
                }

                if (buffer.IsEmpty)
                {
                    break;
                }
            }

            if (read == 0 && Ended)
            {
                Rewind();
            }

            return read;
        }
        finally
        {
            End();
        }
    }

    /// <summary>
    /// Decompresses the rest of the stream into <paramref name="destination"/>, as .NET 11's streams do:
    /// the input the reads before left, then the underlying stream's, as its own
    /// <see cref="Stream.CopyTo(Stream, int)"/> hands it, rather than through the buffer reads fill. Each
    /// call of the decoder writes up to <paramref name="bufferSize"/> bytes, which go to
    /// <paramref name="destination"/> at once.
    /// </summary>
    /// <param name="destination">Where the content goes.</param>
    /// <param name="bufferSize">The most bytes of content written to <paramref name="destination"/> at once.</param>
    /// <exception cref="NotSupportedException">The stream compresses.</exception>
    /// <exception cref="InvalidDataException">The stream is invalid.</exception>
    public override void CopyTo(Stream destination, int bufferSize)
    {
        ValidateCopyToArguments(destination, bufferSize);
        ObjectDisposedException.ThrowIf(_disposed, this);
        ZlibStreamDecoder decoder = CopyingDecoderOrThrow();
        Begin();
        byte[] output = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            while (!_finished)
            {
                int written = Inflate(decoder, output);
                if (written > 0)
                {
                    destination.Write(output, 0, written);
                }
                else if (NeedsInput)
                {
                    break;
                }
            }

            BaseStream.CopyTo(new CopySink(this, decoder, output, destination), output.Length);
            EndCopy();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(output);
            End();
        }
    }

    /// <inheritdoc cref="CopyTo(Stream, int)"/>
    /// <param name="destination">Where the content goes.</param>
    /// <param name="bufferSize">The most bytes of content written to <paramref name="destination"/> at once.</param>
    /// <param name="cancellationToken">Cancels the copy.</param>
    public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
    {
        ValidateCopyToArguments(destination, bufferSize);
        ObjectDisposedException.ThrowIf(_disposed, this);
        ZlibStreamDecoder decoder = CopyingDecoderOrThrow();
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        return CopyToAsyncCore(decoder, destination, bufferSize, cancellationToken);
    }

    private async Task CopyToAsyncCore(ZlibStreamDecoder decoder, Stream destination, int bufferSize, CancellationToken cancellationToken)
    {
        Begin();
        byte[] output = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            while (!_finished)
            {
                int written = Inflate(decoder, output);
                if (written > 0)
                {
                    await destination.WriteAsync(output.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                }
                else if (NeedsInput)
                {
                    break;
                }
            }

            await BaseStream.CopyToAsync(new CopySink(this, decoder, output, destination), output.Length, cancellationToken).ConfigureAwait(false);
            EndCopy();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(output);
            End();
        }
    }

    /// <summary>.NET's <c>Inflater.NeedsInput()</c>: the decoder has taken all the input.</summary>
    private bool NeedsInput => _input.IsEmpty;

    /// <summary>.NET's <c>InflatorIsFinished</c>: the content has ended, unless a gzip stream waits for input that may start another member.</summary>
    private bool Ended => _finished && (Format != ZlibFormat.Gzip || !NeedsInput);

    /// <summary>
    /// .NET's <c>Inflater.Inflate</c>: one call of the decoder on the input left, into
    /// <paramref name="destination"/>. Once the stream has ended, the bytes after it start another gzip
    /// member when they start with gzip's magic, or with its first byte when only one is left.
    /// </summary>
    private int Inflate(ZlibStreamDecoder decoder, Span<byte> destination)
    {
        // Ended, the decoder takes nothing more, and the input left was looked at: only new input changes that.
        if (destination.IsEmpty || _finished)
        {
            return 0;
        }

        OperationStatus status = decoder.Decompress(_input.Span, destination, out int consumed, out int written);
        _input = _input[consumed..];
        if (status == OperationStatus.InvalidData)
        {
            throw decoder.LastError == ZlibError.NeedDictionary
                ? new IOException("the stream needs a preset dictionary, which a stream is not given")
                : new InvalidDataException($"invalid {Format} stream: {decoder.LastError}");
        }

        if (status == OperationStatus.Done)
        {
            ReadOnlySpan<byte> after = _input.Span;
            if (Format == ZlibFormat.Gzip && !after.IsEmpty && after[0] == 0x1F && (after.Length == 1 || after[1] == 0x8B))
            {
                decoder.Reset();
            }
            else
            {
                _finished = true;
            }
        }

        return written;
    }

    /// <summary>.NET's <c>Inflater.SetInput</c>: the next input, which an ended stream looks at again.</summary>
    private void SetInput(ReadOnlyMemory<byte> input)
    {
        if (input.IsEmpty)
        {
            return;
        }

        _input = input;
        _finished = false;
        _nonEmptyInput = true;
    }

    /// <summary>
    /// Takes what a read of the underlying stream gave: false when it has ended, which ends the content,
    /// or, with .NET's strict switch, throws when the stream is cut short.
    /// </summary>
    private bool TakeInput(int read, bool noRoom)
    {
        if (read <= 0)
        {
            if (StrictValidation && !noRoom && !_finished && _nonEmptyInput)
            {
                throw new InvalidDataException($"truncated {Format} stream");
            }

            return false;
        }

        if (read > BufferSize)
        {
            throw new InvalidDataException("the underlying stream read more bytes than asked for");
        }

        SetInput(_buffer.AsMemory(0, read));
        return true;
    }

    /// <summary>After a copy, as .NET's: with the strict switch, a stream cut short throws; an ended one moves the underlying stream back.</summary>
    private void EndCopy()
    {
        if (StrictValidation && !_finished)
        {
            throw new InvalidDataException($"truncated {Format} stream");
        }

        if (_finished)
        {
            Rewind();
        }
    }

    /// <summary>
    /// Moves a seekable underlying stream back over the input left after the stream's end, once, as
    /// .NET does: a seek that fails is let go.
    /// </summary>
    private void Rewind()
    {
        if (_rewound || !BaseStream.CanSeek)
        {
            return;
        }

        _rewound = true;
        if (!_input.IsEmpty)
        {
            try
            {
                BaseStream.Seek(-_input.Length, SeekOrigin.Current);
            }
            catch (Exception e) when (e is IOException or NotSupportedException or ObjectDisposedException or ArgumentException)
            {
            }
        }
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
        ZlibStreamEncoder encoder = EncoderOrThrow();
        if (buffer.IsEmpty)
        {
            return;
        }

        Begin();
        try
        {
            byte[] output = _buffer ??= new byte[BufferSize];
            OperationStatus status;
            do
            {
                status = encoder.Compress(buffer, output, out int consumed, out int written, isFinalBlock: false);
                buffer = buffer[consumed..];
                if (written > 0)
                {
                    BaseStream.Write(output, 0, written);
                }
            }
            while (status == OperationStatus.DestinationTooSmall || !buffer.IsEmpty);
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
        cancellationToken.ThrowIfCancellationRequested();
        ZlibStreamEncoder encoder = EncoderOrThrow();
        if (buffer.IsEmpty)
        {
            return;
        }

        byte[] output = _buffer ??= new byte[BufferSize];
        Begin();
        try
        {
            OperationStatus status;
            do
            {
                status = encoder.Compress(buffer.Span, output, out int consumed, out int written, isFinalBlock: false);
                buffer = buffer[consumed..];
                if (written > 0)
                {
                    await BaseStream.WriteAsync(output.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                    ObjectDisposedException.ThrowIf(_disposed, this);
                }
            }
            while (status == OperationStatus.DestinationTooSmall || !buffer.IsEmpty);
        }
        finally
        {
            End();
        }
    }

    /// <summary>
    /// Writes everything written so far into the underlying stream, ending on a byte boundary with an
    /// empty stored block, as .NET does even when nothing was written, then flushes it. Reading, it does
    /// nothing.
    /// </summary>
    public override void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureNoOperation();
        if (_encoder is null)
        {
            return;
        }

        Begin();
        try
        {
            byte[] output = _buffer ??= new byte[BufferSize];
            OperationStatus status;
            do
            {
                status = _encoder.Flush(output, out int written);
                if (written > 0)
                {
                    BaseStream.Write(output, 0, written);
                }
            }
            while (status == OperationStatus.DestinationTooSmall);

            BaseStream.Flush();
        }
        finally
        {
            End();
        }
    }

    /// <inheritdoc cref="Flush()"/>
    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureNoOperation();
        if (_encoder is null)
        {
            return;
        }

        byte[] output = _buffer ??= new byte[BufferSize];
        Begin();
        try
        {
            OperationStatus status;
            do
            {
                status = _encoder.Flush(output, out int written);
                if (written > 0)
                {
                    await BaseStream.WriteAsync(output.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                    ObjectDisposedException.ThrowIf(_disposed, this);
                }
            }
            while (status == OperationStatus.DestinationTooSmall);

            await BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            End();
        }
    }

    /// <summary>Ends the compressed stream when compressing, then disposes of the underlying stream unless it is left open.</summary>
    /// <remarks>
    /// Disposed of while a read or a write runs, asynchronously or on another thread, the stream does not
    /// end the compressed stream, whose bytes would go through the codec and the buffer that operation
    /// still uses. An asynchronous operation then fails with an <see cref="ObjectDisposedException"/> once
    /// the underlying stream completes it.
    /// </remarks>
    protected override void Dispose(bool disposing)
    {
        bool holds = TryBeginDisposal();
        try
        {
            if (disposing && !_disposed && holds && _encoder is not null)
            {
                byte[] output = _buffer ??= new byte[BufferSize];
                OperationStatus status;
                do
                {
                    status = _encoder.Compress(default, output, out _, out int written, isFinalBlock: true);
                    if (written > 0)
                    {
                        BaseStream.Write(output, 0, written);
                    }
                }
                while (status == OperationStatus.DestinationTooSmall);
            }
        }
        finally
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                _input = default;
                if (!_leaveOpen)
                {
                    BaseStream.Dispose();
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
        try
        {
            if (!_disposed && holds && _encoder is not null)
            {
                byte[] output = _buffer ??= new byte[BufferSize];
                OperationStatus status;
                do
                {
                    status = _encoder.Compress(default, output, out _, out int written, isFinalBlock: true);
                    if (written > 0)
                    {
                        await BaseStream.WriteAsync(output.AsMemory(0, written)).ConfigureAwait(false);
                    }
                }
                while (status == OperationStatus.DestinationTooSmall);
            }
        }
        finally
        {
            if (!_disposed)
            {
                _disposed = true;
                _input = default;
                if (!_leaveOpen)
                {
                    await BaseStream.DisposeAsync().ConfigureAwait(false);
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

    private static int LevelOf(CompressionLevel level) => level switch
    {
        CompressionLevel.NoCompression => 0,
        CompressionLevel.Fastest => 1,
        CompressionLevel.Optimal => ZlibCompressor.DefaultLevel,
        CompressionLevel.SmallestSize => ZlibCompressor.MaxLevel,
        _ => throw new ArgumentOutOfRangeException(nameof(level), level, "not a compression level"),
    };

    private ZlibStreamDecoder DecoderOrThrow()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureNoOperation();
        return _decoder ?? throw new InvalidOperationException("the stream compresses: it cannot be read");
    }

    /// <summary>As .NET's <c>CopyTo</c>: a stream that cannot be read, compressing, throws <see cref="NotSupportedException"/>.</summary>
    private ZlibStreamDecoder CopyingDecoderOrThrow()
    {
        EnsureNoOperation();
        return CanRead ? _decoder! : throw new NotSupportedException("the stream cannot be read");
    }

    private ZlibStreamEncoder EncoderOrThrow()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureNoOperation();
        return _encoder ?? throw new InvalidOperationException("the stream decompresses: it cannot be written");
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
        throw new InvalidOperationException("another operation is still running on this stream, on another thread or asynchronously: one at a time");
    /// <summary>
    /// .NET's <c>CopyToStream</c>: what the underlying stream's <see cref="Stream.CopyTo(Stream, int)"/>
    /// writes is the decoder's next input, and the decoder's output goes to the destination, one call at a
    /// time, until the input is taken or the stream has ended.
    /// </summary>
    private sealed class CopySink(ZlibCompressionStream owner, ZlibStreamDecoder decoder, byte[] output, Stream destination) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ObjectDisposedException.ThrowIf(owner._disposed, owner);
            if (count <= 0)
            {
                return;
            }

            if (count > buffer.Length - offset)
            {
                throw new InvalidDataException("the underlying stream wrote more bytes than its buffer holds");
            }

            owner.SetInput(buffer.AsMemory(offset, count));
            while (!owner._finished)
            {
                int written = owner.Inflate(decoder, output);
                if (written > 0)
                {
                    destination.Write(output, 0, written);
                }
                else if (owner.NeedsInput)
                {
                    break;
                }
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(owner._disposed, owner);
            if (count <= 0)
            {
                return Task.CompletedTask;
            }

            if (count > buffer.Length - offset)
            {
                return Task.FromException(new InvalidDataException("the underlying stream wrote more bytes than its buffer holds"));
            }

            return WriteAsyncCore(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(owner._disposed, owner);
            return WriteAsyncCore(buffer, cancellationToken);
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        private async ValueTask WriteAsyncCore(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            owner.SetInput(buffer);
            while (!owner._finished)
            {
                int written = owner.Inflate(decoder, output);
                if (written > 0)
                {
                    await destination.WriteAsync(output.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                }
                else if (owner.NeedsInput)
                {
                    break;
                }
            }
        }
    }
}
