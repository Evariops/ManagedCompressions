using System;
using System.Buffers;
using System.Buffers.Binary;
using ManagedCompressions.Internal;
using ManagedCompressions.Xz.Internal;

namespace ManagedCompressions.Xz;

/// <summary>
/// Decompresses <c>.lzma</c> files (LZMA_Alone) as they arrive and room comes for the content, with
/// <see cref="OperationStatus"/> calls shaped as System.IO.Compression's decoders. The streaming
/// counterpart of <see cref="LzmaDecompressor"/>.
/// </summary>
/// <remarks>
/// <para>
/// It accepts and refuses what liblzma 5.8.4's <c>lzma_alone_decoder</c> does, however the file
/// arrives, and data after the file's end as the <c>xz</c> program does. Its memory is bounded by the
/// dictionary the header declares, at most <see cref="XzDecompressionOptions.MaxDictionarySize"/>: a
/// window of the dictionary and half as much again (2 MiB at least), or of the declared content size
/// when smaller, and 64 KiB of input.
/// </para>
/// <para>
/// The LZMA data has no chunks: the decoder decodes it a symbol at a time while it holds more than 20 bytes of
/// input, more than any symbol reads; with fewer, it tries them as the end of the file, and
/// undoes the try when they are not.
/// </para>
/// <para>A decoder serves one file at a time, and is not thread-safe. Once warm, it allocates nothing.</para>
/// </remarks>
public sealed unsafe class LzmaDecoder
{
    private const int InputSize = 1 << 16;

    /// <summary>The least room the window keeps past the decoding position: 64 KiB, far over a symbol's 273 bytes.</summary>
    private const int Room = 1 << 16;

    private enum Stage
    {
        Header,
        Data,
        End,
        Failed,
    }

    private readonly LzmaSymbolDecoder _lzma = new();
    private readonly long _maxDictionarySize;
    private readonly byte[] _header = new byte[LzmaAlone.HeaderSize];
    private readonly byte[] _input = GC.AllocateUninitializedArray<byte>(InputSize, pinned: true);

    private Stage _stage;
    private int _headerPos;

    /// <summary>The input held: from <see cref="_inStart"/> to <see cref="_inEnd"/> in <see cref="_input"/>.</summary>
    private int _inStart;
    private int _inEnd;
    private bool _rangeStarted;

    /// <summary>Whether the size is known, and what of it is left to decode.</summary>
    private bool _known;
    private ulong _remaining;

    /// <summary>The window: the content, of which the dictionary's size before <see cref="_pos"/> is kept.</summary>
    private byte[] _window = [];
    private long _windowLimit;
    private int _pos;
    private int _flushed;
    private long _sinceReset;
    private nint _dictionarySize;

    /// <summary>Creates a decoder for dictionaries of up to <see cref="XzDecompressionOptions.DefaultMaxDictionarySize"/>.</summary>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian: see the README.</exception>
    public LzmaDecoder()
        : this(null)
    {
    }

    /// <summary>Creates a decoder with <paramref name="options"/>, which are read once, here: <see cref="XzDecompressionOptions.MaxDictionarySize"/>.</summary>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian: see the README.</exception>
    public LzmaDecoder(XzDecompressionOptions? options)
    {
        LittleEndian.Require();
        _maxDictionarySize = options?.MaxDictionarySize ?? XzDecompressionOptions.DefaultMaxDictionarySize;
        Reset();
    }

    /// <summary>
    /// Why the decoder refused the file: <see cref="XzError.None"/> unless a call returned
    /// <see cref="OperationStatus.InvalidData"/>.
    /// </summary>
    public XzError LastError { get; private set; }

    /// <summary>The memory the decoder holds on to, its window and buffers, roughly.</summary>
    internal long RetainedBytes => (long)_window.Length + _input.Length;

    /// <summary>
    /// Decodes as much of <paramref name="source"/> as it can into <paramref name="destination"/>.
    /// </summary>
    /// <param name="source">The file's next bytes; those taken need not be passed again.</param>
    /// <param name="destination">Where the content goes, from its start.</param>
    /// <param name="bytesConsumed">The bytes of <paramref name="source"/> taken.</param>
    /// <param name="bytesWritten">The bytes of content written to <paramref name="destination"/>.</param>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> when the file ends and all its content has been written: the
    /// source must end there. <see cref="OperationStatus.NeedMoreData"/> when the source has been taken
    /// whole inside the file, whose content so far has been written.
    /// <see cref="OperationStatus.DestinationTooSmall"/> when the destination is full, with more content
    /// to come. <see cref="OperationStatus.InvalidData"/> when the file is not valid <c>.lzma</c>, or
    /// data follows its end (see <see cref="LastError"/>): from then on, until <see cref="Reset"/>, the
    /// decoder refuses every call.
    /// </returns>
    public OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten)
    {
        int inPos = 0;
        int outPos = 0;
        OperationStatus status = Run(source, ref inPos, destination, ref outPos);
        bytesConsumed = inPos;
        bytesWritten = outPos;
        return status;
    }

    /// <summary>Forgets the file in progress and any refusal: the next call starts a new file. The buffers are kept.</summary>
    public void Reset()
    {
        _stage = Stage.Header;
        _headerPos = 0;
        LastError = XzError.None;
    }

    /// <summary>
    /// What the end of the input means where the decoder stands, as liblzma's <c>LZMA_FINISH</c> finds:
    /// <see cref="XzError.None"/> at the file's end, otherwise why the input cannot end here.
    /// </summary>
    internal XzError EndOfInput() => _stage switch
    {
        Stage.End => XzError.None,
        Stage.Failed => LastError,
        _ => XzError.Truncated,
    };

    private OperationStatus Fail(XzError error)
    {
        _stage = Stage.Failed;
        LastError = error;
        return OperationStatus.InvalidData;
    }

    private OperationStatus Run(ReadOnlySpan<byte> source, ref int inPos, Span<byte> destination, ref int outPos)
    {
        while (true)
        {
            switch (_stage)
            {
                case Stage.Failed:
                    return OperationStatus.InvalidData;

                case Stage.Header:
                {
                    int take = Math.Min(LzmaAlone.HeaderSize - _headerPos, source.Length - inPos);
                    source.Slice(inPos, take).CopyTo(_header.AsSpan(_headerPos));
                    inPos += take;
                    _headerPos += take;
                    if (_headerPos > 0 && !LzmaAlone.TryReadProperties(_header[0], out _, out _, out _))
                    {
                        return Fail(XzError.NotLzma);
                    }

                    if (_headerPos < LzmaAlone.HeaderSize)
                    {
                        return OperationStatus.NeedMoreData;
                    }

                    XzError error = StartData();
                    if (error != XzError.None)
                    {
                        return Fail(error);
                    }

                    _stage = Stage.Data;
                    break;
                }

                case Stage.Data:
                {
                    if (!HandOut(destination, ref outPos))
                    {
                        return OperationStatus.DestinationTooSmall;
                    }

                    // The input held, topped up from the source.
                    if (_inStart > 0 && (_inEnd == InputSize || inPos < source.Length))
                    {
                        _input.AsSpan(_inStart, _inEnd - _inStart).CopyTo(_input);
                        _inEnd -= _inStart;
                        _inStart = 0;
                    }

                    int take = Math.Min(InputSize - _inEnd, source.Length - inPos);
                    source.Slice(inPos, take).CopyTo(_input.AsSpan(_inEnd));
                    inPos += take;
                    _inEnd += take;

                    LzmaStatus status = Decode(final: false);
                    if (status == LzmaStatus.Paused && _pos == _flushed && _inEnd - _inStart <= LzmaSymbolDecoder.InputRequired)
                    {
                        // Short of input with nothing decoded: more from the source, or, the source taken
                        // whole, the bytes held tried as the file's end.
                        if (inPos < source.Length)
                        {
                            break;
                        }

                        status = TryEnd();
                        if (status == LzmaStatus.InputEnd)
                        {
                            return OperationStatus.NeedMoreData;
                        }
                    }

                    switch (status)
                    {
                        case LzmaStatus.Done:
                            _stage = Stage.End;
                            break;
                        case LzmaStatus.Corrupt:
                            return Fail(XzError.CorruptData);
                        case LzmaStatus.InputEnd:
                            return OperationStatus.NeedMoreData;
                    }

                    // Paused, short of room or of input, the content goes out and more comes in.
                    break;
                }

                default:
                {
                    // Stage.End: the content goes out; nothing may follow the file.
                    if (!HandOut(destination, ref outPos))
                    {
                        return OperationStatus.DestinationTooSmall;
                    }

                    if (_inEnd > _inStart || inPos < source.Length)
                    {
                        return Fail(XzError.TrailingData);
                    }

                    return OperationStatus.Done;
                }
            }
        }
    }

    /// <summary>The header read: the LZMA state, the window's bounds.</summary>
    private XzError StartData()
    {
        LzmaAlone.TryReadProperties(_header[0], out int lc, out int lp, out int pb);
        uint dictionary = BinaryPrimitives.ReadUInt32LittleEndian(_header.AsSpan(1));
        ulong size = BinaryPrimitives.ReadUInt64LittleEndian(_header.AsSpan(5));
        long rounded = (Math.Max(dictionary, 4096u) + 15L) & ~15L;
        if (rounded > _maxDictionarySize)
        {
            return XzError.DictionaryTooLarge;
        }

        _lzma.Reset(lc, lp, pb);
        _dictionarySize = (nint)rounded;
        _known = size != LzmaAlone.UnknownSize;
        _remaining = size;

        // The dictionary and half as much again, 2 MiB at least, or the declared size when smaller.
        long limit = rounded + Math.Max(rounded / 2, 1L << 21);
        _windowLimit = _known && size < (ulong)limit ? (long)size : limit;
        _pos = 0;
        _flushed = 0;
        _sinceReset = 0;
        _inStart = 0;
        _inEnd = 0;
        _rangeStarted = false;
        return XzError.None;
    }

    /// <summary>The content decoded and not yet out, into the destination: whether all of it went.</summary>
    private bool HandOut(Span<byte> destination, ref int outPos)
    {
        int count = Math.Min(_pos - _flushed, destination.Length - outPos);
        _window.AsSpan(_flushed, count).CopyTo(destination[outPos..]);
        _flushed += count;
        outPos += count;
        return _flushed == _pos;
    }

    /// <summary>
    /// Decodes from the input held into the window, room made first: pausing short of input or of
    /// room, or, <paramref name="final"/>, running to the end of the input held.
    /// </summary>
    private LzmaStatus Decode(bool final)
    {
        int held = _inEnd - _inStart;
        if (!_rangeStarted && held < 5 && !final)
        {
            return LzmaStatus.Paused;
        }

        EnsureRoom();
        LzmaFlags flags = (_rangeStarted ? LzmaFlags.Resume : LzmaFlags.None)
            | (final ? LzmaFlags.None : LzmaFlags.MoreInput)
            | LzmaFlags.KeepRoom
            | (_known ? LzmaFlags.EndMarkerAllowed : LzmaFlags.EndMarkerRequired);
        LzmaStatus status;
        nint consumed;
        int produced;
        fixed (byte* input = _input)
        fixed (byte* window = _window)
        {
            byte* start = window + _pos;
            byte* outputEnd = window + Math.Min(_window.Length, _windowLimit);
            byte* chunkEnd = _known && _remaining <= (ulong)(outputEnd - start) ? start + (nint)_remaining : outputEnd + 1;
            byte* position = start;
            Bounds.Within(start, (nint)(outputEnd - start), window, window + _window.Length);
            status = _lzma.DecodeChunk(input + _inStart, input + _inEnd, out consumed, _sinceReset, _dictionarySize, ref position, chunkEnd, outputEnd, flags);
            produced = (int)(position - start);
        }

        if (status == LzmaStatus.InputEnd && !_rangeStarted)
        {
            // The range decoder's first bytes are not all there: nothing is taken.
            return status;
        }

        _rangeStarted = _rangeStarted || status != LzmaStatus.Corrupt || consumed >= 5;
        _inStart += (int)consumed;
        _pos += produced;
        _sinceReset += produced;
        if (_known)
        {
            _remaining -= (ulong)produced;
        }

        return status;
    }

    /// <summary>
    /// Decodes the input held as the file's end; undone when it runs out (<see cref="LzmaStatus.InputEnd"/>),
    /// which more input would have gone on from.
    /// </summary>
    private LzmaStatus TryEnd()
    {
        EnsureRoom();
        _lzma.Save();
        (int inStart, int pos, long sinceReset, ulong remaining) = (_inStart, _pos, _sinceReset, _remaining);
        LzmaStatus status = Decode(final: true);
        if (status == LzmaStatus.InputEnd)
        {
            _lzma.Restore();
            (_inStart, _pos, _sinceReset, _remaining) = (inStart, pos, sinceReset, remaining);
        }

        return status;
    }

    /// <summary>
    /// Makes room in the window past the decoding position, once all the content has gone out: grows it
    /// up to its limit, then moves the dictionary to its start.
    /// </summary>
    private void EnsureRoom()
    {
        long wanted = _known ? (long)Math.Min(_remaining, (ulong)Room) : Room;
        if ((long)_pos + wanted <= Math.Min(_window.Length, _windowLimit) || _pos != _flushed)
        {
            return;
        }

        int keep = (int)Math.Min(Math.Min(_sinceReset, _dictionarySize), _pos);
        long required = keep + wanted;
        if (_window.Length < required || (_pos + wanted > _window.Length && _window.Length < _windowLimit))
        {
            long size = Math.Max(required, Math.Min(_windowLimit, Math.Max((long)_window.Length * 2, 1 << 16)));
            byte[] window = GC.AllocateUninitializedArray<byte>((int)size, pinned: true);
            _window.AsSpan(_pos - keep, keep).CopyTo(window);
            _window = window;
        }
        else
        {
            _window.AsSpan(_pos - keep, keep).CopyTo(_window);
        }

        _pos = keep;
        _flushed = keep;
    }
}
