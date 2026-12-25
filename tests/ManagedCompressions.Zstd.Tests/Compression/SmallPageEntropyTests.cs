using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using ManagedCompressions.Zstd.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zstd.Tests.Compression;

/// <summary>
/// The Huffman and FSE tables of small blocks, whose every tie and rounding shows in the frame: contents drawn
/// from distributions of all shapes, against libzstd's frames.
/// </summary>
public sealed class SmallPageEntropyTests
{
    public static TheoryData<int> Shapes => [.. Enumerable.Range(0, 6)];

    [Theory]
    [MemberData(nameof(Shapes))]
    public void TheTablesAreLibzstds(int shape)
    {
        var random = new Random(shape);
        var compressor = new ZstdCompressor(1);
        byte[] frame = new byte[1 << 17];
        for (int round = 0; round < 2500; round++)
        {
            byte[] content = Content(random, shape);
            byte[] expected = NativeZstd.Compress(content, new NativeZstdOptions { Quality = 1 });
            Assert.Equal(OperationStatus.Done, compressor.Compress(content, frame, out _, out int written));
            Assert.True(expected.AsSpan().SequenceEqual(frame.AsSpan(0, written)), $"round {round}, {content.Length} bytes");
        }
    }

    /// <summary>
    /// Blocks after others, which may take the tables of the one before: what those would cost is read from
    /// them, and a symbol they do not have is to be seen there.
    /// </summary>
    [Theory]
    [MemberData(nameof(Shapes))]
    public void TheTablesTakenAgainAreLibzstds(int shape)
    {
        var random = new Random(100 + shape);
        byte[] frame = new byte[1 << 20];
        foreach (int level in (int[])[1, 3, 6, 8])
        {
            var compressor = new ZstdCompressor(level);
            for (int round = 0; round < 12; round++)
            {
                // Blocks of 128 KiB, the last a short one, each with a content of its own or like the one before.
                var content = new List<byte>();
                byte[] page = Content(random, shape);
                for (int blocks = random.Next(1, 4); blocks > 0; blocks--)
                {
                    int end = content.Count + (1 << 17);
                    while (content.Count < end)
                    {
                        content.AddRange(page.AsSpan(0, Math.Min(page.Length, end - content.Count)));
                        page = random.Next(3) == 0 ? Content(random, shape) : page.Reverse().ToArray();
                    }
                }

                content.AddRange(Content(random, shape));
                byte[] source = [.. content];
                byte[] expected = NativeZstd.Compress(source, new NativeZstdOptions { Quality = level });
                Assert.Equal(OperationStatus.Done, compressor.Compress(source, frame, out _, out int written));
                Assert.True(expected.AsSpan().SequenceEqual(frame.AsSpan(0, written)), $"level {level}, round {round}, {source.Length} bytes");
            }
        }
    }

    /// <summary>Symbols of the shape's distribution, over an alphabet of any size and place, with copies of any length and distance.</summary>
    private static byte[] Content(Random random, int shape)
    {
        byte[] content = new byte[random.Next(8) == 0 ? random.Next(1 << 14, 1 << 16) : random.Next(64, 6000)];
        int alphabet = random.Next(2, 257);
        int first = random.Next(257 - alphabet);
        double skew = shape switch { 0 => 1, 1 => 2, 2 => 4, 3 => 12, _ => 1 + (random.NextDouble() * 20) };
        int copies = shape == 5 ? 0 : random.Next(1, 60);
        for (int i = 0; i < content.Length;)
        {
            if (i > 8 && copies != 0 && random.Next(copies) == 0)
            {
                int length = Math.Min(random.Next(4) == 0 ? random.Next(3, 300) : random.Next(3, 14), content.Length - i);
                int distance = random.Next(3) == 0 ? random.Next(1, Math.Min(i, 40) + 1) : random.Next(1, i + 1);
                for (; length > 0; length--, i++)
                {
                    content[i] = content[i - distance];
                }

                continue;
            }

            content[i++] = (byte)(first + (int)(alphabet * Math.Pow(random.NextDouble(), skew)));
        }

        return content;
    }
}
