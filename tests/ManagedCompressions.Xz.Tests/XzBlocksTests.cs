using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// Files in blocks — <see cref="XzCompressor.CompressAsync"/>, <see cref="XzEncoder"/> with a block
/// size — against liblzma's multithreaded encoder, <c>lzma_stream_encoder_mt</c>, byte for byte.
/// </summary>
public sealed class XzBlocksTests
{
    /// <summary>Preset, dictionary (log; 0 for the preset's), check, length, shape, block size (0 for liblzma's), degree, filter.</summary>
    public static TheoryData<int, int, int, int, int, int, int, int> Cases() => new()
    {
        { 1, 0, 2, 300_000, 2, 65_536, 3, 0 },
        { 6, 16, 1, 200_000, 5, 4_096, 4, 0 },
        { 0, 0, 0, 1, 0, 1, 2, 0 },
        { 2, 0, 3, 0, 2, 0, 4, 0 },
        { 3, 12, 2, 2_500_000, 3, 0, 2, 0 },
        { 5, 18, 2, 1_200_000, 7, 1_000_000, 1, 0 },
        { 4, 16, 1, 150_000, 8, 50_000, 3, 2 },
        { 7, 17, 3, 400_000, 4, 131_072, 8, 1 },
        { 9, 16, 2, 100_000, 8, 30_000, 2, 8 },
        { 0, 0, 2, 9, 1, 3, 2, 0 },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task CompressAsyncWritesLiblzmasFiles(int preset, int dictLog, int checkIndex, int length, int shape, int blockSize, int degree, int filterIndex)
    {
        var random = new Random(length + blockSize + preset);
        byte[] data = Shapes.Make(random, length, shape);
        Check check = XzSamples.Checks[checkIndex];
        ulong filter = XzSamples.Filters[filterIndex];
        uint option = XzSamples.Option(filter, random);
        (OptionsLzma native, XzCompressionOptions options) = Options(preset, dictLog, check, blockSize, filter, option);
        byte[] expected = EncodeMt(data, native, check, (ulong)blockSize, filter, option);

        var compressor = new XzCompressor(options);
        long bound = XzCompressor.GetMaxCompressedLength(length, compressor.BlockSize);
        Assert.True(expected.Length <= bound, $"{expected.Length} > {bound}");
        byte[] output = new byte[bound];
        foreach (int d in (int[])[degree, 1, degree, 0])
        {
            int written = await compressor.CompressAsync(data, output, d, TestContext.Current.CancellationToken);
            Lzma2EncoderTests.AssertSame(expected, output.AsSpan(0, written).ToArray(), $"degree {d}");
        }

        // Exactly its size, then a byte short.
        Assert.Equal(expected.Length, await compressor.CompressAsync(data, output.AsMemory(0, expected.Length), degree, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(async () => await compressor.CompressAsync(data, output.AsMemory(0, expected.Length - 1), degree, TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Noise in four blocks, of the preset's own size: more than the bound of a file of one block, which is
    /// <see cref="XzCompressor.Compress"/>'s, and within the bound that takes the block size.
    /// </summary>
    [Fact]
    public async Task TheBoundOfOneBlockIsNotThatOfSeveral()
    {
        byte[] data = Shapes.Make(new Random(9), 4 << 20, 0);
        var compressor = new XzCompressor(preset: 0);
        Assert.Equal(1 << 20, compressor.BlockSize);
        long one = XzCompressor.GetMaxCompressedLength(data.Length);
        long several = XzCompressor.GetMaxCompressedLength(data.Length, compressor.BlockSize);
        Assert.InRange(one, 0, several - 1);

        Assert.Equal(OperationStatus.Done, compressor.Compress(data, new byte[one], out _, out _));
        await Assert.ThrowsAsync<ArgumentException>(async () => await compressor.CompressAsync(data, new byte[one], cancellationToken: TestContext.Current.CancellationToken));
        Assert.InRange(await compressor.CompressAsync(data, new byte[several], cancellationToken: TestContext.Current.CancellationToken), one + 1, several);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void TheEncoderWritesLiblzmasBlocks(int preset, int dictLog, int checkIndex, int length, int shape, int blockSize, int degree, int filterIndex)
    {
        var random = new Random(length + blockSize + preset + 1);
        byte[] data = Shapes.Make(random, length, shape);
        Check check = XzSamples.Checks[checkIndex];
        ulong filter = XzSamples.Filters[filterIndex];
        uint option = XzSamples.Option(filter, random);
        blockSize = blockSize == 0 ? 1_000_000 : blockSize;
        (OptionsLzma native, XzCompressionOptions options) = Options(preset, dictLog, check, blockSize, filter, option);

        // Run, Flush (which ends the block: the encoder has no sync flush), FlushBlock.
        int between = degree % 3;
        int[] steps = XzSamples.Steps(random, data.Length);
        byte[] expected = EncodeMt(data, native, check, (ulong)blockSize, filter, option, steps, between == 0 ? NativeLzma.Action.Run : NativeLzma.Action.FullFlush);

        // On the calling thread, then on the case's degree of threads: the same bytes.
        foreach (int d in (int[])[1, degree])
        {
            options.MaxDegreeOfParallelism = d;
            var encoder = new XzEncoder(options);
            for (int round = 0; round < 2; round++)
            {
                byte[] actual = XzEncoderTests.Encode(encoder, data, steps, between, random);
                Lzma2EncoderTests.AssertSame(expected, actual, $"degree {d}, round {round}");
            }
        }
    }

    [Fact]
    public void OnSeveralThreadsWithoutABlockSizeTheBlocksAreLiblzmas()
    {
        // Blocks of lzma_mt_block_size: three times the dictionary, at least 1 MiB (preset 0).
        var random = new Random(61);
        byte[] data = Shapes.Make(random, (3 << 20) + 12_345, 5);
        byte[] expected = EncodeMt(data, Preset(0), Check.Crc64, 0, 0, 0);
        var encoder = new XzEncoder(new XzCompressionOptions { Preset = 0, MaxDegreeOfParallelism = 3 });
        byte[] actual = XzEncoderTests.Encode(encoder, data, XzSamples.Steps(random, data.Length), 0, random);
        Lzma2EncoderTests.AssertSame(expected, actual, "degree 3");
    }

    [Fact]
    public void AResetWhileBlocksCompressStartsAfresh()
    {
        var random = new Random(67);
        byte[] data = Shapes.Make(random, 600_000, 2);
        var options = new XzCompressionOptions { Preset = 1, BlockSize = 50_000, MaxDegreeOfParallelism = 4 };
        byte[] expected = EncodeMt(data, Preset(1), Check.Crc64, 50_000, 0, 0);
        var encoder = new XzEncoder(options);

        // Blocks left in flight: a destination of a few bytes, the stream abandoned.
        byte[] output = new byte[16];
        Assert.Equal(OperationStatus.DestinationTooSmall, encoder.Compress(data, output, out _, out _, isFinalBlock: false));
        encoder.Reset();
        Lzma2EncoderTests.AssertSame(expected, XzEncoderTests.Encode(encoder, data, [data.Length], 0, random), "after the reset");
    }

    [Fact]
    public void TheStreamWritesBlocksOnSeveralThreads()
    {
        var random = new Random(71);
        byte[] data = Shapes.Make(random, 900_000, 5);
        byte[] expected = StreamEncodeMt(data, Preset(2), Check.Crc64, 3, 100_000);
        var output = new MemoryStream();
        using (var xz = new XzStream(output, new XzCompressionOptions { Preset = 2, BlockSize = 100_000, MaxDegreeOfParallelism = 4 }, leaveOpen: true))
        {
            for (int pos = 0; pos < data.Length;)
            {
                int piece = Math.Min(data.Length - pos, random.Next(1, 100_000));
                xz.Write(data, pos, piece);
                pos += piece;
                if (random.Next(8) == 0)
                {
                    xz.Flush();
                }
            }
        }

        // Flushes end blocks: the content reads back, the blocks are no longer liblzma's cut.
        byte[] back = new byte[data.Length];
        Assert.Equal(OperationStatus.Done, new XzDecompressor().Decompress(output.ToArray(), back, out _, out int written));
        Assert.Equal(data.Length, written);
        Assert.True(data.AsSpan().SequenceEqual(back));

        output.SetLength(0);
        using (var xz = new XzStream(output, new XzCompressionOptions { Preset = 2, BlockSize = 100_000, MaxDegreeOfParallelism = 4 }, leaveOpen: true))
        {
            xz.Write(data);
        }

        Lzma2EncoderTests.AssertSame(expected, output.ToArray(), "XzStream, degree 4");
    }

    /// <summary>
    /// Noise in blocks of 16 MiB: LZMA2's chunks of it are stored, each 3 bytes over its content, and a
    /// little shorter than the 64 KiB the bound counts them by; with a SHA-256 check and three filters
    /// in the header, the block goes over the bound and is written stored, LZMA2 alone in its header.
    /// </summary>
    [Fact]
    public async Task ABlockOverTheBoundIsStored()
    {
        var random = new Random(43);
        byte[] data = Shapes.Make(random, (16 << 20) + 1000, 0);
        byte[] expected = EncodeStoredSample(data);

        // The first block's header: stored, no filter before LZMA2.
        Assert.Equal(0, expected[XzFormatHeader + 1] & 3);
        var options = new XzCompressionOptions { Preset = 0, Check = XzCheck.Sha256, BlockSize = 16 << 20, Filters = { XzFilter.X86(), XzFilter.Arm(0x1000), XzFilter.Delta(3) } };
        var compressor = new XzCompressor(options);
        byte[] output = new byte[XzCompressor.GetMaxCompressedLength(data.Length, compressor.BlockSize)];
        int written = await compressor.CompressAsync(data, output, 2, TestContext.Current.CancellationToken);
        Lzma2EncoderTests.AssertSame(expected, output.AsSpan(0, written).ToArray(), "stored");
    }

    [Fact]
    public async Task TheFilesDecodeAndTheBoundHolds()
    {
        var random = new Random(47);
        foreach (int shape in (int[])[0, 2, 5])
        {
            byte[] data = Shapes.Make(random, 700_000, shape);
            var compressor = new XzCompressor(new XzCompressionOptions { Preset = 1, BlockSize = 100_000 });
            byte[] output = new byte[XzCompressor.GetMaxCompressedLength(data.Length, compressor.BlockSize)];
            int written = await compressor.CompressAsync(data, output, 4, TestContext.Current.CancellationToken);
            byte[] back = new byte[data.Length];
            Assert.Equal(OperationStatus.Done, new XzDecompressor().Decompress(output.AsSpan(0, written), back, out _, out int length));
            Assert.Equal(data.Length, length);
            Assert.True(data.AsSpan().SequenceEqual(back));
        }
    }

    [Fact]
    public void TheBlockSizeIsLiblzmas()
    {
        Assert.Equal(3L << 23, new XzCompressor(6).BlockSize);
        Assert.Equal(1L << 20, new XzCompressor(0).BlockSize);
        Assert.Equal(3L << 26, new XzCompressor(9).BlockSize);
        Assert.Equal(12_345, new XzCompressor(new XzCompressionOptions { BlockSize = 12_345 }).BlockSize);
        Assert.Throws<ArgumentOutOfRangeException>(() => new XzCompressionOptions { BlockSize = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new XzCompressionOptions { BlockSize = XzCompressionOptions.MaxBlockSize + 1 });
    }

    [Fact]
    public async Task ACancelledCallStartsNothing()
    {
        byte[] data = Shapes.Make(new Random(53), 300_000, 2);
        var compressor = new XzCompressor(new XzCompressionOptions { Preset = 1, BlockSize = 50_000 });
        byte[] output = new byte[XzCompressor.GetMaxCompressedLength(data.Length, compressor.BlockSize)];
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await compressor.CompressAsync(data, output, 4, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await compressor.CompressAsync(data, output, 1, cancelled.Token));
    }

    [Fact]
    public void TheStreamWritesBlocks()
    {
        var random = new Random(59);
        byte[] data = Shapes.Make(random, 900_000, 5);
        OptionsLzma native = Preset(2);
        byte[] expected = StreamEncodeMt(data, native, Check.Crc64, 3, 200_000);
        var output = new MemoryStream();
        using (var xz = new XzStream(output, new XzCompressionOptions { Preset = 2, BlockSize = 200_000 }, leaveOpen: true))
        {
            for (int pos = 0; pos < data.Length;)
            {
                int piece = Math.Min(data.Length - pos, random.Next(1, 100_000));
                xz.Write(data, pos, piece);
                pos += piece;
            }
        }

        Lzma2EncoderTests.AssertSame(expected, output.ToArray(), "XzStream");
    }

    /// <summary>Noise through x86, ARM at 0x1000 and delta 3 before LZMA2 at preset 0, SHA-256 checks, blocks of 16 MiB.</summary>
    private static unsafe byte[] EncodeStoredSample(byte[] data)
    {
        OptionsLzma native = Preset(0);
        DeltaOptions delta = new() { Type = 0, Dist = 3 };
        BcjOptions arm = new() { StartOffset = 0x1000 };
        Filter[] chain =
        [
            new Filter { Id = FilterId.X86, Options = null },
            new Filter { Id = FilterId.Arm, Options = &arm },
            new Filter { Id = FilterId.Delta, Options = &delta },
        ];
        return StreamEncodeMt(data, native, Check.Sha256, 2, 16 << 20, before: chain);
    }

    private const int XzFormatHeader = 12;

    private static (OptionsLzma Native, XzCompressionOptions Managed) Options(int preset, int dictLog, Check check, int blockSize, ulong filter, uint option)
    {
        OptionsLzma native = Preset((uint)preset);
        var lzma2 = LzmaOptions.FromPreset(preset);
        if (dictLog != 0)
        {
            native.DictSize = 1u << dictLog;
            lzma2.DictionarySize = 1 << dictLog;
        }

        var options = new XzCompressionOptions { Lzma2 = lzma2, Check = (XzCheck)check, BlockSize = blockSize == 0 ? null : blockSize };
        if (filter != 0)
        {
            options.Filters.Add(XzEncoderTests.Managed(filter, option));
        }

        return (native, options);
    }

    private static unsafe byte[] EncodeMt(
        byte[] data, OptionsLzma native, Check check, ulong blockSize, ulong filter, uint option, int[]? steps = null, NativeLzma.Action between = NativeLzma.Action.Run)
    {
        BcjOptions bcj = new() { StartOffset = option };
        DeltaOptions delta = new() { Type = 0, Dist = option };
        Filter[] chain = filter == 0 ? [] : [new Filter { Id = filter, Options = filter == FilterId.Delta ? &delta : option == 0 ? null : &bcj }];
        return StreamEncodeMt(data, native, check, 2, blockSize, steps, between, chain);
    }
}
