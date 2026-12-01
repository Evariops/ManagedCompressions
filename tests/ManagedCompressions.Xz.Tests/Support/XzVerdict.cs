namespace ManagedCompressions.Xz.Tests;

/// <summary>What the tests and the fuzzing compare of the decompressor's verdicts with liblzma's.</summary>
internal static class XzVerdict
{
    /// <summary>
    /// The kind of <c>lzma_ret</c> liblzma's <c>lzma_stream_decoder</c> gives where the decompressor
    /// gives <paramref name="error"/>, the source given whole with <c>LZMA_FINISH</c>: a source cut
    /// short is <see cref="NativeLzma.Ret.BufError"/> there, as a destination too small is.
    /// </summary>
    public static NativeLzma.Ret Kind(XzError error) => error switch
    {
        XzError.None => NativeLzma.Ret.StreamEnd,
        XzError.Truncated or XzError.DestinationTooSmall => NativeLzma.Ret.BufError,
        XzError.NotXz => NativeLzma.Ret.FormatError,
        XzError.DictionaryTooLarge => NativeLzma.Ret.MemlimitError,
        XzError.UnsupportedStreamFlags or XzError.UnsupportedBlockHeader or XzError.UnsupportedFilter
            or XzError.InvalidFilterProperties or XzError.InvalidFilterChain => NativeLzma.Ret.OptionsError,
        _ => NativeLzma.Ret.DataError,
    };

    /// <summary>
    /// Whether the decompressor's verdict is <c>lzma_stream_buffer_decode</c>'s, given the same source
    /// and room: a source cut short is <see cref="NativeLzma.Ret.DataError"/> there.
    /// </summary>
    public static bool SameAsBuffer(NativeLzma.Ret oracle, XzError error) => oracle switch
    {
        NativeLzma.Ret.Ok => error == XzError.None,
        NativeLzma.Ret.BufError => error == XzError.DestinationTooSmall,
        NativeLzma.Ret.DataError => error == XzError.Truncated || Kind(error) == NativeLzma.Ret.DataError,
        _ => Kind(error) == oracle,
    };

    /// <summary>
    /// What a <c>.lzma</c> decoder must say into <paramref name="room"/> bytes, from liblzma's
    /// <c>lzma_alone_decoder</c> given the whole file and room to spare: its verdict, data it left
    /// unread refused as the <c>xz</c> program refuses it, unless the content it gave does not fit;
    /// null when liblzma ran out of memory for the dictionary the header declares.
    /// </summary>
    public static XzError? Alone(NativeLzma.Ret ret, int leftover, byte[] content, int room)
    {
        XzError full;
        switch (ret)
        {
            case NativeLzma.Ret.StreamEnd:
                full = leftover > 0 ? XzError.TrailingData : XzError.None;
                break;
            case NativeLzma.Ret.BufError:
                full = XzError.Truncated;
                break;
            case NativeLzma.Ret.DataError:
                full = XzError.CorruptData;
                break;
            case NativeLzma.Ret.FormatError:
                return XzError.NotLzma;
            default:
                return null;
        }

        return room < content.Length ? XzError.DestinationTooSmall : full;
    }
}
