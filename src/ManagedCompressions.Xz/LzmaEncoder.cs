using System;
using System.Buffers;
using System.Buffers.Binary;
using ManagedCompressions.Internal;
using ManagedCompressions.Xz.Internal;

namespace ManagedCompressions.Xz;

/// <summary>
/// Compresses into <c>.lzma</c> files (LZMA_Alone, the format of LZMA Utils before <c>.xz</c>) as the
/// content arrives and room comes for the output: the bytes liblzma 5.8.5's <c>lzma_alone_encoder</c>
/// writes, whatever the pieces and the room.
/// </summary>
/// <remarks>
/// <para>
/// A file is a header of 13 bytes, the LZMA properties, the dictionary size and an unknown content
/// size, then one LZMA stream ended by its end of payload marker, as liblzma writes it. The format has
/// no check and no stored fallback: incompressible content grows by about 1 %. Prefer <c>.xz</c>
/// (<see cref="XzEncoder"/>) unless a reader wants <c>.lzma</c>.
/// </para>
/// <para>
/// A call that throws, out of memory, leaves the file cut short: the next calls throw
/// <see cref="InvalidOperationException"/> until <see cref="Reset"/>, rather than write some of the
/// content twice.
/// </para>
/// <para>
/// An encoder keeps its window, hash tables and buffers from one file to the next: once warm, it
/// allocates nothing. It is not thread-safe.
/// </para>
/// </remarks>
public sealed class LzmaEncoder : IPooledCodec
{
    private readonly Lzma1Encoder _lzma = new();
    private readonly LzmaEncoderOptions _options;
    private readonly byte[] _header = new byte[LzmaAlone.HeaderSize];
    private int _headerPos;
    private bool _started;

    /// <summary>A call threw: what it had taken and written, its caller does not know.</summary>
    private bool _failed;

    /// <summary>Creates an encoder at <paramref name="preset"/>, 0 to 9.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="preset"/> is not 0 to 9.</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public LzmaEncoder(int preset = 6)
        : this(LzmaOptions.FromPreset(preset))
    {
    }

    /// <summary>Creates an encoder with <paramref name="options"/>, which are read once, here.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">The options set <c>lc + lp</c> over 4.</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public LzmaEncoder(LzmaOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Platform.Require();
        _options = options.ToEncoderOptions();
        WriteHeader(_header, _options);
        Reset();
    }

    /// <summary>The encoder's settings: the key of the encoders kept for streams.</summary>
    internal LzmaEncoderOptions Options => _options;

    /// <summary>The memory the encoder holds on to, roughly.</summary>
    internal long RetainedBytes => _lzma.RetainedBytes;

    long IPooledCodec.RetainedBytes => RetainedBytes;

    void IPooledCodec.Trim(long limit) => _lzma.Trim(limit);

    /// <summary>Forgets the file in progress: the next call begins a new one. The one way on for an encoder a call threw from.</summary>
    public void Reset()
    {
        _headerPos = 0;
        _started = false;
        _failed = false;
    }

    /// <summary>
    /// Compresses <paramref name="source"/> into <paramref name="destination"/>, as far as the
    /// destination allows: <c>lzma_code</c> with <c>LZMA_RUN</c>, or with <c>LZMA_FINISH</c> when
    /// <paramref name="isFinalBlock"/>.
    /// </summary>
    /// <param name="source">The content's next bytes.</param>
    /// <param name="destination">Where the file's next bytes go.</param>
    /// <param name="bytesConsumed">The bytes of <paramref name="source"/> taken.</param>
    /// <param name="bytesWritten">The bytes written to <paramref name="destination"/>.</param>
    /// <param name="isFinalBlock">Whether the source ends the content: the file is then written to its end.</param>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> when the source is taken whole, and with
    /// <paramref name="isFinalBlock"/> the file written to its end: the next call begins another.
    /// <see cref="OperationStatus.DestinationTooSmall"/> when the destination filled first: call again
    /// with the rest of the source.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// An earlier call threw, which left the file cut short: <see cref="Reset"/> begins another.
    /// </exception>
    public OperationStatus Compress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten, bool isFinalBlock)
    {
        if (_failed)
        {
            throw new InvalidOperationException("A call threw while compressing: the file is cut short, and goes no further until a reset.");
        }

        int inPos = 0;
        int outPos = 0;
        bool done;
        try
        {
            done = Run(source, ref inPos, destination, ref outPos, isFinalBlock ? LzWindow.ActionFinish : LzWindow.ActionRun);
        }
        catch
        {
            _failed = true;
            throw;
        }

        bytesConsumed = inPos;
        bytesWritten = outPos;
        if (!isFinalBlock)
        {
            return inPos == source.Length ? OperationStatus.Done : OperationStatus.DestinationTooSmall;
        }

        if (!done)
        {
            return OperationStatus.DestinationTooSmall;
        }

        Reset();
        return OperationStatus.Done;
    }

    /// <summary>The header, then the data: true once the file is written to its end.</summary>
    private bool Run(ReadOnlySpan<byte> source, ref int inPos, Span<byte> destination, ref int outPos, int action)
    {
        if (_headerPos < LzmaAlone.HeaderSize)
        {
            int count = Math.Min(LzmaAlone.HeaderSize - _headerPos, destination.Length);
            _header.AsSpan(_headerPos, count).CopyTo(destination);
            _headerPos += count;
            outPos += count;
        }

        if (_headerPos < LzmaAlone.HeaderSize)
        {
            return false;
        }

        if (!_started)
        {
            if (!_lzma.Start(_options, uint.MaxValue, endMarker: true))
            {
                throw new ArgumentException("The LZMA options are invalid.");
            }

            _started = true;
        }

        return _lzma.Code(source, ref inPos, destination, ref outPos, action);
    }

    /// <summary>
    /// The header <c>lzma_alone_encoder</c> writes: the properties byte, the dictionary size rounded up
    /// to 2^n or 2^n + 2^(n-1), and a content size of all ones, unknown.
    /// </summary>
    private static void WriteHeader(Span<byte> header, in LzmaEncoderOptions options)
    {
        header[0] = (byte)((((options.Pb * 5) + options.Lp) * 9) + options.Lc);
        uint d = options.DictSize - 1;
        d |= d >> 2;
        d |= d >> 3;
        d |= d >> 4;
        d |= d >> 8;
        d |= d >> 16;
        if (d != uint.MaxValue)
        {
            d++;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(header[1..], d);
        header[5..LzmaAlone.HeaderSize].Fill(0xFF);
    }
}
