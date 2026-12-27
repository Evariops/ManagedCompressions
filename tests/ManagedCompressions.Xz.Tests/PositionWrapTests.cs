using System;
using System.Reflection;
using ManagedCompressions.Xz.Internal;
using Xunit;
using static ManagedCompressions.Xz.Tests.ChainLaneTests;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// The positions of the match finders are counted on 32 bits, and brought back as they reach the end of
/// them (<c>LzWindow.Normalize</c>, liblzma's <c>normalize</c>): once in 4 GiB of input. Here the count
/// starts near its end, so that a few hundred kilobytes get there, and past it; the bytes are those
/// liblzma writes, whose count starts where it always does.
/// </summary>
public sealed class PositionWrapTests
{
    private static readonly FieldInfo Window = typeof(Lzma2Encoder).GetField("_mf", BindingFlags.NonPublic | BindingFlags.Instance)!;

    public static TheoryData<int, LzmaMatchFinder, int> Cases => new()
    {
        // preset, match finder, dictionary log: past 131,072 positions the trees are searched ahead, and hc4 takes four lanes
        { 0, LzmaMatchFinder.Hc3, 16 },
        { 3, LzmaMatchFinder.Hc4, 16 },
        { 3, LzmaMatchFinder.Hc4, 18 },
        { 6, LzmaMatchFinder.Bt2, 16 },
        { 6, LzmaMatchFinder.Bt3, 18 },
        { 4, LzmaMatchFinder.Bt4, 18 },
        { 6, LzmaMatchFinder.Bt4, 16 },
        { 6, LzmaMatchFinder.Bt4, 18 },
        { 6, LzmaMatchFinder.Bt4, 20 },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void The_positions_wrap_around_and_the_bytes_stay_liblzmas(int preset, LzmaMatchFinder finder, int dictionaryLog)
    {
        OptionsLzma native = Options(preset, dictionaryLog, 0, 0);
        native.MatchFinder = (int)finder;
        LzmaEncoderOptions options = Lzma2EncoderTests.ToManaged(native);
        byte[] data = Chains(new Random((preset * 100) + dictionaryLog), 3_000_000, 60);
        byte[] expected = RawEncode(data, native);

        // Within the first dictionary's length, past it, where the window moves, and after it has moved.
        foreach (uint before in (uint[])[1000, 200_000, 300_000, 700_000, 1_200_000, 2_500_000])
        {
            Lzma2EncoderTests.AssertSame(expected, EncodeFrom(uint.MaxValue - before, options, data), $"the end of the count {before} bytes in");
        }
    }

    /// <summary>The input as one more part of a stream whose positions are at <paramref name="start"/>, with nothing before it in the tables.</summary>
    private static byte[] EncodeFrom(uint start, LzmaEncoderOptions options, byte[] data)
    {
        var encoder = new Lzma2Encoder();
        Assert.True(encoder.Start(options, uint.MaxValue));
        ((LzWindow)Window.GetValue(encoder)!).Offset = start;
        byte[] output = new byte[data.Length + (data.Length / 8) + 4096];
        int inPos = 0;
        int outPos = 0;

        // In pieces, whose ends the searches ahead wait at.
        for (int end = 250_000; end < data.Length; end += 250_000)
        {
            encoder.Code(data.AsSpan(0, end), ref inPos, output, ref outPos, LzWindow.ActionRun);
        }

        Assert.True(encoder.Code(data, ref inPos, output, ref outPos, LzWindow.ActionFinish));
        Assert.Equal(data.Length, inPos);
        return output.AsSpan(0, outPos).ToArray();
    }
}
