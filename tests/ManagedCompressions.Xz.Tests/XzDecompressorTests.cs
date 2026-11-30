using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// <see cref="XzDecompressor"/> against liblzma: xz-utils' own test files, files liblzma writes with
/// every check, filter and layout of blocks, and the verdicts of <c>lzma_stream_decoder</c> with
/// <c>LZMA_CONCATENATED</c> on files cut short or corrupted.
/// </summary>
public sealed class XzDecompressorTests
{
    public static IEnumerable<TheoryDataRow<string>> TestFiles() =>
        TestData.Files("*.xz").Select(name => new TheoryDataRow<string>(name));

    /// <summary>Each of xz-utils' <c>.xz</c> test files gets liblzma's verdict: the good ones decode, the bad ones are refused for the same kind of reason.</summary>
    [Theory]
    [MemberData(nameof(TestFiles))]
    public void TestFilesAsLiblzma(string name)
    {
        TestData.Require(name);
        byte[] file = TestData.Read(name);
        XzError error = AssertAsOracle(file, name);
        if (name.StartsWith("good-", StringComparison.Ordinal) || name.StartsWith("unsupported-check", StringComparison.Ordinal))
        {
            Assert.Equal(XzError.None, error);
        }
        else
        {
            Assert.NotEqual(XzError.None, error);
        }
    }

    /// <summary>
    /// A file with a check the format reserves decodes, its checks unverified, as liblzma decodes it;
    /// with <see cref="XzDecompressionOptions.RejectUnsupportedChecks"/> it is refused.
    /// </summary>
    [Fact]
    public void AReservedCheckIsSkippedUnlessRefused()
    {
        TestData.Require("unsupported-check.xz");
        byte[] file = TestData.Read("unsupported-check.xz");
        byte[] output = new byte[1 << 16];
        Assert.Equal(OperationStatus.Done, new XzDecompressor().Decompress(file, output, out _, out _));
        var strict = new XzDecompressor(new XzDecompressionOptions { RejectUnsupportedChecks = true });
        Assert.Equal(OperationStatus.InvalidData, strict.Decompress(file, output, out _, out _));
        Assert.Equal(XzError.UnsupportedCheck, strict.LastError);
    }

    /// <summary>
    /// Every filter, every check, every layout of blocks, at presets that store, compress fast and
    /// compress well: a case per row, each pair met somewhere.
    /// </summary>
    public static TheoryData<int, int, int, int, int> Streams()
    {
        var rows = new TheoryData<int, int, int, int, int>();
        for (int f = 0; f < XzSamples.Filters.Length; f++)
        {
            for (int layout = 0; layout < 3; layout++)
            {
                // Filter, layout, check, preset, shape.
                rows.Add(f, layout, (f + layout) % 4, (f * 3 + layout) % 10, f == 0 ? layout : 8 - (layout % 2));
            }
        }

        return rows;
    }

    [Theory]
    [MemberData(nameof(Streams))]
    public void DecodesTheOraclesFiles(int filterIndex, int layout, int checkIndex, int preset, int shape)
    {
        var random = new Random((filterIndex * 100) + (layout * 10) + checkIndex);
        ulong filter = XzSamples.Filters[filterIndex];
        Check check = XzSamples.Checks[checkIndex];
        foreach (int length in (int[])[0, 1, 4_000, 300_000])
        {
            byte[] data = Shapes.Make(random, length, shape);
            uint option = XzSamples.Option(filter, random);
            byte[] file = XzSamples.Encode(data, preset, check, filter, option, (XzSamples.Layout)layout, random);
            string because = $"filter {filter:X} ({option}), {(XzSamples.Layout)layout}, {check}, preset {preset}, {length} bytes";
            AssertDecodes(file, data, because);

            // Concatenated with another stream, with padding between and after.
            byte[] other = XzSamples.Encode(data.AsSpan(0, length / 2).ToArray(), 1, Check.Crc32, 0, 0, XzSamples.Layout.Blocks, random);
            AssertDecodes(XzSamples.Concatenate(random, file, other), data.Concat(data.Take(length / 2)).ToArray(), because + ", concatenated");

            // A destination a byte short: it does not fit, as liblzma finds.
            if (length > 0)
            {
                byte[] shortOutput = new byte[length - 1];
                var decompressor = new XzDecompressor();
                Assert.Equal(OperationStatus.DestinationTooSmall, decompressor.Decompress(file, shortOutput, out int consumed, out int written));
                Assert.Equal((0, 0), (consumed, written));
                Assert.Equal(Ret.BufError, StreamBufferDecode(file, shortOutput, Concatenated, out _, out _));
            }

            Assert.True(XzDecompressor.TryGetUncompressedLength(file, out long declared), because);
            Assert.Equal(length, declared);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void CutAndCorruptedAsLiblzma(int seed)
    {
        var random = new Random(seed * 7919);
        for (int trial = 0; trial < 60; trial++)
        {
            int filterIndex = random.Next(XzSamples.Filters.Length);
            ulong filter = XzSamples.Filters[filterIndex];
            int length = random.Next(3) == 0 ? random.Next(300) : random.Next(150_000);
            byte[] data = Shapes.Make(random, length, filter == 0 ? random.Next(Shapes.Count) : 8);
            byte[] file = XzSamples.Encode(data, random.Next(4), XzSamples.Checks[random.Next(4)], filter, XzSamples.Option(filter, random), (XzSamples.Layout)random.Next(3), random);
            if (random.Next(3) == 0)
            {
                file = XzSamples.Concatenate(random, file, XzSamples.Encode(data, 0, Check.Crc64, 0, 0, XzSamples.Layout.OneShot, random));
            }

            for (int m = 0; m < 12; m++)
            {
                byte[] input = (byte[])file.Clone();
                if (m % 3 != 2)
                {
                    // Bit flips, half of them in the headers, the index and the footer.
                    for (int e = random.Next(1, 3); e > 0; e--)
                    {
                        int at = random.Next(2) == 0
                            ? (random.Next(2) == 0 ? random.Next(Math.Min(input.Length, 32)) : Math.Max(0, input.Length - 1 - random.Next(Math.Min(input.Length, 48))))
                            : random.Next(input.Length);
                        input[at] ^= (byte)(1 << random.Next(8));
                    }
                }

                if (m % 3 != 0)
                {
                    input = input.AsSpan(0, random.Next(input.Length + 1)).ToArray();
                }

                AssertAsOracle(input, $"seed {seed}, trial {trial}, case {m}");
            }
        }
    }

    /// <summary>Into a destination of any size, the verdict of <c>lzma_stream_buffer_decode</c> given as much.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ShortDestinationsAsLiblzma(int seed)
    {
        var random = new Random(seed * 31337);
        var decompressor = new XzDecompressor();
        for (int trial = 0; trial < 80; trial++)
        {
            int length = random.Next(3) == 0 ? random.Next(300) : random.Next(150_000);
            byte[] data = Shapes.Make(random, length, random.Next(Shapes.Count));
            byte[] file = XzSamples.Encode(data, random.Next(4), XzSamples.Checks[random.Next(4)], 0, 0, (XzSamples.Layout)random.Next(3), random);
            for (int m = 0; m < 6; m++)
            {
                byte[] input = (byte[])file.Clone();
                if (m % 2 == 1)
                {
                    input[random.Next(input.Length)] ^= (byte)(1 << random.Next(8));
                }

                if (m >= 4)
                {
                    input = input.AsSpan(0, random.Next(input.Length + 1)).ToArray();
                }

                byte[] output = new byte[random.Next(length + 2)];
                Ret oracle = StreamBufferDecode(input, output, Concatenated, out _, out _);
                OperationStatus status = decompressor.Decompress(input, output, out _, out _);
                bool same = oracle switch
                {
                    Ret.Ok => status == OperationStatus.Done,
                    Ret.BufError => status == OperationStatus.DestinationTooSmall,
                    Ret.DataError => status == OperationStatus.NeedMoreData || (status == OperationStatus.InvalidData && Kind(decompressor.LastError) == Ret.DataError),
                    _ => status == OperationStatus.InvalidData && Kind(decompressor.LastError) == oracle,
                };
                Assert.True(same, $"trial {trial}, case {m}, {output.Length} bytes of room for {length}: liblzma says {oracle}, the decompressor {status} ({decompressor.LastError})");
            }
        }
    }

    [Fact]
    public void TheDeclaredLengthIsReadFromTheEnd()
    {
        var random = new Random(5);
        byte[] a = Shapes.Make(random, 100_000, 2);
        byte[] b = Shapes.Make(random, 7_000, 1);
        byte[] file = XzSamples.Concatenate(
            random,
            XzSamples.Encode(a, 1, Check.Crc64, 0, 0, XzSamples.Layout.Blocks, random),
            XzSamples.Encode(b, 6, Check.Sha256, FilterId.X86, 0, XzSamples.Layout.OneShot, random),
            XzSamples.Encode([], 0, Check.None, 0, 0, XzSamples.Layout.OneShot, random));
        Assert.True(XzDecompressor.TryGetUncompressedLength(file, out long length));
        Assert.Equal(a.Length + b.Length, length);

        Assert.False(XzDecompressor.TryGetUncompressedLength(file.AsSpan(1), out _));
        Assert.False(XzDecompressor.TryGetUncompressedLength(file.AsSpan(0, file.Length - 1), out _));
        Assert.False(XzDecompressor.TryGetUncompressedLength([], out _));
        Assert.False(XzDecompressor.TryGetUncompressedLength(new byte[64], out _));
    }

    [Fact]
    public void IgnoredChecksAreNotVerified()
    {
        var random = new Random(9);
        byte[] data = Shapes.Make(random, 50_000, 2);
        byte[] file = XzSamples.Encode(data, 1, Check.Sha256, 0, 0, XzSamples.Layout.OneShot, random);

        // The last byte of the check, just before the index.
        int index = file.Length - XzFormatEnd(file);
        file[index - 1] ^= 1;
        byte[] output = new byte[data.Length];
        var strict = new XzDecompressor();
        Assert.Equal(OperationStatus.InvalidData, strict.Decompress(file, output, out _, out _));
        Assert.Equal(XzError.CheckMismatch, strict.LastError);
        var lax = new XzDecompressor(new XzDecompressionOptions { IgnoreChecks = true });
        Assert.Equal(OperationStatus.Done, lax.Decompress(file, output, out _, out _));
        Assert.True(data.AsSpan().SequenceEqual(output));
        Assert.Equal(Ret.StreamEnd, StreamDecode(file, Concatenated | IgnoreCheck, out _));
    }

    [Fact]
    public void AWarmDecompressorAllocatesNothing()
    {
        var random = new Random(77);
        byte[] data = Shapes.Make(random, 1_000_000, 2);
        byte[][] files =
        [
            XzSamples.Encode(data, 6, Check.Crc64, 0, 0, XzSamples.Layout.OneShot, random),
            XzSamples.Encode(data, 1, Check.Sha256, FilterId.X86, 0, XzSamples.Layout.Blocks, random),
            XzSamples.Encode(data, 3, Check.Crc32, FilterId.Delta, 4, XzSamples.Layout.Flushed, random),
        ];
        var decompressor = new XzDecompressor();
        byte[] output = new byte[data.Length];
        int failures = 0;

        // The fewest bytes over a few rounds: the JIT's tiering allocates in the first ones. No
        // assertion in the loop: xUnit's allocate.
        long allocated = long.MaxValue;
        for (int round = 0; round < 6; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            foreach (byte[] file in files)
            {
                if (decompressor.Decompress(file, output, out _, out _) != OperationStatus.Done)
                {
                    failures++;
                }
            }

            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, failures);
        Assert.True(TestBuild.Debug || allocated == 0, $"{allocated} bytes allocated");
    }

    /// <summary>The kind of <c>lzma_ret</c> liblzma gives where the decompressor gives <paramref name="error"/>, the source given whole with <c>LZMA_FINISH</c>.</summary>
    internal static Ret Kind(XzError error) => error switch
    {
        XzError.None => Ret.StreamEnd,
        XzError.Truncated => Ret.BufError,
        XzError.DestinationTooSmall => Ret.BufError,
        XzError.NotXz => Ret.FormatError,
        XzError.UnsupportedStreamFlags or XzError.UnsupportedBlockHeader or XzError.UnsupportedFilter
            or XzError.InvalidFilterProperties or XzError.InvalidFilterChain => Ret.OptionsError,
        _ => Ret.DataError,
    };

    /// <summary>
    /// The decompressor's verdict on <paramref name="file"/> is <c>lzma_stream_decoder</c>'s with
    /// <c>LZMA_CONCATENATED</c>, given all of it with <c>LZMA_FINISH</c>; when it decodes, the content
    /// is the same.
    /// </summary>
    internal static XzError AssertAsOracle(byte[] file, string because)
    {
        Ret oracle = StreamDecode(file, Concatenated, out byte[] content);
        byte[] output = new byte[content.Length + 64];
        var decompressor = new XzDecompressor();
        OperationStatus status = decompressor.Decompress(file, output, out int consumed, out int written);
        Ret ours = Kind(decompressor.LastError);
        Assert.True(oracle == ours, $"{because}: liblzma says {oracle}, the decompressor {status} ({decompressor.LastError})");
        if (status == OperationStatus.Done)
        {
            Assert.Equal(file.Length, consumed);
            Assert.Equal(content.Length, written);
            Assert.True(content.AsSpan().SequenceEqual(output.AsSpan(0, written)), $"{because}: the content differs");
        }

        return decompressor.LastError;
    }

    private static void AssertDecodes(byte[] file, byte[] data, string because)
    {
        Assert.Equal(XzError.None, AssertAsOracle(file, because));
        byte[] exact = new byte[data.Length];
        var decompressor = new XzDecompressor();
        Assert.Equal(OperationStatus.Done, decompressor.Decompress(file, exact, out int consumed, out int written));
        Assert.Equal(file.Length, consumed);
        Assert.Equal(data.Length, written);
        Assert.True(data.AsSpan().SequenceEqual(exact), $"{because}: the content differs");
    }

    /// <summary>The bytes from the index to the end of a one-stream file without padding: index and footer.</summary>
    private static int XzFormatEnd(byte[] file) => (int)((BitConverter.ToUInt32(file, file.Length - 8) + 1) * 4) + 12;
}
