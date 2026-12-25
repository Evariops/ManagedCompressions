using System;
using System.Buffers;
using ManagedCompressions.Xz.Internal;
using Xunit;
using static ManagedCompressions.Xz.Tests.ChainLaneTests;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// bt4's trees searched ahead of the encoder, many positions at a time (<c>LzWindow.Trees</c>): the matches,
/// and so the bytes, are those liblzma finds a position at a time.
/// </summary>
public sealed class TreeAheadTests
{
    public static TheoryData<int, int, int, int, int, int> Cases => new()
    {
        // preset, dictionary log, depth, nice length, first write, length
        { 4, 22, 0, 0, 0, 900_000 },
        { 5, 21, 0, 0, 150_000, 700_000 },
        { 6, 23, 0, 0, 0, 1_500_000 },
        { 6, 17, 0, 0, 140_000, 700_000 },
        { 6, 16, 0, 0, 0, 400_000 },
        { 9, 20, 1, 273, 0, 500_000 },
        { 9, 20, 2, 4, 200_000, 500_000 },
        { 9, 17, 1000, 273, 0, 400_000 },
        { 9, 18, 7, 8, 0, 600_000 },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void LongInputsWriteLiblzmasBytes(int preset, int dictionaryLog, int depth, int niceLength, int first, int length)
    {
        OptionsLzma native = Options(preset, dictionaryLog, depth, niceLength);
        LzmaEncoderOptions options = Lzma2EncoderTests.ToManaged(native);
        var random = new Random((preset * 1000) + dictionaryLog + depth);
        foreach (int symbols in (int[])[2, 6, 256])
        {
            byte[] data = Chains(random, length, symbols);
            byte[] expected = RawEncode(data, native);
            Lzma2EncoderTests.AssertSame(expected, Encode(new Lzma2Encoder(), options, data, first), $"{symbols} symbols");
        }
    }

    /// <summary>The fast mode passes over most positions, a few at a time: over parts of batches, and over several.</summary>
    [Theory]
    [InlineData(32)]
    [InlineData(273)]
    public void TheFastModePassesOverPositions(int niceLength)
    {
        OptionsLzma native = Options(6, 18, 0, niceLength);
        native.Mode = 1;
        var random = new Random(niceLength);
        foreach (int symbols in (int[])[3, 100])
        {
            byte[] data = Chains(random, 800_000, symbols);
            byte[] expected = RawEncode(data, native);
            Lzma2EncoderTests.AssertSame(expected, Encode(new Lzma2Encoder(), Lzma2EncoderTests.ToManaged(native), data, 0), $"{symbols} symbols");
        }
    }

    /// <summary>
    /// Content repeated from about a dictionary back: the walks visit the nodes whose places the positions of
    /// their own batch take, a cycle later, and rewrite them.
    /// </summary>
    [Theory]
    [InlineData(17, 0)]
    [InlineData(17, 200)]
    [InlineData(18, 0)]
    public void WalksReachTheNodesTheirBatchReplaces(int dictionaryLog, int depth)
    {
        OptionsLzma native = Options(6, dictionaryLog, depth, 0);
        var random = new Random(dictionaryLog + depth);
        byte[] data = Chains(random, 4 << dictionaryLog, 40);
        int cycle = (1 << dictionaryLog) + 1;
        for (int position = cycle + 300; position < data.Length - 40;)
        {
            int count = random.Next(3, 40);
            data.AsSpan(position - cycle + random.Next(-10, 200), count).CopyTo(data.AsSpan(position));
            position += count + random.Next(20);
        }

        byte[] expected = RawEncode(data, native);
        Lzma2EncoderTests.AssertSame(expected, Encode(new Lzma2Encoder(), Lzma2EncoderTests.ToManaged(native), data, 0), "a dictionary back");
    }

    /// <summary>Runs, and patterns of a few bytes: a hash comes back within a batch, which ends before it, down to batches of one position.</summary>
    [Fact]
    public void ABatchEndsWhereAHashComesBack()
    {
        OptionsLzma native = Options(6, 19, 0, 0);
        var random = new Random(11);
        byte[] data = Chains(random, 900_000, 60);
        for (int position = 0; position < data.Length;)
        {
            int period = random.Next(4) == 0 ? 1 : random.Next(1, 120);
            int count = Math.Min(data.Length - position, random.Next(5) == 0 ? random.Next(3000) : random.Next(300));
            for (int i = period; i < count; i++)
            {
                data[position + i] = data[position + i - period];
            }

            position += count + random.Next(1500);
        }

        byte[] expected = RawEncode(data, native);
        Lzma2EncoderTests.AssertSame(expected, Encode(new Lzma2Encoder(), Lzma2EncoderTests.ToManaged(native), data, 0), "runs");
    }

    /// <summary>
    /// Input that comes in pieces, flushed or not: the positions too near its end to be searched wait for more,
    /// and those searched ahead stand whatever comes. LZMA1 has no flush.
    /// </summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public void PiecesWriteLiblzmasBytes(int format, bool flush)
    {
        var random = new Random(format + (flush ? 10 : 0));
        OptionsLzma native = Options(6, 18, 0, 0);
        var options = LzmaOptions.FromPreset(6);
        options.DictionarySize = (int)native.DictSize;
        byte[] data = Chains(random, 900_000, 30);
        var steps = new int[random.Next(200, 400)];
        for (int i = 0; i < steps.Length; i++)
        {
            steps[i] = i % 3 == 0 ? random.Next(1, 40) : random.Next(1, 4000);
        }

        byte[] expected = RawEncodeInSteps(data, native, format == 1, true, steps, flush ? NativeLzma.Action.SyncFlush : NativeLzma.Action.Run);
        var encoder = new LzmaRawEncoder((LzmaRawFormat)format, options, true);
        Lzma2EncoderTests.AssertSame(expected, LzmaRawTests.Encode(encoder, data, steps, flush ? 1 : 0, random), "pieces");
    }

    /// <summary>A stream left in its middle, positions searched and not taken, says nothing to the next one.</summary>
    [Fact]
    public void AStreamLeftInItsMiddleIsForgotten()
    {
        OptionsLzma native = Options(6, 18, 0, 0);
        LzmaEncoderOptions options = Lzma2EncoderTests.ToManaged(native);
        var random = new Random(12);
        var encoder = new Lzma2Encoder();
        byte[] output = new byte[2_000_000];
        for (int i = 0; i < 12; i++)
        {
            byte[] left = Chains(random, 300_000 + random.Next(100_000), 50);
            Assert.True(encoder.Start(options, uint.MaxValue));
            int inPos = 0;
            int outPos = 0;
            encoder.Code(left, ref inPos, output.AsSpan(0, random.Next(1000, 100_000)), ref outPos, LzWindow.ActionRun);

            byte[] data = Chains(random, i % 2 == 0 ? 200_000 : 20_000, 50);
            Lzma2EncoderTests.AssertSame(RawEncode(data, native), Encode(encoder, options, data, 0), $"input {i}");
        }
    }
}
