using System;
using ManagedCompressions.Internal;

namespace ManagedCompressions.Xz.Internal;

/// <summary>
/// liblzma 5.8.5's LZMA2 encoder over its LZ window (<c>lzma2_encoder.c</c>, <c>lz_encoder.c</c>):
/// chunks of LZMA data of at most 2 MiB of content and 64 KiB of compressed bytes, stored instead
/// when LZMA does not make them smaller, then the end marker.
/// </summary>
internal sealed unsafe class Lzma2Encoder
{
    private const int HeaderMax = 6;
    private const int StoredHeaderSize = 3;
    private const uint UncompressedMax = 1 << 21;

    private enum Seq
    {
        Init,
        LzmaEncode,
        LzmaCopy,
        UncompressedHeader,
        UncompressedCopy,
    }

    private readonly LzWindow _mf = new();
    private readonly LzmaSymbolEncoder _lzma = new();

    /// <summary>A chunk: its header, then its LZMA data, room past the chunk's maximum for the range encoder's last bytes.</summary>
    private readonly byte[] _buf = GC.AllocateUninitializedArray<byte>(HeaderMax + LzmaSymbolEncoder.ChunkMax + 64, pinned: true);

    private LzmaEncoderOptions _options;
    private Seq _seq;
    private bool _needProperties;
    private bool _needStateReset;
    private bool _needDictionaryReset;
    private uint _uncompressedSize;
    private int _compressedSize;
    private int _bufPos;

    /// <summary>The memory the encoder holds: window, hashes, trees.</summary>
    public long RetainedBytes => _mf.RetainedBytes;

    /// <inheritdoc cref="LzWindow.Trim"/>
    public void Trim(long limit) => _mf.Trim(limit);

    /// <summary>
    /// Starts a stream with <paramref name="options"/>, as <c>lzma2_encoder_init</c> and
    /// <c>lz_encoder_prepare</c> do; <paramref name="windowSize"/> holds the window to what an input of
    /// a known size needs. False when the options are invalid.
    /// </summary>
    public bool Start(in LzmaEncoderOptions options, uint windowSize)
    {
        _options = options;
        _seq = Seq.Init;
        _needProperties = true;
        _needStateReset = false;
        _needDictionaryReset = true;
        _lzma.Create(options);

        // set_lz_options, then LZMA2's minimum before the dictionary: a chunk and the read-ahead, which a
        // stored chunk copies from the window, moved or not in the middle of that copy.
        uint before = LzmaSymbolEncoder.Opts;
        if (before + options.DictSize < LzmaSymbolEncoder.ChunkMax + LzmaSymbolEncoder.LoopInputMax)
        {
            before = LzmaSymbolEncoder.ChunkMax + LzmaSymbolEncoder.LoopInputMax - options.DictSize;
        }

        uint niceLen = Math.Max((uint)options.MatchFinder & 0x0F, options.NiceLen);
        if (!_mf.Prepare(before, options.DictSize, LzmaSymbolEncoder.LoopInputMax, LzmaSymbolEncoder.MatchLenMax, niceLen, options.MatchFinder, options.Depth))
        {
            return false;
        }

        _mf.Init(windowSize);
        return true;
    }

    /// <summary>
    /// Encodes <paramref name="input"/> into <paramref name="output"/>, as <c>lz_encode</c> does with
    /// <paramref name="action"/>: true once an action other than <c>LZMA_RUN</c> is done, the data
    /// ended by <c>LZMA_FINISH</c>.
    /// </summary>
    public bool Code(ReadOnlySpan<byte> input, ref int inPos, Span<byte> output, ref int outPos, int action)
    {
        while (outPos < output.Length && (inPos < input.Length || action != LzWindow.ActionRun))
        {
            if (_mf.Action == LzWindow.ActionRun && _mf.ReadPos >= _mf.ReadLimit)
            {
                _mf.Fill(input, ref inPos, action);
            }

            if (Encode(output, ref outPos))
            {
                _mf.Action = LzWindow.ActionRun;
                return true;
            }
        }

        return false;
    }

    /// <summary><c>lzma2_encode</c>: true at the end of an action.</summary>
    private bool Encode(Span<byte> output, ref int outPos)
    {
        while (outPos < output.Length)
        {
            switch (_seq)
            {
                case Seq.Init:
                    if (_mf.Unencoded == 0)
                    {
                        if (_mf.Action == LzWindow.ActionFinish)
                        {
                            output[outPos++] = 0;
                        }

                        return _mf.Action != LzWindow.ActionRun;
                    }

                    if (_needStateReset)
                    {
                        _lzma.Reset(_options.Lc, _options.Lp, _options.Pb);
                    }

                    _uncompressedSize = 0;
                    _compressedSize = 0;
                    _seq = Seq.LzmaEncode;
                    goto case Seq.LzmaEncode;

                case Seq.LzmaEncode:
                {
                    uint left = UncompressedMax - _uncompressedSize;
                    uint limit = left < _mf.MatchLenMax ? 0 : _mf.ReadPos - _mf.ReadAhead + left - _mf.MatchLenMax;
                    uint readStart = _mf.ReadPos - _mf.ReadAhead;
                    bool done;
                    fixed (byte* buf = _buf)
                    {
                        done = _lzma.Encode(_mf, buf + HeaderMax, ref _compressedSize, limit);
                    }

                    _uncompressedSize += _mf.ReadPos - _mf.ReadAhead - readStart;
                    if (!done)
                    {
                        return false;
                    }

                    if (_compressedSize >= _uncompressedSize)
                    {
                        // Stored: the read-ahead bytes too, and the next LZMA chunk resets the state. The
                        // two can come to more than a stored chunk holds: what is over makes a second
                        // one, its size in _compressedSize until its turn.
                        _uncompressedSize += _mf.ReadAhead;
                        _mf.ReadAhead = 0;
                        _compressedSize = 0;
                        if (_uncompressedSize > LzmaSymbolEncoder.ChunkMax)
                        {
                            _compressedSize = (int)(_uncompressedSize - LzmaSymbolEncoder.ChunkMax);
                            _uncompressedSize = LzmaSymbolEncoder.ChunkMax;
                        }

                        HeaderUncompressed();
                        _needStateReset = true;
                        _seq = Seq.UncompressedHeader;
                        break;
                    }

                    HeaderLzma();
                    _seq = Seq.LzmaCopy;
                    goto case Seq.LzmaCopy;
                }

                case Seq.LzmaCopy:
                {
                    int count = Math.Min(_compressedSize - _bufPos, output.Length - outPos);
                    _buf.AsSpan(_bufPos, count).CopyTo(output[outPos..]);
                    _bufPos += count;
                    outPos += count;
                    if (_bufPos != _compressedSize)
                    {
                        return false;
                    }

                    _seq = Seq.Init;
                    break;
                }

                case Seq.UncompressedHeader:
                {
                    int count = Math.Min(StoredHeaderSize - _bufPos, output.Length - outPos);
                    _buf.AsSpan(_bufPos, count).CopyTo(output[outPos..]);
                    _bufPos += count;
                    outPos += count;
                    if (_bufPos != StoredHeaderSize)
                    {
                        return false;
                    }

                    _seq = Seq.UncompressedCopy;
                    goto default;
                }

                default:
                {
                    // Seq.UncompressedCopy. mf_read: the chunk's content, still in the window behind the read
                    // position, and behind the second chunk's when there is one.
                    int count = (int)Math.Min(_uncompressedSize, (uint)(output.Length - outPos));
                    _mf.Buffer.AsSpan((int)(_mf.ReadPos - (uint)_compressedSize - _uncompressedSize), count).CopyTo(output[outPos..]);
                    outPos += count;
                    _uncompressedSize -= (uint)count;
                    if (_uncompressedSize != 0)
                    {
                        return false;
                    }

                    if (_compressedSize != 0)
                    {
                        _uncompressedSize = (uint)_compressedSize;
                        _compressedSize = 0;
                        HeaderUncompressed();
                        _seq = Seq.UncompressedHeader;
                        break;
                    }

                    _seq = Seq.Init;
                    break;
                }
            }
        }

        return false;
    }

    /// <summary>An LZMA chunk's header, before its data in the buffer: <c>lzma2_header_lzma</c>.</summary>
    private void HeaderLzma()
    {
        int pos;
        if (_needProperties)
        {
            pos = 0;
            _buf[pos] = (byte)(_needDictionaryReset ? 0x80 + (3 << 5) : 0x80 + (2 << 5));
        }
        else
        {
            pos = 1;
            _buf[pos] = (byte)(_needStateReset ? 0x80 + (1 << 5) : 0x80);
        }

        _bufPos = pos;
        uint size = _uncompressedSize - 1;
        _buf[pos++] += (byte)(size >> 16);
        _buf[pos++] = (byte)(size >> 8);
        _buf[pos++] = (byte)size;
        size = (uint)_compressedSize - 1;
        _buf[pos++] = (byte)(size >> 8);
        _buf[pos++] = (byte)size;
        if (_needProperties)
        {
            _buf[pos] = (byte)((((_options.Pb * 5) + _options.Lp) * 9) + _options.Lc);
        }

        _needProperties = false;
        _needStateReset = false;
        _needDictionaryReset = false;
        _compressedSize += HeaderMax;
    }

    /// <summary>A stored chunk's header: <c>lzma2_header_uncompressed</c>.</summary>
    private void HeaderUncompressed()
    {
        _buf[0] = (byte)(_needDictionaryReset ? 1 : 2);
        _needDictionaryReset = false;
        _buf[1] = (byte)((_uncompressedSize - 1) >> 8);
        _buf[2] = (byte)(_uncompressedSize - 1);
        _bufPos = 0;
    }

    /// <summary>LZMA2's properties byte for a dictionary size: <c>lzma_lzma2_props_encode</c>.</summary>
    public static byte PropertiesByte(uint dictSize)
    {
        uint d = Math.Max(dictSize, 4096u) - 1;
        d |= d >> 2;
        d |= d >> 3;
        d |= d >> 4;
        d |= d >> 8;
        d |= d >> 16;
        return d == uint.MaxValue ? (byte)40 : (byte)(LzmaSymbolEncoder.GetDistSlot(d + 1) - 24);
    }
}
