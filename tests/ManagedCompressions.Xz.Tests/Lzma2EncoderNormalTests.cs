using System;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary>The normal mode's raw LZMA2 against liblzma's, byte for byte: every preset from 4, extreme ones, every match finder.</summary>
public sealed class Lzma2EncoderNormalTests
{
    public static TheoryData<int, bool, int, int, int, int, int, int, int> Cases => new()
    {
        // preset, extreme, shape, length, match finder (0 = the preset's), nice (0 = the preset's), depth (-1 = the preset's), dictionary log, lc/lp/pb (index)
        { 4, false, 2, 300_000, 0, 0, -1, 20, 0 },
        { 5, false, 3, 2_500_000, 0, 0, -1, 22, 1 },
        { 6, false, 1, 100_000, 0, 0, -1, 23, 2 },
        { 6, false, 6, 1_500_000, 0, 0, -1, 16, 0 },
        { 7, false, 5, 400_000, 0, 0, -1, 24, 3 },
        { 8, false, 7, 300_000, 0, 0, -1, 20, 0 },
        { 9, false, 0, 200_000, 0, 0, -1, 20, 4 },
        { 9, false, 4, 2_200_000, 0, 0, -1, 22, 0 },
        { 0, true, 2, 300_000, 0, 0, -1, 18, 0 },
        { 3, true, 8, 300_000, 0, 0, -1, 22, 2 },
        { 5, true, 5, 200_000, 0, 0, -1, 20, 1 },
        { 6, true, 2, 1_000_000, 0, 0, -1, 23, 0 },
        { 9, true, 3, 700_000, 0, 0, -1, 21, 3 },
        { 6, false, 2, 300_000, 0x12, 0, -1, 20, 0 },
        { 6, false, 3, 600_000, 0x13, 0, -1, 20, 2 },
        { 6, false, 5, 300_000, 0x03, 0, -1, 20, 0 },
        { 6, false, 2, 300_000, 0x04, 273, 100, 20, 4 },
        { 6, false, 7, 300_000, 0x14, 2, 1, 20, 0 },
        { 6, false, 6, 300_000, 0x14, 200, 0, 12, 0 },
        { 6, false, 1, 0, 0, 0, -1, 20, 0 },
        { 6, false, 1, 1, 0, 0, -1, 20, 0 },
    };

    private static readonly (int Lc, int Lp, int Pb)[] Bits = [(3, 0, 2), (0, 4, 0), (4, 0, 4), (1, 3, 1), (2, 2, 3)];

    [Theory]
    [MemberData(nameof(Cases))]
    public void NormalModeWritesLiblzmasBytes(int preset, bool extreme, int shape, int length, int matchFinder, int nice, int depth, int dictLog, int bits)
    {
        var random = new Random((preset * 100) + shape + length);
        byte[] data = Shapes.Make(random, length, shape);
        OptionsLzma native = Preset((uint)preset | (extreme ? PresetExtreme : 0));
        native.Mode = 2;
        native.DictSize = 1u << dictLog;
        (native.Lc, native.Lp, native.Pb) = ((uint)Bits[bits].Lc, (uint)Bits[bits].Lp, (uint)Bits[bits].Pb);
        if (matchFinder != 0)
        {
            native.MatchFinder = matchFinder;
        }

        if (nice != 0)
        {
            native.NiceLen = (uint)nice;
        }

        if (depth >= 0)
        {
            native.Depth = (uint)depth;
        }

        byte[] expected = RawEncode(data, native);
        foreach (uint window in (uint[])[(uint)length + 1, uint.MaxValue])
        {
            byte[] actual = Lzma2EncoderTests.Encode(data, Lzma2EncoderTests.ToManaged(native), window);
            Lzma2EncoderTests.AssertSame(expected, actual, $"window {window}");
        }
    }
}
