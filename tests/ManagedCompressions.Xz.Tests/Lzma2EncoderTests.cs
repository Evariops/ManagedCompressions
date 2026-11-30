using System;
using ManagedCompressions.Xz.Internal;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary>Raw LZMA2 from the internal encoder against liblzma's <c>lzma_raw_buffer_encode</c>, byte for byte.</summary>
public sealed class Lzma2EncoderTests
{
    /// <summary>The fast presets, with literal and position bits, dictionaries, depths and nice lengths off theirs.</summary>
    public static TheoryData<int, int, int, int, int, int, int> FastCases => new()
    {
        // preset, shape, length, lc, lp, pb, dictionary log
        { 0, 2, 100_000, 3, 0, 2, 18 },
        { 0, 6, 1_500_000, 0, 4, 0, 16 },
        { 1, 1, 5_000, 4, 0, 4, 20 },
        { 1, 3, 3_000_000, 1, 3, 1, 22 },
        { 2, 5, 300_000, 2, 2, 3, 12 },
        { 2, 0, 200_000, 3, 0, 2, 21 },
        { 3, 4, 2_500_000, 0, 0, 0, 22 },
        { 3, 7, 400_000, 3, 1, 2, 17 },
        { 3, 8, 1, 3, 0, 2, 22 },
        { 1, 2, 0, 3, 0, 2, 20 },
    };

    [Theory]
    [MemberData(nameof(FastCases))]
    public void FastPresetsWriteLiblzmasBytes(int preset, int shape, int length, int lc, int lp, int pb, int dictLog)
    {
        var random = new Random((preset * 100) + shape);
        byte[] data = Shapes.Make(random, length, shape);
        OptionsLzma native = Preset((uint)preset);
        native.DictSize = 1u << dictLog;
        native.Lc = (uint)lc;
        native.Lp = (uint)lp;
        native.Pb = (uint)pb;
        byte[] expected = RawEncode(data, native);

        foreach (uint window in (uint[])[(uint)length + 1, uint.MaxValue])
        {
            byte[] actual = Encode(data, ToManaged(native), window);
            AssertSame(expected, actual, $"window {window}");
        }
    }

    internal static LzmaEncoderOptions ToManaged(OptionsLzma native) => new()
    {
        DictSize = native.DictSize,
        Lc = (int)native.Lc,
        Lp = (int)native.Lp,
        Pb = (int)native.Pb,
        Mode = (Xz.LzmaMode)native.Mode,
        NiceLen = native.NiceLen,
        MatchFinder = (Xz.LzmaMatchFinder)native.MatchFinder,
        Depth = native.Depth,
    };

    internal static byte[] Encode(byte[] data, LzmaEncoderOptions options, uint window)
    {
        var encoder = new Lzma2Encoder();
        Assert.True(encoder.Start(options, window));
        byte[] output = new byte[data.Length + (data.Length / 8) + 4096];
        int inPos = 0;
        int outPos = 0;
        Assert.True(encoder.Code(data, ref inPos, output, ref outPos, LzWindow.ActionFinish));
        Assert.Equal(data.Length, inPos);
        return output.AsSpan(0, outPos).ToArray();
    }

    internal static void AssertSame(byte[] expected, byte[] actual, string because)
    {
        int length = Math.Min(expected.Length, actual.Length);
        int first = expected.AsSpan(0, length).CommonPrefixLength(actual.AsSpan(0, length));
        Assert.True(first == length && expected.Length == actual.Length,
            $"{because}: {actual.Length} bytes, liblzma's {expected.Length}; first difference at {first}");
    }
}
