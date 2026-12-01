using System;

namespace ManagedCompressions.Xz.Internal;

/// <summary>
/// liblzma 5.8.4's LZMA1 encoder over its LZ window (<c>lzma_encoder.c</c>, <c>lz_encoder.c</c>): one
/// stream of LZMA symbols without chunks, ended, if asked, by the end of payload marker.
/// </summary>
/// <remarks>
/// liblzma encodes the symbols into its range encoder's queue and copies their bytes out as room comes;
/// this encoder writes them into a buffer of its own, handed out as room comes: the same bytes,
/// whatever the room.
/// </remarks>
internal sealed unsafe class Lzma1Encoder
{
    private const int BufferSize = 1 << 16;

    private readonly LzWindow _mf = new();
    private readonly LzmaSymbolEncoder _lzma = new();
    private readonly byte[] _buf = GC.AllocateUninitializedArray<byte>(BufferSize, pinned: true);

    private bool _endMarker;
    private int _bufPos;
    private int _bufLength;
    private bool _done;

    /// <summary>The memory the encoder holds: window, hashes, trees, its buffer.</summary>
    public long RetainedBytes => _mf.RetainedBytes + _buf.Length;

    /// <inheritdoc cref="LzWindow.Trim"/>
    public void Trim(long limit) => _mf.Trim(limit);

    /// <summary>
    /// Starts a stream with <paramref name="options"/>, as <c>lzma_lzma_encoder_init</c> and
    /// <c>lz_encoder_prepare</c> do; <paramref name="windowSize"/> holds the window to what an input of
    /// a known size needs. False when the options are invalid.
    /// </summary>
    public bool Start(in LzmaEncoderOptions options, uint windowSize, bool endMarker)
    {
        _lzma.Create(options);
        uint niceLen = Math.Max((uint)options.MatchFinder & 0x0F, options.NiceLen);
        if (!_mf.Prepare(
            LzmaSymbolEncoder.Opts, options.DictSize, LzmaSymbolEncoder.LoopInputMax, LzmaSymbolEncoder.MatchLenMax, niceLen, options.MatchFinder, options.Depth))
        {
            return false;
        }

        _mf.Init(windowSize);
        _endMarker = endMarker;
        _bufPos = 0;
        _bufLength = 0;
        _done = false;
        return true;
    }

    /// <summary>
    /// Encodes <paramref name="input"/> into <paramref name="output"/>, as <c>lz_encode</c> does with
    /// <paramref name="action"/> (<c>LZMA_RUN</c> or <c>LZMA_FINISH</c>): true once the stream is
    /// finished and written out.
    /// </summary>
    public bool Code(ReadOnlySpan<byte> input, ref int inPos, Span<byte> output, ref int outPos, int action)
    {
        while (true)
        {
            if (_bufPos < _bufLength)
            {
                int count = Math.Min(_bufLength - _bufPos, output.Length - outPos);
                _buf.AsSpan(_bufPos, count).CopyTo(output[outPos..]);
                _bufPos += count;
                outPos += count;
                if (_bufPos < _bufLength)
                {
                    return false;
                }
            }

            if (_done)
            {
                return true;
            }

            if (outPos == output.Length || (inPos == input.Length && action == LzWindow.ActionRun && _mf.ReadPos >= _mf.ReadLimit))
            {
                return false;
            }

            if (_mf.Action == LzWindow.ActionRun && _mf.ReadPos >= _mf.ReadLimit)
            {
                _mf.Fill(input, ref inPos, action);
            }

            _bufPos = 0;
            _bufLength = 0;
            fixed (byte* buf = _buf)
            {
                _done = _lzma.EncodeStream(_mf, buf, ref _bufLength, BufferSize, _endMarker);
            }

            if (!_done && _bufLength == 0 && inPos == input.Length && action == LzWindow.ActionRun)
            {
                return false;
            }
        }
    }
}
