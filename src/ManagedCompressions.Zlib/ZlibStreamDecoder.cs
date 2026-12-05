using System;
using System.Buffers;
using System.Runtime.InteropServices;
using ManagedCompressions.Internal;
using ManagedCompressions.Zlib.Internal;
using static ManagedCompressions.Zlib.Internal.DecodeTables;

namespace ManagedCompressions.Zlib;

/// <summary>
/// Decompresses a raw DEFLATE, zlib or gzip stream piece by piece, in fully managed code: the statuses,
/// counts and bytes .NET 11's <c>DeflateDecoder</c>, <c>ZLibDecoder</c> and <c>GZipDecoder</c> give for
/// the same calls, those of zlib-ng 2.2.5's <c>inflate(Z_NO_FLUSH)</c>, called once per call.
/// </summary>
/// <remarks>
/// <para>
/// Each call decodes as much as the source and the destination allow, and keeps where it stopped, to the
/// bit: the input it took is consumed, even the part of a code it could not finish, as zlib-ng takes it.
/// A match may reach into the output of the calls before, which the decoder keeps in a window of 32 KiB,
/// as zlib-ng does.
/// </para>
/// <para>
/// A decoder keeps its tables and its window from one stream to the next, after <see cref="Reset"/>,
/// which forgets the stream before, as zlib-ng's <c>inflateReset</c> does. It is not thread-safe: use one
/// per thread.
/// </para>
/// <para>
/// An empty span made with <c>default</c> is taken as an empty array is. .NET gives zlib-ng its null
/// pointer, which zlib-ng refuses: there, .NET's decoders return <see cref="OperationStatus.InvalidData"/>
/// for an empty source into an empty destination, where this one returns
/// <see cref="OperationStatus.DestinationTooSmall"/>.
/// </para>
/// </remarks>
public sealed unsafe partial class ZlibStreamDecoder
{
    private const int WindowBits = 15;
    private const uint WindowSize = 1u << WindowBits;

    private readonly uint[] _literals = ZlibDecompressor.Pinned<uint>(LiteralEnough);
    private readonly uint[] _distances = ZlibDecompressor.Pinned<uint>(DistanceEnough);
    private readonly uint[] _codeLengths = ZlibDecompressor.Pinned<uint>(1 << CodeLengthBits);
    private readonly byte[] _lengths = ZlibDecompressor.Pinned<byte>(320);
    /// <summary>
    /// Cleared, unlike the tables: the window's copies read past a match, into bytes the stream has not
    /// written yet, and may leave them in the destination past the content. They must be zeros, not what
    /// the memory held before.
    /// </summary>
    private readonly byte[] _window = GC.AllocateArray<byte>((int)WindowSize + WindowHistory.Padding, pinned: true);

    /// <summary>zlib-ng's <c>wrap</c>: 0 for raw DEFLATE; bit 0 a zlib header, bit 1 a gzip header, bit 2 the checks.</summary>
    private readonly int _wrap;

    private Mode _mode;
    private bool _last;
    private bool _fixed;

    /// <summary>The gzip header's flags; 0 for a zlib stream.</summary>
    private int _flags;
    private uint _check;
    private uint _total;
    private ulong _hold;
    private int _bits;

    /// <summary>A stored block's bytes left, a literal, or a match's length left; a gzip extra field's bytes left.</summary>
    private uint _length;
    private uint _offset;
    private int _extra;
    private int _literalCount;
    private int _distanceCount;
    private int _codeCount;
    private int _have;

    /// <summary>zlib-ng's <c>wsize</c>, <c>whave</c> and <c>wnext</c>: the window is used from the first output on.</summary>
    private uint _windowUsed;
    private uint _windowHave;
    private uint _windowNext;

    private bool _finished;

    /// <summary>Why the stream was refused, given again at every call after: zlib-ng's <c>msg</c>.</summary>
    private ZlibError _error;

    /// <summary>Creates a decoder.</summary>
    /// <param name="format">The container the stream comes in.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="format"/> is not a <see cref="ZlibFormat"/>.</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public ZlibStreamDecoder(ZlibFormat format = ZlibFormat.Zlib)
    {
        Platform.Require();
        _wrap = format switch
        {
            ZlibFormat.Deflate => 0,
            ZlibFormat.Zlib => 5,
            ZlibFormat.Gzip => 6,
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Not a ZlibFormat."),
        };
        Format = format;
        Reset();
    }

    /// <summary>zlib-ng's <c>inflate_mode</c>, in its order, without the states only other flushes reach.</summary>
    private enum Mode
    {
        Head,
        Flags,
        Time,
        Os,
        ExtraLength,
        Extra,
        Name,
        Comment,
        HeaderCrc,
        DictionaryId,
        Dictionary,
        Type,
        Stored,
        Copy,
        Table,
        LengthLengths,
        CodeLengths,
        Length,
        LengthExtra,
        Distance,
        DistanceExtra,
        Match,
        Literal,
        Check,
        TrailerLength,
        Done,
        Bad,
    }

    /// <summary>The container the stream comes in.</summary>
    public ZlibFormat Format { get; }

    /// <summary>
    /// Why the last call returned <see cref="OperationStatus.InvalidData"/>, named after zlib-ng's message;
    /// <see cref="ZlibError.None"/> after any other status.
    /// </summary>
    public ZlibError LastError { get; private set; }

    /// <summary>Whether the stream has ended: a call returned <see cref="OperationStatus.Done"/>.</summary>
    public bool IsFinished => _finished;

    /// <summary>
    /// Starts a new stream, the tables and the window kept and the stream before forgotten: zlib-ng's
    /// <c>inflateReset</c>, as .NET's <c>Reset</c> calls it.
    /// </summary>
    public void Reset()
    {
        // The window's copies read past a match, and may leave what they read in the destination past the
        // content: the window holds zeros there, as a new decoder's does, not the stream before. Until it
        // wraps, the window holds its first bytes: those alone are cleared.
        Array.Clear(_window, 0, (int)_windowHave);

        _mode = Mode.Head;
        _last = false;
        _fixed = false;
        _flags = -1;
        _check = 0;
        _total = 0;
        _hold = 0;
        _bits = 0;
        _length = 0;
        _windowUsed = 0;
        _windowHave = 0;
        _windowNext = 0;
        _finished = false;
        _error = ZlibError.None;
        LastError = ZlibError.None;
    }

    /// <summary>
    /// Decompresses <paramref name="source"/> into <paramref name="destination"/>, as .NET 11's
    /// <c>DeflateDecoder.Decompress</c> does: zlib-ng's <c>inflate(Z_NO_FLUSH)</c>, once.
    /// </summary>
    /// <param name="source">The stream's next bytes.</param>
    /// <param name="destination">Where the content's next bytes are written.</param>
    /// <param name="bytesConsumed">The bytes of the source taken.</param>
    /// <param name="bytesWritten">The bytes of content written.</param>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> once the stream has ended: what follows it in the source is not
    /// taken, and later calls do nothing; <see cref="OperationStatus.DestinationTooSmall"/> when the
    /// destination is full; <see cref="OperationStatus.NeedMoreData"/> when the source is used up;
    /// <see cref="OperationStatus.InvalidData"/> when the stream is not valid, with the counts of what was
    /// taken and written before the check that failed (<see cref="LastError"/>); later calls refuse it
    /// again.
    /// </returns>
    public OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten)
    {
        bytesConsumed = 0;
        bytesWritten = 0;
        if (_finished)
        {
            LastError = ZlibError.None;
            return OperationStatus.Done;
        }

        if (destination.IsEmpty && !source.IsEmpty)
        {
            LastError = ZlibError.None;
            return OperationStatus.DestinationTooSmall;
        }

        int result;
        fixed (byte* src = &MemoryMarshal.GetReference(source))
        fixed (byte* dst = &MemoryMarshal.GetReference(destination))
        {
            result = Inflate(src, source.Length, dst, destination.Length, out bytesConsumed, out bytesWritten);
        }

        GC.KeepAlive(this);
        switch (result)
        {
            case StreamEnd:
                _finished = true;
                return OperationStatus.Done;
            case Ok or BufError:
                return bytesWritten == destination.Length ? OperationStatus.DestinationTooSmall : OperationStatus.NeedMoreData;
            default:
                return OperationStatus.InvalidData;
        }
    }
}
