using System;
using System.Buffers;
using System.IO;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary><see cref="LzmaDecoder"/>, handed files in pieces, against liblzma's <c>lzma_alone_decoder</c> given them whole.</summary>
public sealed class LzmaDecoderTests
{
    [Theory]
    [MemberData(nameof(LzmaDecompressorTests.Cases), MemberType = typeof(LzmaDecompressorTests))]
    public void DecodesLiblzmasFilesInPieces(int preset, int ending, int shape)
    {
        var random = new Random((preset * 10) + ending + 1);
        var decoder = new LzmaDecoder();
        foreach (int length in (int[])[0, 1, 5_000, 300_000, 2_500_000])
        {
            byte[] data = Shapes.Make(random, length, shape);

            // A small dictionary, for the window to move.
            byte[] file = LzmaDecompressorTests.Encode(data, preset, (LzmaDecompressorTests.Ending)ending, 1u << 16);
            for (int round = 0; round < 2; round++)
            {
                (OperationStatus status, byte[] content) = Decode(decoder, file, random);
                string because = $"preset {preset}, {(LzmaDecompressorTests.Ending)ending}, {length} bytes, round {round}";
                Assert.True(status == OperationStatus.Done, $"{because}: {status} ({decoder.LastError})");
                Assert.True(data.AsSpan().SequenceEqual(content), because);
                decoder.Reset();
            }
        }
    }

    /// <summary>Files cut short, corrupted, with a header that lies, handed in pieces: liblzma's verdicts once the input ends.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void CutAndCorruptedAsLiblzma(int seed)
    {
        var random = new Random(seed * 7901);
        var decoder = new LzmaDecoder(new XzDecompressionOptions { MaxDictionarySize = XzDecompressionOptions.MaxDictionarySizeLimit });
        for (int trial = 0; trial < 40; trial++)
        {
            int length = random.Next(3) == 0 ? random.Next(300) : random.Next(150_000);
            byte[] data = Shapes.Make(random, length, random.Next(Shapes.Count));
            byte[] file = LzmaDecompressorTests.Encode(data, random.Next(7), (LzmaDecompressorTests.Ending)random.Next(3), 1u << random.Next(12, 21));
            for (int m = 0; m < 8; m++)
            {
                byte[] input = (byte[])file.Clone();
                if (m % 4 == 1)
                {
                    input[random.Next(input.Length)] ^= (byte)(1 << random.Next(8));
                }
                else if (m % 4 == 2)
                {
                    input = input.AsSpan(0, random.Next(input.Length + 1)).ToArray();
                }
                else if (m % 4 == 3)
                {
                    ulong size = random.Next(4) == 0 ? ulong.MaxValue : (ulong)Math.Max(0, length + random.Next(-3, 4));
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(5), size);
                    if (random.Next(4) == 0)
                    {
                        input = [.. input, (byte)random.Next(256)];
                    }
                }

                Ret ret = AloneDecode(input, out byte[] expectedContent, out int leftover);
                XzError? expected = XzVerdict.Alone(ret, leftover, expectedContent, int.MaxValue);
                if (expected is not (null or XzError.NotLzma) && input.Length >= 13
                    && ((Math.Max(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(input.AsSpan(1)), 4096u) + 15L) & ~15L) > XzDecompressionOptions.MaxDictionarySizeLimit)
                {
                    // A dictionary over the decoder's limit, which liblzma, given no memory limit, may decode with.
                    expected = XzError.DictionaryTooLarge;
                }

                if (expected is null)
                {
                    continue;
                }

                decoder.Reset();
                (OperationStatus status, byte[] content) = Decode(decoder, input, random);
                XzError actual = status == OperationStatus.Done ? XzError.None : status == OperationStatus.NeedMoreData ? decoder.EndOfInput() : decoder.LastError;
                Assert.True(expected == actual, $"seed {seed}, trial {trial}, case {m}: liblzma says {ret} ({leftover} left), the decoder {status} ({actual})");
                if (actual == XzError.None)
                {
                    Assert.True(expectedContent.AsSpan().SequenceEqual(content));
                }
            }
        }
    }

    /// <summary>
    /// The end of the input inside the file is a final verdict, as <see cref="XzDecoder"/>'s is: asked
    /// again it is the same, and the decoder then refuses the rest of the file, taking and writing nothing.
    /// </summary>
    [Fact]
    public void ATruncationIsFinal()
    {
        byte[] data = Shapes.Make(new Random(89), 100_000, 2);
        byte[] file = LzmaDecompressorTests.Encode(data, 6, LzmaDecompressorTests.Ending.Marker, 1u << 20);
        int cut = file.Length / 2;
        var decoder = new LzmaDecoder();
        byte[] room = new byte[data.Length];
        Assert.Equal(OperationStatus.NeedMoreData, decoder.Decompress(file.AsSpan(0, cut), room, out int consumed, out _));
        Assert.Equal(cut, consumed);
        Assert.Equal(XzError.Truncated, decoder.EndOfInput());
        Assert.Equal(XzError.Truncated, decoder.EndOfInput());
        Assert.Equal(OperationStatus.InvalidData, decoder.Decompress(file.AsSpan(cut), room, out consumed, out int written));
        Assert.Equal((0, 0), (consumed, written));
        Assert.Equal(XzError.Truncated, decoder.LastError);

        decoder.Reset();
        Assert.Equal(OperationStatus.Done, decoder.Decompress(file, room, out _, out written));
        Assert.Equal(data, room[..written]);
    }

    [Fact]
    public void ALargeDictionaryIsRefused()
    {
        byte[] file = LzmaDecompressorTests.Encode(Shapes.Make(new Random(83), 10_000, 2), 6, LzmaDecompressorTests.Ending.Marker, 8u << 20);
        var decoder = new LzmaDecoder(new XzDecompressionOptions { MaxDictionarySize = 4 << 20 });
        Assert.Equal(OperationStatus.InvalidData, decoder.Decompress(file, new byte[20_000], out _, out _));
        Assert.Equal(XzError.DictionaryTooLarge, decoder.LastError);
        Assert.Equal(OperationStatus.InvalidData, decoder.Decompress(file, new byte[20_000], out _, out _));
        decoder = new LzmaDecoder(new XzDecompressionOptions { MaxDictionarySize = 8 << 20 });
        Assert.Equal(OperationStatus.Done, decoder.Decompress(file, new byte[20_000], out _, out int written));
        Assert.Equal(10_000, written);
    }

    [Fact]
    public void AWarmDecoderAllocatesNothing()
    {
        byte[] data = Shapes.Make(new Random(89), 3_000_000, 5);
        byte[] file = LzmaDecompressorTests.Encode(data, 1, LzmaDecompressorTests.Ending.Marker, 1u << 18);
        var decoder = new LzmaDecoder();
        byte[] output = new byte[50_000];
        long allocated = long.MaxValue;
        int failures = 0;
        for (int round = 0; round < 4; round++)
        {
            decoder.Reset();
            long before = GC.GetAllocatedBytesForCurrentThread();
            int pos = 0;
            OperationStatus status;
            do
            {
                status = decoder.Decompress(file.AsSpan(pos, Math.Min(file.Length - pos, 30_000)), output, out int consumed, out _);
                pos += consumed;
            }
            while (status is OperationStatus.DestinationTooSmall or OperationStatus.NeedMoreData);

            failures += status == OperationStatus.Done ? 0 : 1;
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, failures);
        Assert.True(TestBuild.Debug || allocated == 0, $"{allocated} bytes allocated");
    }

    /// <summary>The file in pieces of random sizes, into destinations of random sizes; the last status and the content.</summary>
    internal static (OperationStatus Status, byte[] Content) Decode(LzmaDecoder decoder, byte[] file, Random random)
    {
        var content = new MemoryStream();
        byte[] buffer = new byte[1 << 17];
        int pos = 0;
        int idle = 0;
        while (true)
        {
            int piece = random.Next(4) switch { 0 => 1, 1 => random.Next(1, 30), 2 => random.Next(1, 70_000), _ => file.Length - pos };
            int room = random.Next(4) switch { 0 => 1, 1 => random.Next(1, 300), 2 => random.Next(1, 70_000), _ => buffer.Length };
            OperationStatus status = decoder.Decompress(file.AsSpan(pos, Math.Min(piece, file.Length - pos)), buffer.AsSpan(0, room), out int consumed, out int written);
            pos += consumed;
            content.Write(buffer, 0, written);
            Assert.True(written <= room && consumed <= piece);
            idle = consumed == 0 && written == 0 ? idle + 1 : 0;
            Assert.True(idle < 100, $"no progress: {status} at {pos} of {file.Length}, {content.Length} bytes out");
            switch (status)
            {
                case OperationStatus.Done when pos == file.Length:
                case OperationStatus.InvalidData:
                    return (status, content.ToArray());
                case OperationStatus.NeedMoreData when pos == file.Length:
                    return (status, content.ToArray());
            }
        }
    }
}
