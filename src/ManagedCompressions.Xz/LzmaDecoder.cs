using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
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
/// It accepts and refuses what liblzma 5.8.5's <c>lzma_alone_decoder</c> does, however the file
/// arrives, and data after the file's end as the <c>xz</c> program does. Its memory is bounded by the
/// dictionary the header declares, at most <see cref="XzDecompressionOptions.MaxDictionarySize"/>: a
/// window of the dictionary and half as much again (2 MiB at least), or of the declared content size
/// when smaller.
/// </para>
/// <para>
/// The LZMA data has no chunks: the decoder decodes it in place, a symbol at a time, while the source
/// holds more than 20 bytes of it, more than any symbol reads. It keeps the last bytes, and tries them
/// as the end of the file, undoing the try when they are not; it takes nothing past the end.
/// </para>
/// <para>
/// A call that throws, out of memory, loses the content it had decoded: the next calls throw
/// <see cref="InvalidOperationException"/> until <see cref="Reset"/>, rather than go on past it to an end
/// that nothing in the format, which has no check, would tell from the content's.
/// </para>
/// <para>A decoder serves one file at a time, and is not thread-safe. Once warm, it allocates nothing.</para>
/// </remarks>
public sealed unsafe class LzmaDecoder : IPooledCodec
{
    /// <summary>The least room the window keeps past the decoding position: 64 KiB, far over a symbol's 273 bytes.</summary>
    private const int Room = 1 << 16;

    /// <summary>
    /// The content a stretch of decoding writes into the window at most, before it goes out: whatever
    /// room the window has, so that how far a call decodes does not depend on it (<see cref="EnsureRoom"/>).
    /// </summary>
    private const int Stretch = Room / 2;

    /// <summary>The input held between calls, too short to decode a symbol, and what a call adds to it.</summary>
    private const int HoldSize = 128;

    /// <summary>A source decodes in place when it holds more than a symbol's most and the range decoder's start.</summary>
    private const int DirectMin = LzmaSymbolDecoder.InputRequired + 5;

    private enum Stage
    {
        Header,
        Data,
        End,

        /// <summary>The data is corrupt: what was decoded before the corrupt symbol goes out, then the refusal.</summary>
        Corrupt,
        Failed,

        /// <summary>A call threw: the file cannot go on, short of the content it lost.</summary>
        Broken,
    }

    private readonly LzmaSymbolDecoder _lzma = new();
    private readonly long _maxDictionarySize;
    private readonly byte[] _header = new byte[LzmaAlone.HeaderSize];
    private readonly byte[] _hold = GC.AllocateUninitializedArray<byte>(HoldSize, pinned: true);

    /// <summary>Raw LZMA1: no header, these properties instead, and the input left after the data's end untaken.</summary>
    private readonly bool _raw;
    private readonly byte _rawProperties;
    private readonly uint _rawDictionary;
    private readonly ulong _rawSize;

    private Stage _stage;
    private int _headerPos;

    /// <summary>The input held: its last bytes, all of the data.</summary>
    private int _held;
    private bool _rangeStarted;

    /// <summary>Whether the size is known, and what of it is left to decode.</summary>
    private bool _known;
    private ulong _remaining;

    /// <summary>The window: the content, of which the dictionary's size before <see cref="_pos"/> is kept.</summary>
    private byte[] _window = [];
    private long _windowLimit;
    private int _pos;
    private int _flushed;

    /// <summary>
    /// Where the stretch of decoding under way ends, in the window: <see cref="Stretch"/> past where it
    /// started, or the content's declared end (<see cref="EnsureRoom"/>).
    /// </summary>
    private int _stretchEnd;
    private long _sinceReset;
    private nint _dictionarySize;

    /// <summary>Creates a decoder for dictionaries of up to <see cref="XzDecompressionOptions.DefaultMaxDictionarySize"/>.</summary>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public LzmaDecoder()
        : this(null)
    {
    }

    /// <summary>Creates a decoder with <paramref name="options"/>, which are read once, here: <see cref="XzDecompressionOptions.MaxDictionarySize"/>.</summary>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public LzmaDecoder(XzDecompressionOptions? options)
    {
        Platform.Require();
        _maxDictionarySize = options?.MaxDictionarySize ?? XzDecompressionOptions.DefaultMaxDictionarySize;
        Reset();
    }

    /// <summary>
    /// A decoder of raw LZMA1, as <c>lzma_raw_decoder</c> with <c>LZMA_FILTER_LZMA1EXT</c>: the
    /// properties byte, the dictionary, the size (all ones when unknown), the end of payload marker
    /// allowed after a known size; the input after the data's end left untaken.
    /// </summary>
    internal LzmaDecoder(byte properties, uint dictionary, ulong size, XzDecompressionOptions? options)
    {
        Platform.Require();
        _maxDictionarySize = options?.MaxDictionarySize ?? XzDecompressionOptions.DefaultMaxDictionarySize;
        _raw = true;
        _rawProperties = properties;
        _rawDictionary = dictionary;
        _rawSize = size;
        Reset();
    }

    /// <summary>
    /// Why the decoder refused the file: <see cref="XzError.None"/> unless a call returned
    /// <see cref="OperationStatus.InvalidData"/>.
    /// </summary>
    public XzError LastError { get; private set; }

    /// <summary>The memory the decoder holds on to, its window, roughly.</summary>
    internal long RetainedBytes => _window.Length;

    long IPooledCodec.RetainedBytes => RetainedBytes;

    /// <summary>Between files, lets go of the window when it holds more than <paramref name="limit"/>: it grows again with the next file.</summary>
    void IPooledCodec.Trim(long limit)
    {
        if (_window.Length > limit)
        {
            _window = [];
        }
    }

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
    /// data follows its end (see <see cref="LastError"/>), once the content decoded before the corrupt
    /// data has been written: from then on, until <see cref="Reset"/>, the decoder refuses every call.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// An earlier call threw, which lost the content it had decoded: <see cref="Reset"/> begins another file.
    /// </exception>
    public OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten)
    {
        ThrowIfBroken();
        int inPos = 0;
        int outPos = 0;
        OperationStatus status;
        try
        {
            status = Run(source, ref inPos, destination, ref outPos);
        }
        catch
        {
            // What the call had decoded, and counted as given out, never reached the caller. A decoder that
            // went on would leave it out without a word, so this one refuses to until a reset.
            _stage = Stage.Broken;
            throw;
        }

        bytesConsumed = inPos;
        bytesWritten = outPos;
        return status;
    }

    private void ThrowIfBroken()
    {
        if (_stage == Stage.Broken)
        {
            throw new InvalidOperationException("A call threw while decompressing: some of the content is lost, and the decoder goes no further until a reset.");
        }
    }

    /// <summary>
    /// Forgets the file in progress and any refusal: the next call starts a new file. The buffers are kept.
    /// The one way on for a decoder a call threw from.
    /// </summary>
    public void Reset()
    {
        _stage = Stage.Header;
        _headerPos = 0;
        LastError = XzError.None;
        if (_raw)
        {
            LzmaAlone.TryReadProperties(_rawProperties, out int lc, out int lp, out int pb);
            XzError error = StartData(lc, lp, pb, _rawDictionary, _rawSize);
            _stage = error == XzError.None ? Stage.Data : Stage.Failed;
            LastError = error;
        }
    }

    /// <summary>
    /// What the end of the input means where the decoder stands, as liblzma's <c>LZMA_FINISH</c> finds:
    /// <see cref="XzError.None"/> at the file's end, otherwise why the input cannot end here.
    /// </summary>
    /// <remarks>
    /// Any verdict but <see cref="XzError.None"/> is final, as a refusal of <see cref="Decompress"/> is,
    /// and as <see cref="XzDecoder"/>'s: the decoder refuses every call after it with that verdict,
    /// until <see cref="Reset"/>, and this gives it again.
    /// </remarks>
    internal XzError EndOfInput()
    {
        ThrowIfBroken();
        XzError verdict = _stage switch
        {
            Stage.End => XzError.None,
            Stage.Failed => LastError,
            Stage.Corrupt => XzError.CorruptData,
            _ => XzError.Truncated,
        };

        if (verdict != XzError.None && _stage != Stage.Failed)
        {
            Fail(verdict);
        }

        return verdict;
    }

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
                    bool valid = LzmaAlone.TryReadProperties(_header[0], out int lc, out int lp, out int pb);
                    if (_headerPos > 0 && !valid)
                    {
                        return Fail(XzError.NotLzma);
                    }

                    if (_headerPos < LzmaAlone.HeaderSize)
                    {
                        return OperationStatus.NeedMoreData;
                    }

                    XzError error = StartData(
                        lc, lp, pb, BinaryPrimitives.ReadUInt32LittleEndian(_header.AsSpan(1)), BinaryPrimitives.ReadUInt64LittleEndian(_header.AsSpan(5)));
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

                    switch (Step(source, ref inPos))
                    {
                        case LzmaStatus.Done:
                            _stage = Stage.End;
                            break;
                        case LzmaStatus.Corrupt:
                            // The content before the corrupt symbol goes out first, as liblzma copies what
                            // it decoded before it fails: all of it, whatever stretch the window let this
                            // step decode, so that what comes out before the refusal does not depend on the
                            // window the files before left.
                            _stage = Stage.Corrupt;
                            break;
                        case LzmaStatus.InputEnd:
                            return OperationStatus.NeedMoreData;
                    }

                    // Paused, short of room or of input: the content goes out, more comes in.
                    break;
                }

                case Stage.Corrupt:
                {
                    return HandOut(destination, ref outPos) ? Fail(XzError.CorruptData) : OperationStatus.DestinationTooSmall;
                }

                default:
                {
                    // Stage.End: the content goes out. Nothing may follow a file; raw data leaves what follows it.
                    if (!HandOut(destination, ref outPos))
                    {
                        return OperationStatus.DestinationTooSmall;
                    }

                    return !_raw && inPos < source.Length ? Fail(XzError.TrailingData) : OperationStatus.Done;
                }
            }
        }
    }

    /// <summary>The LZMA state and the window's bounds, for data of these properties.</summary>
    private XzError StartData(int lc, int lp, int pb, uint dictionary, ulong size)
    {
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
        _stretchEnd = 0;
        _sinceReset = 0;
        _held = 0;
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
    /// A stretch of decoding: <see cref="LzmaStatus.Paused"/> short of room or of input,
    /// <see cref="LzmaStatus.InputEnd"/> once the source is taken whole and what is held is not the end,
    /// otherwise the data's end or its corruption. Only the data is taken from the source.
    /// </summary>
    private LzmaStatus Step(ReadOnlySpan<byte> source, ref int inPos)
    {
        if (_held == 0 && source.Length - inPos > DirectMin)
        {
            // In place, up to the source's last bytes or the window's end.
            LzmaStatus direct = Decode(source[inPos..], final: false, out int consumed);
            inPos += consumed;
            return direct;
        }

        // The bytes held, which are the data's, and as many of the source as fit after them, taken for now.
        int old = _held;
        int append = Math.Min(HoldSize - old, source.Length - inPos);
        source.Slice(inPos, append).CopyTo(_hold.AsSpan(old));
        _held = old + append;
        inPos += append;
        LzmaStatus status = Decode(_hold.AsSpan(0, _held), final: false, out int used);
        if (status == LzmaStatus.Paused && inPos == source.Length && _held - used <= LzmaSymbolDecoder.InputRequired)
        {
            // The source taken whole, short of input: what is left tried as the data's end.
            append = Math.Min(_held - used, append);
            Keep(used);
            status = TryEnd(out used);
            if (status == LzmaStatus.InputEnd)
            {
                // Not the end: all of it is the data's, kept.
                return status;
            }
        }

        // The bytes taken from this source and not decoded go back to it; those held before are the data's.
        int givenBack = Math.Min(_held - used, append);
        inPos -= givenBack;
        _held -= givenBack;
        Keep(used);
        return status;
    }

    /// <summary>Drops the first <paramref name="used"/> bytes held.</summary>
    private void Keep(int used)
    {
        _hold.AsSpan(used, _held - used).CopyTo(_hold);
        _held -= used;
    }

    /// <summary>
    /// Decodes the bytes held as the data's end; undone when they run out (<see cref="LzmaStatus.InputEnd"/>),
    /// which more input would have gone on from.
    /// </summary>
    private LzmaStatus TryEnd(out int used)
    {
        EnsureRoom();
        _lzma.Save();
        (int pos, long sinceReset, ulong remaining, bool rangeStarted) = (_pos, _sinceReset, _remaining, _rangeStarted);
        LzmaStatus status = Decode(_hold.AsSpan(0, _held), final: true, out used);
        if (status == LzmaStatus.InputEnd)
        {
            _lzma.Restore();
            (_pos, _sinceReset, _remaining, _rangeStarted) = (pos, sinceReset, remaining, rangeStarted);
            used = 0;
        }

        return status;
    }

    /// <summary>
    /// Decodes from <paramref name="input"/> into the window, room made first: pausing short of input or of
    /// room, or, <paramref name="final"/>, running to the input's end.
    /// </summary>
    private LzmaStatus Decode(ReadOnlySpan<byte> input, bool final, out int consumed)
    {
        consumed = 0;
        if (!_rangeStarted && input.Length < 5)
        {
            // rc_read_init refuses a first byte other than zero as soon as it reads it.
            return input.Length > 0 && input[0] != 0 ? LzmaStatus.Corrupt : final ? LzmaStatus.InputEnd : LzmaStatus.Paused;
        }

        EnsureRoom();
        LzmaFlags flags = (_rangeStarted ? LzmaFlags.Resume : LzmaFlags.None)
            | (final ? LzmaFlags.None : LzmaFlags.MoreInput)
            | LzmaFlags.KeepRoom
            | (_known ? LzmaFlags.EndMarkerAllowed : LzmaFlags.EndMarkerRequired);
        LzmaStatus status;
        nint read;
        int produced;
        byte empty = 0;
        fixed (byte* pinned = input)
        fixed (byte* window = _window)
        {
            // An empty input still has an address, below which the decoder's look-ahead bound lies.
            byte* src = pinned == null ? &empty : pinned;
            byte* start = window + _pos;
            byte* outputEnd = window + _stretchEnd;
            byte* chunkEnd = _known && _remaining <= (ulong)(outputEnd - start) ? start + (nint)_remaining : outputEnd + 1;
            byte* position = start;
            Bounds.Within(start, (nint)(outputEnd - start), window, window + _window.Length);
            status = _lzma.DecodeChunk(src, src + input.Length, out read, _sinceReset, _dictionarySize, ref position, chunkEnd, outputEnd, flags);
            produced = (int)(position - start);
        }

        if (status == LzmaStatus.InputEnd)
        {
            // Run out in the end's try: undone by the caller.
            return status;
        }

        _rangeStarted = _rangeStarted || status != LzmaStatus.Corrupt || read >= 5;
        consumed = (int)read;
        _pos += produced;
        _sinceReset += produced;
        if (_known)
        {
            _remaining -= (ulong)produced;
        }

        return status;
    }

    /// <summary>
    /// Once all the content has gone out, starts a stretch of decoding: makes room in the window past the
    /// decoding position, growing it up to its limit, then moving the dictionary to its start, and ends
    /// the stretch <see cref="Stretch"/> past that position, or at the content's declared end. While the
    /// dictionary to keep is a quarter of the window at most, it is moved rather than the window grown,
    /// the room then three quarters of the window at least: a small file never needs more than the first
    /// window. Before the content has gone out, the stretch under way goes on.
    /// </summary>
    /// <remarks>
    /// The stretch's length does not depend on the window, which the files before may have grown: a call
    /// into a destination too small decodes as far ahead of it, and takes as much input, as a new
    /// decoder's. Up to the window's end, a decoder whose window had grown took more.
    /// </remarks>
    private void EnsureRoom()
    {
        if (_pos != _flushed)
        {
            return;
        }

        long wanted = _known ? (long)Math.Min(_remaining, (ulong)Room) : Room;
        if ((long)_pos + wanted > Math.Min(_window.Length, _windowLimit))
        {
            int keep = (int)Math.Min(Math.Min(_sinceReset, _dictionarySize), _pos);
            long required = keep + wanted;
            bool moveOnly = _window.Length >= Room && keep <= _window.Length / 4;
            if (!moveOnly && (_window.Length < required || (_pos + wanted > _window.Length && _window.Length < _windowLimit)))
            {
                long size = Math.Max(required, Math.Min(_windowLimit, Math.Max((long)_window.Length * 2, 1 << 16)));
                // Not pinned: the decoding pins it for its call (fixed), as XzDecoder's window. On the
                // pinned heap, it could never be compacted, up to 1.5 GiB of it.
                byte[] window = GC.AllocateUninitializedArray<byte>((int)size);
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

        // The room is the content left or three quarters of Room at least: a stretch of Room / 2 fits.
        int stretch = (int)Math.Min(wanted, Stretch);
        int roomEnd = (int)Math.Min(_window.Length, _windowLimit);
        Debug.Assert(_pos + stretch <= roomEnd, "the window has room for a whole stretch");
        _stretchEnd = Math.Min(_pos + stretch, roomEnd);
    }
}
