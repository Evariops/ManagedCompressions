using System;
using System.IO;
using ManagedCompressions.Xz.Internal;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// hc4's chains in four lanes (<c>LzWindow.Lanes</c>), taken from the start of an input or in its middle: the
/// positions they meet, and so the bytes, are liblzma's.
/// </summary>
public sealed class ChainLaneTests
{
    public static TheoryData<int, int, int, int, int, int> Cases => new()
    {
        // preset, dictionary log, depth, nice length, first write, length
        { 1, 20, 0, 0, 0, 2_500_000 },
        { 2, 21, 0, 0, 100_000, 1_000_000 },
        { 3, 22, 0, 0, 0, 1_500_000 },
        { 3, 22, 0, 0, 200_000, 1_500_000 },
        { 3, 12, 0, 0, 200_000, 700_000 },
        { 3, 16, 200, 64, 200_000, 700_000 },
        { 3, 17, 5, 32, 0, 700_000 },
        { 3, 20, 1, 273, 200_000, 700_000 },
        { 3, 20, 2, 5, 0, 700_000 },
        { 3, 20, 3, 8, 200_000, 700_000 },
        { 3, 20, 4, 273, 0, 700_000 },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void LongInputsWriteLiblzmasBytes(int preset, int dictionaryLog, int depth, int niceLength, int first, int length)
    {
        OptionsLzma native = Options(preset, dictionaryLog, depth, niceLength);
        LzmaEncoderOptions options = Lzma2EncoderTests.ToManaged(native);
        var random = new Random((preset * 1000) + dictionaryLog + depth);
        foreach (int symbols in (int[])[2, 5, 40, 256])
        {
            byte[] data = Chains(random, length, symbols);
            byte[] expected = RawEncode(data, native);
            Lzma2EncoderTests.AssertSame(expected, Encode(new Lzma2Encoder(), options, data, first), $"{symbols} symbols");
        }
    }

    /// <summary>
    /// Short inputs, in one lane, and long ones, in four, through the same encoder: the heads of the one and the
    /// table of the other hold positions of any input before.
    /// </summary>
    [Fact]
    public void AnEncoderAlternatesBetweenOneLaneAndFour()
    {
        OptionsLzma native = Options(3, 18, 0, 0);
        LzmaEncoderOptions options = Lzma2EncoderTests.ToManaged(native);
        var random = new Random(7);
        var encoder = new Lzma2Encoder();
        int[] lengths = [50_000, 400_000, 1000, 300_000, 262_143, 262_144, 100_000, 900_000, 500_000];
        for (int i = 0; i < lengths.Length; i++)
        {
            byte[] data = Chains(random, lengths[i], 6);
            byte[] expected = RawEncode(data, native);
            Lzma2EncoderTests.AssertSame(expected, Encode(encoder, options, data, i % 3 * 100_000), $"input {i}, {lengths[i]} bytes");
            if (i == 4)
            {
                encoder.Trim(1 << 20);
            }
        }
    }

    /// <summary>
    /// A larger hash table starts the positions over: the heads a smaller one's input left, further on, are not
    /// this input's.
    /// </summary>
    [Fact]
    public void ALargerDictionaryForgetsTheHeads()
    {
        var random = new Random(8);
        var encoder = new Lzma2Encoder();
        for (int log = 17; log <= 20; log++)
        {
            OptionsLzma native = Options(3, log, 0, 0);
            LzmaEncoderOptions options = Lzma2EncoderTests.ToManaged(native);
            foreach (int length in (int[])[600_000, 900_000])
            {
                byte[] data = Chains(random, length, 3);
                Lzma2EncoderTests.AssertSame(RawEncode(data, native), Encode(encoder, options, data, 0), $"dictionary of 2^{log}, {length} bytes");
            }
        }
    }

    internal static OptionsLzma Options(int preset, int dictionaryLog, int depth, int niceLength)
    {
        OptionsLzma native = Preset((uint)preset);
        native.DictSize = 1u << dictionaryLog;
        native.Depth = depth == 0 ? native.Depth : (uint)depth;
        native.NiceLen = niceLength == 0 ? native.NiceLen : (uint)niceLength;
        return native;
    }

    /// <summary>The input in two calls, the first of <paramref name="first"/> bytes; in one when it is 0.</summary>
    internal static byte[] Encode(Lzma2Encoder encoder, LzmaEncoderOptions options, byte[] data, int first)
    {
        Assert.True(encoder.Start(options, uint.MaxValue));
        byte[] output = new byte[data.Length + (data.Length / 8) + 4096];
        int inPos = 0;
        int outPos = 0;
        if (first != 0 && first < data.Length)
        {
            encoder.Code(data.AsSpan(0, first), ref inPos, output, ref outPos, LzWindow.ActionRun);
            Assert.Equal(first, inPos);
        }

        Assert.True(encoder.Code(data, ref inPos, output, ref outPos, LzWindow.ActionFinish));
        Assert.Equal(data.Length, inPos);
        return output.AsSpan(0, outPos).ToArray();
    }

    /// <summary>
    /// Symbols drawn from a few, in stretches copied from anywhere before: the fewer the symbols, the longer the
    /// chains, the matches of every length among them.
    /// </summary>
    internal static byte[] Chains(Random random, int length, int symbols)
    {
        byte[] data = new byte[length];
        for (int position = 0; position < length;)
        {
            int count = Math.Min(length - position, random.Next(1, 20));
            if (position > 1000 && random.Next(3) != 0)
            {
                int distance = random.Next(4) == 0 ? random.Next(1, 1000) : random.Next(1, position);
                for (int i = 0; i < count; i++)
                {
                    data[position + i] = data[position + i - distance];
                }
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    data[position + i] = (byte)random.Next(symbols);
                }
            }

            position += count;
        }

        return data;
    }
}
