namespace ManagedCompressions.Xz.Internal;

/// <summary>The <c>.lzma</c> header (<c>lzma-file-format.txt</c>): properties, dictionary size, content size.</summary>
internal static class LzmaAlone
{
    /// <summary>A header's size.</summary>
    public const int HeaderSize = 13;

    /// <summary>The content size that means unknown: all ones, the end of payload marker then ending the data.</summary>
    public const ulong UnknownSize = ulong.MaxValue;

    /// <summary>
    /// The properties byte, <c>(pb * 5 + lp) * 9 + lc</c>, as <c>lzma_lzma_lclppb_decode</c> reads it:
    /// false when it is over 224 or sets <c>lc + lp</c> over 4.
    /// </summary>
    public static bool TryReadProperties(byte properties, out int lc, out int lp, out int pb)
    {
        int value = properties;
        pb = value / (9 * 5);
        value -= pb * 9 * 5;
        lp = value / 9;
        lc = value - (lp * 9);
        return properties <= ((4 * 5) + 4) * 9 + 8 && lc + lp <= 4;
    }
}
