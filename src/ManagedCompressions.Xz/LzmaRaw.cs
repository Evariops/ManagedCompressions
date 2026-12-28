using System;
using System.Buffers;
using System.Buffers.Binary;
using ManagedCompressions.Internal;
using ManagedCompressions.Xz.Internal;

namespace ManagedCompressions.Xz;

/// <summary>The raw LZMA formats: the data alone, without a container, as archives hold it.</summary>
public enum LzmaRawFormat
{
    /// <summary>
    /// LZMA1: one LZMA stream, as in a <c>.lzma</c> file after its header, in 7z's LZMA coder and in
    /// ZIP's method 14. Its properties are 5 bytes: <c>(pb * 5 + lp) * 9 + lc</c>, then the dictionary
    /// size, 32 bits little-endian.
    /// </summary>
    Lzma1,

    /// <summary>
    /// LZMA2: chunks of LZMA data or stored bytes, then a zero, as in an <c>.xz</c> block and in 7z's
    /// LZMA2 coder. Its properties are 1 byte, the dictionary size: 0 to 40.
    /// </summary>
    Lzma2,
}

/// <summary>
/// Compresses into raw LZMA1 or LZMA2 as the content arrives and room comes for the output: the bytes
/// liblzma 5.8.5's <c>lzma_raw_encoder</c> writes for the same calls, for whoever writes the container,
/// 7z or ZIP, around them.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Properties"/> are the bytes a container stores for the decoder, as
/// <c>lzma_properties_encode</c> writes them. LZMA1 ends with the end of payload marker unless asked
/// not to (<c>LZMA_FILTER_LZMA1EXT</c> without <c>LZMA_LZMA1EXT_ALLOW_EOPM</c>), its reader then
/// knowing its size; LZMA2 ends with a zero.
/// </para>
/// <para>
/// A call that throws, out of memory, leaves the data cut short: the next calls throw
/// <see cref="InvalidOperationException"/> until <see cref="Reset"/>, rather than write some of the
/// content twice.
/// </para>
/// <para>An encoder keeps its buffers from one stream to the next: once warm, it allocates nothing. It is not thread-safe.</para>
/// </remarks>
public sealed class LzmaRawEncoder
{
    private readonly LzmaRawFormat _format;
    private readonly LzmaEncoderOptions _options;
    private readonly bool _endMarker;
    private readonly Lzma1Encoder? _lzma1;
    private readonly Lzma2Encoder? _lzma2;
    private readonly byte[] _properties;
    private bool _started;

    /// <summary>A call threw: what it had taken and written, its caller does not know.</summary>
    private bool _failed;

    /// <summary>The action in progress, other than <c>LZMA_RUN</c>: the calls must repeat it until it is done.</summary>
    private int _action = LzWindow.ActionRun;

    /// <summary>Creates an encoder of <paramref name="format"/> with <paramref name="options"/>, which are read once, here.</summary>
    /// <param name="format">LZMA1 or LZMA2.</param>
    /// <param name="options">The LZMA options: a preset's, <see cref="LzmaOptions.FromPreset"/>, or any.</param>
    /// <param name="endMarker">LZMA1: whether the end of payload marker ends the data. Ignored by LZMA2, which ends with a zero.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">The options set <c>lc + lp</c> over 4.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="format"/> is not a format.</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public LzmaRawEncoder(LzmaRawFormat format, LzmaOptions options, bool endMarker = true)
    {
        ArgumentNullException.ThrowIfNull(options);
        Platform.Require();
        _options = options.ToEncoderOptions();
        _format = format;
        _endMarker = endMarker;
        switch (format)
        {
            case LzmaRawFormat.Lzma1:
                _lzma1 = new Lzma1Encoder();
                _properties = new byte[5];
                _properties[0] = (byte)((((_options.Pb * 5) + _options.Lp) * 9) + _options.Lc);
                BinaryPrimitives.WriteUInt32LittleEndian(_properties.AsSpan(1), _options.DictSize);
                break;
            case LzmaRawFormat.Lzma2:
                _lzma2 = new Lzma2Encoder();
                _properties = [Lzma2Encoder.PropertiesByte(_options.DictSize)];
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Not a format.");
        }
    }

    /// <summary>The properties a decoder needs, as <c>lzma_properties_encode</c> writes them: 5 bytes for LZMA1, 1 for LZMA2.</summary>
    public ReadOnlySpan<byte> Properties => _properties;

    /// <summary>The memory the encoder holds on to, roughly.</summary>
    internal long RetainedBytes => _lzma1?.RetainedBytes ?? _lzma2!.RetainedBytes;

    /// <summary>Forgets the data in progress: the next call begins new data. The one way on for an encoder a call threw from.</summary>
    public void Reset()
    {
        _started = false;
        _failed = false;
        _action = LzWindow.ActionRun;
    }

    /// <summary>
    /// Compresses <paramref name="source"/> into <paramref name="destination"/>, as far as the
    /// destination allows: <c>lzma_code</c> with <c>LZMA_RUN</c>, or with <c>LZMA_FINISH</c> when
    /// <paramref name="isFinalBlock"/>.
    /// </summary>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> when the source is taken whole, and with
    /// <paramref name="isFinalBlock"/> the data written to its end: the next call begins new data.
    /// <see cref="OperationStatus.DestinationTooSmall"/> when the destination filled first: call again
    /// with the rest of the source.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// A flush is in progress, which must end first; or an earlier call threw, which left the data cut
    /// short: <see cref="Reset"/> begins new data.
    /// </exception>
    public OperationStatus Compress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten, bool isFinalBlock) =>
        Code(source, destination, out bytesConsumed, out bytesWritten, isFinalBlock ? LzWindow.ActionFinish : LzWindow.ActionRun);

    /// <summary>
    /// LZMA2: writes out what the encoder holds, ending a chunk, as <c>LZMA_SYNC_FLUSH</c> does.
    /// </summary>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> once all of it is written; <see cref="OperationStatus.DestinationTooSmall"/>
    /// when the destination filled first: flush again.
    /// </returns>
    /// <exception cref="NotSupportedException">The format is LZMA1, which has no flush.</exception>
    /// <exception cref="InvalidOperationException">
    /// Another action is in progress, which must end first; or an earlier call threw: <see cref="Reset"/>
    /// begins new data.
    /// </exception>
    public OperationStatus Flush(Span<byte> destination, out int bytesWritten) => _format == LzmaRawFormat.Lzma1
        ? throw new NotSupportedException("LZMA1 has no flush.")
        : Code([], destination, out _, out bytesWritten, LzWindow.ActionSyncFlush);

    private OperationStatus Code(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten, int action)
    {
        if (_failed)
        {
            throw new InvalidOperationException("A call threw while compressing: the data is cut short, and goes no further until a reset.");
        }

        if (_action != LzWindow.ActionRun && action != _action)
        {
            throw new InvalidOperationException("An action is in progress: repeat it until it is done.");
        }

        int inPos = 0;
        int outPos = 0;
        bool done;
        try
        {
            done = Run(source, ref inPos, destination, ref outPos, action);
        }
        catch
        {
            _failed = true;
            throw;
        }

        bytesConsumed = inPos;
        bytesWritten = outPos;
        if (action == LzWindow.ActionRun)
        {
            return inPos == source.Length ? OperationStatus.Done : OperationStatus.DestinationTooSmall;
        }

        if (!done)
        {
            _action = action;
            return OperationStatus.DestinationTooSmall;
        }

        _action = LzWindow.ActionRun;
        if (action == LzWindow.ActionFinish)
        {
            Reset();
        }

        return OperationStatus.Done;
    }

    /// <summary>The data, started if need be: true once an action other than <c>LZMA_RUN</c> is done.</summary>
    private bool Run(ReadOnlySpan<byte> source, ref int inPos, Span<byte> destination, ref int outPos, int action)
    {
        if (!_started)
        {
            bool valid = _lzma1?.Start(_options, uint.MaxValue, _endMarker) ?? _lzma2!.Start(_options, uint.MaxValue);
            if (!valid)
            {
                throw new ArgumentException("The LZMA options are invalid.");
            }

            _started = true;
        }

        return _lzma1?.Code(source, ref inPos, destination, ref outPos, action) ?? _lzma2!.Code(source, ref inPos, destination, ref outPos, action);
    }
}

/// <summary>
/// Decompresses raw LZMA1 or LZMA2 as it arrives and room comes for the content, with
/// <see cref="OperationStatus"/> calls shaped as System.IO.Compression's decoders: what liblzma
/// 5.8.5's <c>lzma_raw_decoder</c> accepts and refuses, for whoever reads the container around them.
/// </summary>
/// <remarks>
/// <para>
/// The decoder takes nothing past the data's end: <see cref="OperationStatus.Done"/> leaves what follows
/// it in the source, for the container. LZMA1 of an unknown size ends with the end of payload marker;
/// of a known size, at that size, the marker allowed after it (<c>LZMA_FILTER_LZMA1EXT</c> with
/// <c>LZMA_LZMA1EXT_ALLOW_EOPM</c>). LZMA2 ends with its zero.
/// </para>
/// <para>
/// Its memory is bounded by the dictionary the properties declare, at most
/// <see cref="XzDecompressionOptions.MaxDictionarySize"/>, beyond which every call is refused
/// (<see cref="XzError.DictionaryTooLarge"/>). A decoder serves one stream at a time, and is not
/// thread-safe. Once warm, it allocates nothing.
/// </para>
/// <para>
/// A call that throws, out of memory, loses the content it had decoded: the next calls throw
/// <see cref="InvalidOperationException"/> until <see cref="Reset"/>, rather than go on past it.
/// </para>
/// </remarks>
public sealed class LzmaRawDecoder
{
    private readonly LzmaDecoder? _lzma1;
    private readonly XzDecoder? _lzma2;

    /// <summary>Creates a decoder of <paramref name="format"/> data with these <paramref name="properties"/>.</summary>
    /// <param name="format">LZMA1 or LZMA2.</param>
    /// <param name="properties">The properties the container stores: 5 bytes for LZMA1, 1 for LZMA2 (<see cref="LzmaRawEncoder.Properties"/>).</param>
    /// <param name="uncompressedSize">LZMA1: the content's size when the container knows it; -1 when unknown. LZMA2: -1.</param>
    /// <param name="options">The largest dictionary allowed, <see cref="XzDecompressionOptions.MaxDictionarySize"/>; the rest is not read.</param>
    /// <exception cref="ArgumentException">The properties are not those of the format, or LZMA2 is given a size.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="format"/> is not a format, or <paramref name="uncompressedSize"/> is under -1.</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the process 32-bit: see the README.</exception>
    public LzmaRawDecoder(LzmaRawFormat format, ReadOnlySpan<byte> properties, long uncompressedSize = -1, XzDecompressionOptions? options = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(uncompressedSize, -1);
        switch (format)
        {
            case LzmaRawFormat.Lzma1:
                if (properties.Length != 5 || !LzmaAlone.TryReadProperties(properties[0], out _, out _, out _))
                {
                    throw new ArgumentException("LZMA1's properties are 5 bytes, lc + lp at most 4.", nameof(properties));
                }

                _lzma1 = new LzmaDecoder(
                    properties[0], BinaryPrimitives.ReadUInt32LittleEndian(properties[1..]), uncompressedSize < 0 ? LzmaAlone.UnknownSize : (ulong)uncompressedSize, options);
                break;
            case LzmaRawFormat.Lzma2:
                if (properties.Length != 1 || properties[0] > 40)
                {
                    throw new ArgumentException("LZMA2's properties are 1 byte, 0 to 40.", nameof(properties));
                }

                if (uncompressedSize != -1)
                {
                    throw new ArgumentException("LZMA2 knows its end: it takes no size.", nameof(uncompressedSize));
                }

                _lzma2 = new XzDecoder(XzFormat.Lzma2DictionarySize(properties[0]), options);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Not a format.");
        }
    }

    /// <summary>
    /// Why the decoder refused the data: <see cref="XzError.None"/> unless a call returned
    /// <see cref="OperationStatus.InvalidData"/>.
    /// </summary>
    public XzError LastError => _lzma1?.LastError ?? _lzma2!.LastError;

    /// <summary>The memory the decoder holds on to, roughly.</summary>
    internal long RetainedBytes => _lzma1?.RetainedBytes ?? _lzma2!.RetainedBytes;

    /// <summary>Decodes as much of <paramref name="source"/> as it can into <paramref name="destination"/>.</summary>
    /// <param name="source">The data's next bytes; those taken need not be passed again.</param>
    /// <param name="destination">Where the content goes, from its start.</param>
    /// <param name="bytesConsumed">The bytes of <paramref name="source"/> taken: none past the data's end.</param>
    /// <param name="bytesWritten">The bytes of content written to <paramref name="destination"/>.</param>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> when the data ends and all its content has been written; what
    /// follows it in the source is not taken. <see cref="OperationStatus.NeedMoreData"/> when the source
    /// has been taken whole inside the data. <see cref="OperationStatus.DestinationTooSmall"/> when the
    /// destination is full, with more content to come. <see cref="OperationStatus.InvalidData"/> when the
    /// data is corrupt (see <see cref="LastError"/>): from then on, until <see cref="Reset"/>, the
    /// decoder refuses every call.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// An earlier call threw, which lost the content it had decoded: <see cref="Reset"/> begins new data.
    /// </exception>
    public OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten) => _lzma1 is not null
        ? _lzma1.Decompress(source, destination, out bytesConsumed, out bytesWritten)
        : _lzma2!.Decompress(source, destination, out bytesConsumed, out bytesWritten);

    /// <summary>
    /// Forgets the data in progress and any refusal: the next call starts new data, with the same
    /// properties. The one way on for a decoder a call threw from.
    /// </summary>
    public void Reset()
    {
        _lzma1?.Reset();
        _lzma2?.Reset();
    }

    /// <summary>What the end of the input means where the decoder stands: <see cref="XzError.None"/> at the data's end.</summary>
    internal XzError EndOfInput() => _lzma1?.EndOfInput() ?? _lzma2!.EndOfInput();
}
