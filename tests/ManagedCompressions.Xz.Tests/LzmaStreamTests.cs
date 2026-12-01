using System;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary><see cref="LzmaStream"/> both ways: liblzma's <c>.lzma</c> files written, and read back as the <c>xz</c> program reads them.</summary>
public sealed class LzmaStreamTests
{
    [Fact]
    public void WritesLiblzmasFilesAndReadsThemBack()
    {
        var random = new Random(97);
        byte[] data = Shapes.Make(random, 1_500_000, 2);
        byte[] expected = AloneEncode(data, Preset(6));
        var output = new MemoryStream();
        using (var lzma = new LzmaStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            for (int pos = 0; pos < data.Length;)
            {
                int piece = Math.Min(data.Length - pos, random.Next(1, 100_000));
                lzma.Write(data, pos, piece);
                pos += piece;
                if (random.Next(8) == 0)
                {
                    lzma.Flush();
                }
            }
        }

        Lzma2EncoderTests.AssertSame(expected, output.ToArray(), "LzmaStream");
        using var back = new LzmaStream(new MemoryStream(output.ToArray()), CompressionMode.Decompress);
        var content = new MemoryStream();
        back.CopyTo(content, 777);
        Assert.True(data.AsSpan().SequenceEqual(content.ToArray()));
    }

    [Fact]
    public async Task WritesAndReadsAsynchronously()
    {
        var random = new Random(101);
        byte[] data = Shapes.Make(random, 400_000, 5);
        var output = new MemoryStream();
        await using (var lzma = new LzmaStream(output, LzmaOptions.FromPreset(1), leaveOpen: true))
        {
            await lzma.WriteAsync(data.AsMemory(0, 100_000), TestContext.Current.CancellationToken);
            await lzma.FlushAsync(TestContext.Current.CancellationToken);
            await lzma.WriteAsync(data.AsMemory(100_000), TestContext.Current.CancellationToken);
        }

        Assert.Equal(AloneEncode(data, Preset(1)), output.ToArray());
        await using var back = new LzmaStream(new MemoryStream(output.ToArray()), CompressionMode.Decompress);
        var content = new MemoryStream();
        await back.CopyToAsync(content, TestContext.Current.CancellationToken);
        Assert.True(data.AsSpan().SequenceEqual(content.ToArray()));
    }

    [Fact]
    public void AnEmptyFileHoldsNothing()
    {
        var output = new MemoryStream();
        using (new LzmaStream(output, CompressionMode.Compress, leaveOpen: true))
        {
        }

        Assert.Equal(AloneEncode([], Preset(6)), output.ToArray());
        using var back = new LzmaStream(new MemoryStream(output.ToArray()), CompressionMode.Decompress);
        Assert.Equal(-1, back.ReadByte());
    }

    [Fact]
    public void DataAfterTheFileOrAFileCutShortIsRefused()
    {
        byte[] file = AloneEncode(Shapes.Make(new Random(103), 50_000, 2), Preset(3));
        foreach (byte[] input in (byte[][])[[.. file, 0], file.AsSpan(0, file.Length - 1).ToArray(), file.AsSpan(0, 7).ToArray()])
        {
            using var lzma = new LzmaStream(new MemoryStream(input), CompressionMode.Decompress);
            Assert.Throws<InvalidDataException>(() => lzma.CopyTo(System.IO.Stream.Null));
        }
    }
}
