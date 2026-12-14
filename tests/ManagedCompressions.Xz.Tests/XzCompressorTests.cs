using System;
using System.Buffers;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary><see cref="XzCompressor"/> against liblzma's <c>lzma_stream_buffer_encode</c>, byte for byte.</summary>
public sealed class XzCompressorTests
{
    /// <summary>Every preset, extreme or not, every check, contents from empty to past a chunk.</summary>
    public static TheoryData<int, bool, int, int, int> Cases()
    {
        var rows = new TheoryData<int, bool, int, int, int>();
        int[] lengths = [0, 1, 70_000, 1_200_000];
        for (int preset = 0; preset <= 9; preset++)
        {
            for (int e = 0; e < 2; e++)
            {
                int turn = (preset * 2) + e;
                rows.Add(preset, e == 1, turn % 4, lengths[turn % lengths.Length], turn % Shapes.Count);
            }
        }

        return rows;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void WritesLiblzmasFiles(int preset, bool extreme, int checkIndex, int length, int shape)
    {
        var random = new Random((preset * 10) + checkIndex + length);
        byte[] data = Shapes.Make(random, length, shape);
        Check check = XzSamples.Checks[checkIndex];
        OptionsLzma native = Preset((uint)preset | (extreme ? PresetExtreme : 0));
        byte[] expected = StreamEncode(data, native, check);

        var compressor = new XzCompressor(new XzCompressionOptions { Preset = preset, Extreme = extreme, Check = (XzCheck)check });
        byte[] output = new byte[XzCompressor.GetMaxCompressedLength(data.Length)];
        for (int round = 0; round < 2; round++)
        {
            Assert.Equal(OperationStatus.Done, compressor.Compress(data, output, out int consumed, out int written));
            Assert.Equal(data.Length, consumed);
            Lzma2EncoderTests.AssertSame(expected, output.AsSpan(0, written).ToArray(), $"round {round}");
        }

        // Exactly its size, then a byte short.
        Assert.Equal(OperationStatus.Done, compressor.Compress(data, output.AsSpan(0, expected.Length), out _, out _));
        Assert.Equal(OperationStatus.DestinationTooSmall, compressor.Compress(data, output.AsSpan(0, expected.Length - 1), out int c, out int w));
        Assert.Equal((0, 0), (c, w));
    }

    /// <summary>
    /// Contents around the room the window keeps after the read position (4,370 bytes): held to the
    /// input, the window must keep that room too, or it would move before anything is read.
    /// </summary>
    [Theory]
    [InlineData(4_368)]
    [InlineData(4_369)]
    [InlineData(4_370)]
    [InlineData(4_371)]
    [InlineData(8_740)]
    public void ContentsAsLongAsTheWindowsMargin(int length)
    {
        byte[] data = Shapes.Make(new Random(length), length, 2);
        foreach (int preset in (int[])[1, 5])
        {
            byte[] expected = StreamEncode(data, Preset((uint)preset), Check.Crc64);
            var compressor = new XzCompressor(preset);
            byte[] output = new byte[XzCompressor.GetMaxCompressedLength(length)];
            Assert.Equal(OperationStatus.Done, compressor.Compress(data, output, out _, out int written));
            Lzma2EncoderTests.AssertSame(expected, output.AsSpan(0, written).ToArray(), $"preset {preset}");
        }
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(65_535L)]
    [InlineData(65_536L)]
    [InlineData(65_537L)]
    [InlineData(1_000_000_000L)]
    public void TheBoundIsLiblzmas(long length) => Assert.Equal(StreamBufferBound(length), XzCompressor.GetMaxCompressedLength(length));

    /// <summary>
    /// At the top of the range, the bound is liblzma's where liblzma has one, and refused where liblzma's
    /// is 0, rather than wrap around to a length shorter than the content or negative.
    /// </summary>
    [Fact]
    public void TheBoundAtTheTopOfTheRangeIsLiblzmasOrARefusal()
    {
        // The last length liblzma bounds.
        long low = int.MaxValue;
        long high = long.MaxValue;
        while (low < high)
        {
            long middle = low + ((high - low + 1) / 2);
            if (StreamBufferBound(middle) != 0)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        foreach (long length in (long[])[low - 1_000_000, low - 1, low])
        {
            long bound = XzCompressor.GetMaxCompressedLength(length);
            Assert.Equal(StreamBufferBound(length), bound);
            Assert.True(bound > length, $"{bound} for {length}");
        }

        foreach (long length in (long[])[low + 1, low + 1_000_000, long.MaxValue])
        {
            Assert.Equal(0, StreamBufferBound(length));
            Assert.Throws<ArgumentOutOfRangeException>(() => XzCompressor.GetMaxCompressedLength(length));
        }
    }

    /// <summary>In blocks, a bound past <see cref="long.MaxValue"/> is refused; a block size past the content changes nothing.</summary>
    [Fact]
    public void TheBoundInBlocksIsRefusedPastTheLargestLength()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => XzCompressor.GetMaxCompressedLength(1L << 62, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => XzCompressor.GetMaxCompressedLength(long.MaxValue, 1 << 20));
        Assert.Equal(XzCompressor.GetMaxCompressedLength(100, 1 << 20), XzCompressor.GetMaxCompressedLength(100, long.MaxValue));
        long half = XzCompressor.GetMaxCompressedLength(long.MaxValue / 2, 1 << 20);
        Assert.True(half > long.MaxValue / 2, $"{half}");
    }

    [Fact]
    public void LzmaOptionsOffThePresetsWriteLiblzmasBytes()
    {
        var random = new Random(21);
        byte[] data = Shapes.Make(random, 500_000, 7);
        OptionsLzma native = Preset(6);
        native.DictSize = 1 << 18;
        native.Lc = 1;
        native.Lp = 2;
        native.Pb = 0;
        native.NiceLen = 100;
        native.MatchFinder = 0x13;
        native.Depth = 30;
        byte[] expected = StreamEncode(data, native, Check.Crc32);
        var options = LzmaOptions.FromPreset(6);
        options.DictionarySize = 1 << 18;
        options.LiteralContextBits = 1;
        options.LiteralPositionBits = 2;
        options.PositionBits = 0;
        options.NiceLength = 100;
        options.MatchFinder = LzmaMatchFinder.Bt3;
        options.Depth = 30;
        var compressor = new XzCompressor(new XzCompressionOptions { Lzma2 = options, Check = XzCheck.Crc32 });
        byte[] output = new byte[XzCompressor.GetMaxCompressedLength(data.Length)];
        Assert.Equal(OperationStatus.Done, compressor.Compress(data, output, out _, out int written));
        Lzma2EncoderTests.AssertSame(expected, output.AsSpan(0, written).ToArray(), "options");
        Assert.Throws<ArgumentException>(() => new XzCompressor(new XzCompressionOptions { Lzma2 = new LzmaOptions { LiteralContextBits = 4, LiteralPositionBits = 1 } }));
    }

    /// <summary>
    /// Small contents one after the other from one compressor, which starts each past the positions the
    /// last one left in its hash tables rather than clear them, until it clears them, past half their range:
    /// liblzma's bytes every time.
    /// </summary>
    [Fact]
    public void ManySmallContentsWriteLiblzmasFiles()
    {
        var random = new Random(29);
        var compressor = new XzCompressor(6);
        byte[] output = new byte[XzCompressor.GetMaxCompressedLength(5_000)];
        for (int round = 0; round < 300; round++)
        {
            byte[] data = Shapes.Make(random, random.Next(5_000), random.Next(Shapes.Count));
            Assert.Equal(OperationStatus.Done, compressor.Compress(data, output, out _, out int written));
            if (round % 23 == 0 || round > 250)
            {
                Lzma2EncoderTests.AssertSame(StreamEncode(data, Preset(6), Check.Crc64), output.AsSpan(0, written).ToArray(), $"round {round}");
            }
        }
    }

    /// <summary>
    /// The window and the trees grow with the content, not to the dictionary's size at once: a small content
    /// at preset 1 holds the hash tables (2.4 MB) and little more, where the whole window and trees take
    /// 6 MB more (at preset 6, 16 MiB and 76 MiB). Small, large, small again, from one compressor and one
    /// stream encoder: liblzma's bytes.
    /// </summary>
    [Fact]
    public void MemoryFollowsTheContent()
    {
        var random = new Random(31);
        var compressor = new XzCompressor(1);
        var encoder = new XzEncoder(1);
        byte[] small = Shapes.Make(random, 3_000, 2);
        byte[] large = Shapes.Make(random, 1_500_000, 3);
        byte[] output = new byte[XzCompressor.GetMaxCompressedLength(large.Length)];
        byte[] streamed = new byte[output.Length];
        long smallRetained = 0;
        foreach (byte[] data in (byte[][])[small, large, small])
        {
            Assert.Equal(OperationStatus.Done, compressor.Compress(data, output, out _, out int written));
            Lzma2EncoderTests.AssertSame(StreamEncode(data, Preset(1), Check.Crc64), output.AsSpan(0, written).ToArray(), $"{data.Length} bytes");
            Assert.Equal(OperationStatus.Done, encoder.Compress(data, streamed, out _, out int streamWritten, isFinalBlock: true));
            Lzma2EncoderTests.AssertSame(StreamEncodeInSteps(data, Preset(1), Check.Crc64, [], NativeLzma.Action.Run), streamed.AsSpan(0, streamWritten).ToArray(), $"{data.Length} bytes streamed");
            if (smallRetained == 0)
            {
                smallRetained = Math.Max(compressor.RetainedBytes, encoder.RetainedBytes);
            }
        }

        Assert.True(smallRetained < 3 << 20, $"{smallRetained} bytes retained after {small.Length} bytes");
        Assert.True(compressor.RetainedBytes > smallRetained + (4 << 20), $"{compressor.RetainedBytes} bytes retained after {large.Length} bytes");
    }

    [Fact]
    public void AWarmCompressorAllocatesNothing()
    {
        var random = new Random(23);
        byte[] data = Shapes.Make(random, 300_000, 2);
        var fast = new XzCompressor(1);
        var normal = new XzCompressor(new XzCompressionOptions { Preset = 5, Check = XzCheck.Sha256 });
        byte[] output = new byte[XzCompressor.GetMaxCompressedLength(data.Length)];
        int failures = 0;
        long allocated = long.MaxValue;
        for (int round = 0; round < 4; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            failures += fast.Compress(data, output, out _, out _) == OperationStatus.Done ? 0 : 1;
            failures += normal.Compress(data, output, out _, out _) == OperationStatus.Done ? 0 : 1;
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, failures);
        Assert.True(TestBuild.Debug || allocated == 0, $"{allocated} bytes allocated");
    }
}
