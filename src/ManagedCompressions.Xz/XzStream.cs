using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;

namespace ManagedCompressions.Xz;

/// <summary>
/// A <see cref="Stream"/> that decompresses the <c>.xz</c> data of another one, through an
/// <see cref="XzDecoder"/>: every stream of it, with the padding between and after them, as the
/// <c>xz</c> program reads a file.
/// </summary>
/// <remarks>
/// <para>
/// A read returns as soon as it has content, rather than wait for more of the underlying stream. The end
/// of the underlying stream ends this one between streams, after padding of a multiple of four bytes;
/// anywhere else, the read throws <see cref="InvalidDataException"/>, as for any data that is not
/// <c>.xz</c>, with the verdict liblzma gives at the end of its input.
/// </para>
/// <para>
/// Compression is not available yet: the constructors refuse <see cref="CompressionMode.Compress"/>.
/// </para>
/// <para>
/// Not thread-safe, as streams are not; and one asynchronous operation at a time, as with
/// System.IO.Compression's streams: another one meanwhile, or a synchronous one, throws
/// <see cref="InvalidOperationException"/>.
/// </para>
/// </remarks>
public sealed class XzStream : Stream
{
    /// <summary>The input read from the underlying stream at a time: an LZMA chunk and its header.</summary>
    private const int InputSize = (64 * 1024) + 64;

    private readonly XzDecoder _decoder;
    private readonly bool _leaveOpen;
    private Stream? _stream;
    private byte[]? _input;
    private int _inputStart;
    private int _inputEnd;
    private bool _ended;

    /// <summary>1 while an asynchronous operation runs, 0 otherwise.</summary>
    private int _asyncOperation;

    /// <summary>Decompresses from <paramref name="stream"/>, which the stream disposes of with itself.</summary>
    /// <param name="stream">Where the compressed data comes from.</param>
    /// <param name="mode"><see cref="CompressionMode.Decompress"/>: compression is not available yet.</param>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be read.</exception>
    /// <exception cref="NotSupportedException"><paramref name="mode"/> is <see cref="CompressionMode.Compress"/>.</exception>
    public XzStream(Stream stream, CompressionMode mode)
        : this(stream, mode, leaveOpen: false)
    {
    }

    /// <summary>Decompresses from <paramref name="stream"/>.</summary>
    /// <param name="stream">Where the compressed data comes from.</param>
    /// <param name="mode"><see cref="CompressionMode.Decompress"/>: compression is not available yet.</param>
    /// <param name="leaveOpen">Whether <paramref name="stream"/> stays open once this stream is disposed of.</param>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be read.</exception>
    /// <exception cref="NotSupportedException"><paramref name="mode"/> is <see cref="CompressionMode.Compress"/>.</exception>
    public XzStream(Stream stream, CompressionMode mode, bool leaveOpen)
        : this(stream, Decoder(mode), leaveOpen)
    {
    }

    /// <summary>Decompresses from <paramref name="stream"/> with <paramref name="options"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be read.</exception>
    public XzStream(Stream stream, XzDecompressionOptions options, bool leaveOpen = false)
        : this(stream, new XzDecoder(options ?? throw new ArgumentNullException(nameof(options))), leaveOpen)
    {
    }

    /// <summary>
    /// Decompresses from <paramref name="stream"/> with <paramref name="decoder"/>, which the stream
    /// resets and then uses, and which must not serve anything else meanwhile.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> or <paramref name="decoder"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be read.</exception>
    public XzStream(Stream stream, XzDecoder decoder, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(decoder);
        if (!stream.CanRead)
        {
            throw new ArgumentException("The stream cannot be read.", nameof(stream));
        }

        _stream = stream;
        _decoder = decoder;
        _decoder.Reset();
        _leaveOpen = leaveOpen;
    }

    /// <summary>The underlying stream.</summary>
    /// <exception cref="ObjectDisposedException">The stream is disposed of.</exception>
    public Stream BaseStream => _stream ?? throw new ObjectDisposedException(nameof(XzStream));

    /// <inheritdoc/>
    public override bool CanRead => _stream is not null;

    /// <inheritdoc/>
    public override bool CanWrite => false;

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
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void Flush()
    {
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidDataException">The data is not valid <c>.xz</c>, or ends inside a stream.</exception>
    public override int Read(Span<byte> buffer)
    {
        EnsureNoAsync();
        Stream stream = EnsureOpen();
        if (buffer.IsEmpty)
        {
            return 0;
        }

        while (true)
        {
            if (_inputStart == _inputEnd && !_ended)
            {
                _input ??= ArrayPool<byte>.Shared.Rent(InputSize);
                int read = stream.Read(_input, 0, InputSize);
                Filled(read);
            }

            if (Decode(buffer, out int written))
            {
                return written;
            }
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
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Stream stream = EnsureOpen();
        if (Interlocked.Exchange(ref _asyncOperation, 1) != 0)
        {
            throw new InvalidOperationException("Another operation is in progress on the stream.");
        }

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
                    _input ??= ArrayPool<byte>.Shared.Rent(InputSize);
                    int read = await stream.ReadAsync(_input.AsMemory(0, InputSize), cancellationToken).ConfigureAwait(false);
                    Filled(read);
                }

                if (Decode(buffer.Span, out int written))
                {
                    return written;
                }
            }
        }
        finally
        {
            Volatile.Write(ref _asyncOperation, 0);
        }
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        try
        {
            if (disposing && _stream is not null && !_leaveOpen)
            {
                _stream.Dispose();
            }
        }
        finally
        {
            _stream = null;
            if (_input is not null)
            {
                ArrayPool<byte>.Shared.Return(_input);
                _input = null;
            }

            base.Dispose(disposing);
        }
    }

    /// <inheritdoc/>
    public override async ValueTask DisposeAsync()
    {
        if (_stream is not null && !_leaveOpen)
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }

        Dispose(false);
        GC.SuppressFinalize(this);
    }

    private static XzDecoder Decoder(CompressionMode mode) => mode switch
    {
        CompressionMode.Decompress => new XzDecoder(),
        CompressionMode.Compress => throw new NotSupportedException("XZ compression is not available yet."),
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Not a compression mode."),
    };

    private void Filled(int read)
    {
        _inputStart = 0;
        _inputEnd = read;
        _ended = read == 0;
    }

    /// <summary>Decodes what input there is into <paramref name="buffer"/>: whether the read is over, with what it wrote.</summary>
    private bool Decode(Span<byte> buffer, out int written)
    {
        OperationStatus status = _decoder.Decompress(_input.AsSpan(_inputStart, _inputEnd - _inputStart), buffer, out int consumed, out written);
        _inputStart += consumed;
        if (status == OperationStatus.InvalidData)
        {
            throw new InvalidDataException($"The data is not valid .xz: {_decoder.LastError}.");
        }

        if (written > 0)
        {
            return true;
        }

        if (_inputStart < _inputEnd || !_ended)
        {
            return false;
        }

        // The end of the underlying stream: between streams, or a verdict.
        XzError error = _decoder.EndOfInput();
        return error == XzError.None
            ? true
            : throw new InvalidDataException(error == XzError.Truncated
                ? "The .xz data ends inside a stream."
                : $"The data is not valid .xz: {error}.");
    }

    private Stream EnsureOpen() => _stream ?? throw new ObjectDisposedException(nameof(XzStream));

    private void EnsureNoAsync()
    {
        if (Volatile.Read(ref _asyncOperation) != 0)
        {
            throw new InvalidOperationException("Another operation is in progress on the stream.");
        }
    }
}
