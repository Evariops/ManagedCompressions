using System;
using System.Buffers;
using System.IO;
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
            for (int layout = 0; layout < 4; layout++)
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
            byte[] file = XzSamples.Encode(data, random.Next(4), XzSamples.Checks[random.Next(4)], filter, XzSamples.Option(filter, random), (XzSamples.Layout)random.Next(4), random);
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

    /// <summary>
    /// Files cut inside an LZMA2 chunk, a bit flipped in their last bytes or not, decoded with room to
    /// spare: the decoder reads the input's last bytes from a copy followed by zeros, which only the
    /// careful loop may read (the fast loop once decoded those zeros, and refused as corrupt what
    /// liblzma finds cut short: fuzz/regressions/xz-decompress/fast-loop-in-the-input-tail).
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void CutInsideAChunkWithRoomToSpareAsLiblzma(int seed)
    {
        var random = new Random(seed * 104729);
        for (int trial = 0; trial < 12; trial++)
        {
            byte[] data = Shapes.Make(random, random.Next(20_000, 120_000), random.Next(Shapes.Count));
            byte[] file = XzSamples.Encode(data, random.Next(4), Check.Crc64, 0, 0, XzSamples.Layout.OneShot, random);
            for (int m = 0; m < 25; m++)
            {
                // Past the headers, short of the index.
                byte[] input = file.AsSpan(0, random.Next(64, Math.Max(65, file.Length - 64))).ToArray();
                if (m % 5 != 0)
                {
                    input[input.Length - 1 - random.Next(Math.Min(input.Length - 32, 24))] ^= (byte)(1 << random.Next(8));
                }

                AssertAsOracle(input, $"seed {seed}, trial {trial}, case {m}, {input.Length} of {file.Length} bytes", roomToSpare: data.Length + 4096);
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
            byte[] file = XzSamples.Encode(data, random.Next(4), XzSamples.Checks[random.Next(4)], 0, 0, (XzSamples.Layout)random.Next(4), random);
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
                bool same = XzVerdict.SameAsBuffer(oracle, decompressor.LastError);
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

    /// <summary>
    /// The decompressor's verdict on <paramref name="file"/> is <c>lzma_stream_decoder</c>'s with
    /// <c>LZMA_CONCATENATED</c>, given all of it with <c>LZMA_FINISH</c>; when it decodes, the content
    /// is the same.
    /// </summary>
    /// <summary>
    /// An index that lists the blocks in another order: the sums agree, the pairs do not. Up to sixteen
    /// blocks the pairs are compared as they are, past them hashed: liblzma's verdict either way, from the
    /// decompressor and from the streaming decoder, and the file in order decodes.
    /// </summary>
    [Theory]
    [InlineData(5, 1)]
    [InlineData(17, 15)]
    [InlineData(24, 2)]
    [InlineData(24, 20)]
    public void AnIndexOutOfOrderIsRefused(int blocks, int swapped)
    {
        var random = new Random(61 + blocks);
        var encoder = new XzEncoder(0);
        var output = new MemoryStream();
        var content = new MemoryStream();
        byte[] buffer = new byte[1 << 16];
        for (int b = 0; b < blocks; b++)
        {
            byte[] piece = Shapes.Make(random, 100 + (b * 37), 2);
            content.Write(piece);
            Assert.Equal(OperationStatus.Done, encoder.Compress(piece, buffer, out _, out int written, isFinalBlock: false));
            output.Write(buffer, 0, written);
            Assert.Equal(OperationStatus.Done, encoder.FlushBlock(buffer, out written));
            output.Write(buffer, 0, written);
        }

        Assert.Equal(OperationStatus.Done, encoder.Compress([], buffer, out _, out int last, isFinalBlock: true));
        output.Write(buffer, 0, last);
        byte[] file = output.ToArray();
        AssertDecodes(file, content.ToArray(), "in order");

        // The index: its indicator, the count, the records, the padding, the CRC32; rewritten with two
        // records swapped, of the same total size, its CRC32 made right.
        int indexStart = file.Length - XzFormatEnd(file);
        int position = indexStart + 1;
        ulong count = ReadVli(file, ref position);
        Assert.Equal((ulong)blocks, count);
        var records = new (ulong Unpadded, ulong Uncompressed)[blocks];
        for (int r = 0; r < blocks; r++)
        {
            records[r] = (ReadVli(file, ref position), ReadVli(file, ref position));
        }

        (records[swapped], records[swapped + 1]) = (records[swapped + 1], records[swapped]);
        position = indexStart + 1;
        WriteVli(file, ref position, count);
        foreach ((ulong unpadded, ulong uncompressed) in records)
        {
            WriteVli(file, ref position, unpadded);
            WriteVli(file, ref position, uncompressed);
        }

        int crcAt = file.Length - 12 - 4;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(crcAt), System.IO.Hashing.Crc32.HashToUInt32(file.AsSpan(indexStart, crcAt - indexStart)));
        Assert.Equal(XzError.IndexInvalid, AssertAsOracle(file, $"records {swapped} and {swapped + 1} of {blocks} swapped"));
        var decoder = new XzDecoder();
        Assert.Equal(OperationStatus.InvalidData, decoder.Decompress(file, new byte[content.Length + 64], out _, out _));
        Assert.Equal(XzError.IndexInvalid, decoder.LastError);

        static ulong ReadVli(byte[] bytes, ref int at)
        {
            ulong value = 0;
            for (int shift = 0; ; shift += 7)
            {
                byte b = bytes[at++];
                value |= (ulong)(b & 0x7F) << shift;
                if (b < 0x80)
                {
                    return value;
                }
            }
        }

        static void WriteVli(byte[] bytes, ref int at, ulong value)
        {
            for (; value >= 0x80; value >>= 7)
            {
                bytes[at++] = (byte)(value | 0x80);
            }

            bytes[at++] = (byte)value;
        }
    }

    internal static XzError AssertAsOracle(byte[] file, string because, int roomToSpare = 64)
    {
        Ret oracle = StreamDecode(file, Concatenated, out byte[] content);
        byte[] output = new byte[content.Length + roomToSpare];
        var decompressor = new XzDecompressor();
        OperationStatus status = decompressor.Decompress(file, output, out int consumed, out int written);
        Ret ours = XzVerdict.Kind(decompressor.LastError);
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
