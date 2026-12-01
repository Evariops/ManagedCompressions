using System;
using ManagedCompressions.Xz.Internal;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// Raw LZMA2, as liblzma's <c>lzma_raw_buffer_encode</c> writes it, against the internal decoder: the
/// same content, and the verdicts of <c>lzma_raw_decoder</c> on data cut short or corrupted.
/// </summary>
public sealed class Lzma2DecoderTests
{
    /// <summary>
    /// Every preset, with extreme for some, every shape, lengths from empty to past a chunk's 2 MiB,
    /// and literal and position bits away from the presets': a case per row, each pair of them met somewhere.
    /// </summary>
    public static TheoryData<int, bool, int, int, int, int, int> Cases => new()
    {
        { 0, false, 0, 150_000, 3, 0, 2 },
        { 0, false, 4, 2_300_000, 0, 0, 0 },
        { 0, true, 7, 2_300_000, 2, 2, 3 },
        { 1, false, 1, 5_000, 4, 0, 4 },
        { 1, false, 2, 150_000, 1, 3, 1 },
        { 1, true, 5, 150_000, 0, 0, 0 },
        { 2, false, 3, 2_300_000, 2, 2, 3 },
        { 2, false, 5, 0, 3, 0, 2 },
        { 3, false, 6, 2_300_000, 0, 4, 2 },
        { 3, true, 7, 150_000, 3, 0, 2 },
        { 4, false, 0, 2_300_000, 1, 3, 1 },
        { 4, false, 7, 5_000, 0, 0, 0 },
        { 5, false, 1, 150_000, 2, 2, 3 },
        { 5, true, 4, 150_000, 4, 0, 4 },
        { 6, false, 2, 2_300_000, 3, 0, 2 },
        { 6, false, 3, 1, 0, 4, 2 },
        { 6, false, 6, 150_000, 0, 0, 0 },
        { 7, false, 5, 2_300_000, 1, 3, 1 },
        { 7, false, 7, 150_000, 4, 0, 4 },
        { 8, false, 0, 5_000, 2, 2, 3 },
        { 8, false, 3, 150_000, 0, 4, 2 },
        { 9, false, 4, 150_000, 3, 0, 2 },
        { 9, false, 6, 2_300_000, 2, 2, 3 },
        { 9, true, 1, 5_000, 1, 3, 1 },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void DecodesTheOraclesLzma2(int preset, bool extreme, int shape, int length, int lc, int lp, int pb)
    {
        var random = new Random((preset * 1000) + (shape * 10) + lc);
        byte[] data = Shapes.Make(random, length, shape);
        OptionsLzma options = Options(preset, extreme, lc, lp, pb);
        byte[] raw = RawEncode(data, options);
        nint dictionary = Lzma2Decoder.RoundDictionarySize(options.DictSize);
        var decoder = new Lzma2Decoder();

        // Into room to spare, then into exactly the content's size.
        foreach (int capacity in (int[])[length + 100, length])
        {
            byte[] output = new byte[capacity];
            int position = 0;
            Assert.Equal(Lzma2Status.End, decoder.Decode(raw, out int consumed, output, ref position, dictionary));
            Assert.Equal(raw.Length, consumed);
            Assert.Equal(length, position);
            Assert.True(data.AsSpan().SequenceEqual(output.AsSpan(0, length)), "the content differs");
        }

        // A byte short, it does not fit, as liblzma finds.
        if (length > 0)
        {
            byte[] output = new byte[length - 1];
            int position = 0;
            Assert.Equal(Lzma2Status.OutputFull, decoder.Decode(raw, out _, output, ref position, dictionary));
            Assert.Equal(Ret.BufError, RawDecode(raw, options.DictSize, output, out _, out _));
        }

        // Cut short anywhere, it is truncated, as liblzma finds with all of it given and LZMA_FINISH.
        for (int cut = 0; cut < raw.Length; cut += 1 + (raw.Length / 24))
        {
            AssertAsOracle(raw.AsSpan(0, cut).ToArray(), options.DictSize, $"cut at {cut}");
        }

        AssertAsOracle(raw.AsSpan(0, raw.Length - 1).ToArray(), options.DictSize, "without its end marker");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void CorruptedAsLiblzma(int seed)
    {
        var random = new Random(seed * 7919);
        for (int trial = 0; trial < 150; trial++)
        {
            int length = random.Next(3) == 0 ? random.Next(300) : random.Next(400_000);
            byte[] data = Shapes.Make(random, length, random.Next(Shapes.Count));
            int lc = random.Next(5);
            OptionsLzma options = Options(random.Next(7), random.Next(4) == 0, lc, random.Next(5 - lc), random.Next(5));
            byte[] raw = RawEncode(data, options);
            for (int m = 0; m < 6; m++)
            {
                byte[] mutated = (byte[])raw.Clone();
                for (int e = random.Next(1, 4); e > 0; e--)
                {
                    int at = random.Next(3) == 0 ? random.Next(Math.Min(mutated.Length, 12)) : random.Next(mutated.Length);
                    mutated[at] ^= (byte)(1 << random.Next(8));
                }

                AssertAsOracle(mutated, options.DictSize, $"seed {seed}, trial {trial}, mutation {m}");
            }
        }
    }

    /// <summary>
    /// Into a destination of any size, the verdict of <c>lzma_raw_buffer_decode</c> given as much:
    /// liblzma decodes the symbol after a full output, checks included, before it gives up for room.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ShortDestinationsAsLiblzma(int seed)
    {
        var random = new Random(seed * 31337);
        var decoder = new Lzma2Decoder();
        for (int trial = 0; trial < 200; trial++)
        {
            int length = random.Next(3) == 0 ? random.Next(300) : random.Next(200_000);
            byte[] data = Shapes.Make(random, length, random.Next(Shapes.Count));
            OptionsLzma options = Options(random.Next(4), false, 3, 0, 2);
            byte[] raw = RawEncode(data, options);
            for (int m = 0; m < 8; m++)
            {
                byte[] input = (byte[])raw.Clone();
                if (m % 2 == 1)
                {
                    input[random.Next(input.Length)] ^= (byte)(1 << random.Next(8));
                }

                if (m >= 4)
                {
                    input = input.AsSpan(0, random.Next(input.Length + 1)).ToArray();
                }

                byte[] output = new byte[random.Next(length + 2)];
                Ret oracle = RawDecode(input, options.DictSize, output, out _, out _);
                int position = 0;
                Lzma2Status status = decoder.Decode(input, out _, output, ref position, Lzma2Decoder.RoundDictionarySize(options.DictSize));
                bool same = oracle switch
                {
                    Ret.Ok => status == Lzma2Status.End,
                    Ret.BufError => status == Lzma2Status.OutputFull,
                    Ret.DataError => status is Lzma2Status.Truncated or Lzma2Status.Corrupt,
                    _ => false,
                };
                Assert.True(same, $"trial {trial}, case {m}, {output.Length} bytes of room for {length}: liblzma says {oracle}, the decoder {status}");
            }
        }
    }

    /// <summary>
    /// Read with a dictionary smaller than the encoder's, a distance past it is refused, as liblzma
    /// refuses it: liblzma rounds the size up to a multiple of 16, and to 4 KiB at least.
    /// </summary>
    [Theory]
    [InlineData(1u)]
    [InlineData(4096u)]
    [InlineData(5000u)]
    [InlineData(65_536u)]
    [InlineData(300_001u)]
    [InlineData(1u << 20)]
    public void ADistancePastTheDictionaryIsRefused(uint dictionarySize)
    {
        var random = new Random(3);
        byte[] data = Shapes.Make(random, 700_000, 3);
        OptionsLzma options = Options(6, false, 3, 0, 2);
        options.DictSize = 1 << 20;
        byte[] raw = RawEncode(data, options);
        AssertAsOracle(raw, dictionarySize, $"a dictionary of {dictionarySize}");
    }

    /// <summary>The control bytes' rules, chunk by chunk.</summary>
    [Theory]
    [InlineData("00")]
    [InlineData("")]
    [InlineData("01 00 00 61 00")]
    [InlineData("02 00 00 61 00")]
    [InlineData("01 00 00 61 02 00 01 62 63 00")]
    [InlineData("01 00 00 61 01 00 01 62 63 00")]
    [InlineData("01 00 00 61 80 00 00 00 05 00 00 00 00 00 00")]
    [InlineData("01 00 00 61 03")]
    [InlineData("01 00 00 61 7F")]
    [InlineData("01 00 02 61 62")]
    [InlineData("01 00 02")]
    [InlineData("03 00 00 61 00")]
    [InlineData("80 00 00 00 05 00 00 00 00 00 00")]
    [InlineData("E0 00 00 00 05 E1 00 00 00 00 00 00")]
    [InlineData("E0 00 00 00 05 5D 00 00 00 00 00 00")]
    [InlineData("E0 00 00 00 05 5D 01 00 00 00 00 00")]
    [InlineData("E0 00 00 00 04 5D 00 00 00 00 00 00")]
    [InlineData("E0 00 00 00 06 5D 00 00 00 00 00 00")]
    [InlineData("E0 00 00 00 05 5D 00 00 00 00")]
    [InlineData("E0 00 00 00 05 2D")]
    [InlineData("E0 00 00 00 05 E0")]
    public void ControlBytesAsLiblzma(string hex) => AssertAsOracle(Convert.FromHexString(hex.Replace(" ", "")), 1 << 16, hex);

    /// <summary>The internal decoder's verdict on raw LZMA2 is <c>lzma_raw_decoder</c>'s, given all of it with <c>LZMA_FINISH</c>.</summary>
    internal static void AssertAsOracle(byte[] raw, uint dictionarySize, string because)
    {
        Ret oracle = RawStreamDecode(raw, dictionarySize, out byte[] content);
        byte[] output = new byte[content.Length + 64];
        var decoder = new Lzma2Decoder();
        int position = 0;
        Lzma2Status status = decoder.Decode(raw, out int consumed, output, ref position, Lzma2Decoder.RoundDictionarySize(dictionarySize));
        Lzma2Status expected = oracle switch
        {
            Ret.StreamEnd => Lzma2Status.End,
            Ret.DataError => Lzma2Status.Corrupt,
            Ret.BufError => Lzma2Status.Truncated,
            _ => throw new InvalidOperationException($"{because}: liblzma says {oracle}"),
        };
        Assert.True(expected == status, $"{because}: liblzma says {oracle}, the decoder {status}");
        if (status == Lzma2Status.End)
        {
            Assert.Equal(content.Length, position);
            Assert.True(content.AsSpan().SequenceEqual(output.AsSpan(0, position)), $"{because}: the content differs");
            Assert.True(consumed <= raw.Length);
        }
    }

    private static OptionsLzma Options(int preset, bool extreme, int lc, int lp, int pb)
    {
        OptionsLzma options = Preset((uint)preset | (extreme ? PresetExtreme : 0));

        // The encoder's memory grows with its dictionary, and these contents need no more than 8 MiB.
        options.DictSize = Math.Min(options.DictSize, 8u << 20);
        options.Lc = (uint)lc;
        options.Lp = (uint)lp;
        options.Pb = (uint)pb;
        return options;
    }
}
