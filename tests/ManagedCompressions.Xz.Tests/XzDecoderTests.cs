using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// <see cref="XzDecoder"/> and <see cref="XzStream"/>: files handed over in pieces of every size, into
/// destinations of every size, decode as the one-shot decompressor decodes them, and get the verdict of
/// liblzma's <c>lzma_stream_decoder</c> given the whole file, cut short or corrupted.
/// </summary>
public sealed class XzDecoderTests
{
    [Theory]
    [MemberData(nameof(XzDecompressorTests.Streams), MemberType = typeof(XzDecompressorTests))]
    public void DecodesTheOraclesFilesInPieces(int filterIndex, int layout, int checkIndex, int preset, int shape)
    {
        var random = new Random((filterIndex * 100) + (layout * 10) + checkIndex + 1);
        ulong filter = XzSamples.Filters[filterIndex];
        Check check = XzSamples.Checks[checkIndex];
        var decoder = new XzDecoder();
        foreach (int length in (int[])[0, 1, 4_000, 300_000, 2_500_000])
        {
            byte[] data = Shapes.Make(random, length, shape);
            byte[] file = XzSamples.Encode(data, preset, check, filter, XzSamples.Option(filter, random), (XzSamples.Layout)layout, random);
            if (length == 4_000)
            {
                file = XzSamples.Concatenate(random, file, XzSamples.Encode(data, 0, Check.Crc32, 0, 0, XzSamples.Layout.Blocks, random));
                data = [.. data, .. data];
            }

            for (int round = 0; round < 3; round++)
            {
                (XzError error, byte[] content) = Decode(decoder, file, random);
                Assert.Equal(XzError.None, error);
                Assert.True(data.AsSpan().SequenceEqual(content), $"{length} bytes, round {round}: the content differs");
            }
        }
    }

    /// <summary>
    /// Cut and corrupted files get liblzma's verdict, on one thread and on several, where a block in
    /// flight that fails is decoded again on the calling thread; with a small memory for the blocks in
    /// flight, the larger ones decode on the calling thread among the others.
    /// </summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 1)]
    [InlineData(4, 1)]
    [InlineData(5, 3)]
    [InlineData(6, 4)]
    public void CutAndCorruptedAsLiblzma(int seed, int degree)
    {
        var random = new Random(seed * 6151);
        var decoder = new XzDecoder(degree == 1 ? null : new XzDecompressionOptions
        {
            MaxDegreeOfParallelism = degree,
            MaxParallelMemory = seed % 2 == 0 ? 150_000 : XzDecompressionOptions.DefaultMaxParallelMemory,
        });
        for (int trial = 0; trial < 50; trial++)
        {
            ulong filter = XzSamples.Filters[random.Next(XzSamples.Filters.Length)];
            int length = random.Next(3) == 0 ? random.Next(300) : random.Next(200_000);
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
                    for (int e = random.Next(1, 3); e > 0; e--)
                    {
                        input[random.Next(input.Length)] ^= (byte)(1 << random.Next(8));
                    }
                }

                if (m % 3 != 0)
                {
                    input = input.AsSpan(0, random.Next(input.Length + 1)).ToArray();
                }

                Ret oracle = StreamDecode(input, Concatenated, out byte[] expected);
                (XzError error, byte[] content) = Decode(decoder, input, random);
                Assert.True(XzVerdict.Kind(error) == oracle, $"seed {seed}, trial {trial}, case {m}: liblzma says {oracle}, the decoder {error}");
                if (error == XzError.None)
                {
                    Assert.True(expected.AsSpan().SequenceEqual(content), $"seed {seed}, trial {trial}, case {m}: the content differs");
                }
            }
        }
    }

    /// <summary>
    /// Files of many blocks with both sizes, a stream without sizes after them, decoded on several
    /// threads in pieces of every size into destinations of every size, and through the stream.
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(16)]
    public void BlocksDecodeOnSeveralThreads(int degree)
    {
        var random = new Random(9100 + degree);
        var options = new XzDecompressionOptions { MaxDegreeOfParallelism = degree };
        var decoder = new XzDecoder(options);
        for (int trial = 0; trial < 4; trial++)
        {
            byte[] data = Shapes.Make(random, random.Next(200_000, 1_500_000), random.Next(Shapes.Count));
            var encoder = new XzEncoder(new XzCompressionOptions { Preset = random.Next(3), BlockSize = random.Next(10_000, 200_000), MaxDegreeOfParallelism = 4 });
            byte[] file = XzEncoderTests.Encode(encoder, data, [data.Length], 0, random);
            byte[] tail = Shapes.Make(random, random.Next(1, 50_000), 2);
            file = XzSamples.Concatenate(random, file, XzSamples.Encode(tail, 0, Check.Crc32, 0, 0, XzSamples.Layout.OneShot, random));
            byte[] expected = [.. data, .. tail];

            for (int round = 0; round < 3; round++)
            {
                (XzError error, byte[] content) = Decode(decoder, file, random);
                Assert.Equal(XzError.None, error);
                Assert.True(expected.AsSpan().SequenceEqual(content), $"degree {degree}, trial {trial}, round {round}: the content differs");
            }

            using var xz = new XzStream(new MemoryStream(file), options);
            var read = new MemoryStream();
            xz.CopyTo(read);
            Assert.True(expected.AsSpan().SequenceEqual(read.ToArray()), $"degree {degree}, trial {trial}: the stream's content differs");
        }
    }

    /// <summary>Each of xz-utils' <c>.xz</c> test files gets liblzma's verdict, a byte at a time.</summary>
    [Theory]
    [MemberData(nameof(XzDecompressorTests.TestFiles), MemberType = typeof(XzDecompressorTests))]
    public void TestFilesAsLiblzmaAByteAtATime(string name)
    {
        TestData.Require(name);
        byte[] file = TestData.Read(name);
        Ret oracle = StreamDecode(file, Concatenated, out byte[] expected);
        var decoder = new XzDecoder();
        var content = new List<byte>();
        Span<byte> one = stackalloc byte[1];
        XzError error = XzError.None;
        int position = 0;
        while (true)
        {
            OperationStatus status = decoder.Decompress(file.AsSpan(position, Math.Min(1, file.Length - position)), one, out int consumed, out int written);
            position += consumed;
            content.AddRange(one[..written].ToArray());
            if (status == OperationStatus.InvalidData)
            {
                error = decoder.LastError;
                break;
            }

            if (position == file.Length && status != OperationStatus.DestinationTooSmall)
            {
                error = decoder.EndOfInput();
                break;
            }
        }

        Assert.True(XzVerdict.Kind(error) == oracle, $"liblzma says {oracle}, the decoder {error}");
        if (error == XzError.None)
        {
            Assert.True(expected.AsSpan().SequenceEqual(content.ToArray()));
        }
    }

    [Fact]
    public void ADictionaryOverTheLimitIsRefused()
    {
        var random = new Random(11);
        byte[] data = Shapes.Make(random, 10_000, 2);
        OptionsLzma options = Preset(6);
        options.DictSize = 3 << 20;
        byte[] file = StreamEncode(data, options, Check.Crc64);
        byte[] output = new byte[data.Length];

        var strict = new XzDecoder(new XzDecompressionOptions { MaxDictionarySize = 2 << 20 });
        Assert.Equal(OperationStatus.InvalidData, strict.Decompress(file, output, out _, out _));
        Assert.Equal(XzError.DictionaryTooLarge, strict.LastError);
        Assert.Equal(Ret.MemlimitError, StreamDecode(file, Concatenated, out _, memlimit: 1 << 20));

        var enough = new XzDecoder(new XzDecompressionOptions { MaxDictionarySize = 3 << 20 });
        Assert.Equal(OperationStatus.Done, enough.Decompress(file, output, out _, out int written));
        Assert.Equal(data.Length, written);
        Assert.Throws<ArgumentOutOfRangeException>(() => new XzDecompressionOptions { MaxDictionarySize = (1L << 30) + 1 });
    }

    [Fact]
    public void TheStreamReadsEveryStreamAndRefusesTheRest()
    {
        var random = new Random(13);
        byte[] a = Shapes.Make(random, 300_000, 2);
        byte[] b = Shapes.Make(random, 70_000, 8);
        byte[] file = XzSamples.Concatenate(
            random,
            XzSamples.Encode(a, 1, Check.Crc64, 0, 0, XzSamples.Layout.Blocks, random),
            XzSamples.Encode(b, 6, Check.Sha256, FilterId.Arm64, 0, XzSamples.Layout.OneShot, random));
        byte[] expected = [.. a, .. b];

        using (var xz = new XzStream(new MemoryStream(file), CompressionMode.Decompress))
        {
            var output = new MemoryStream();
            xz.CopyTo(output, 777);
            Assert.True(expected.AsSpan().SequenceEqual(output.ToArray()));
            Assert.Equal(0, xz.Read(new byte[10]));
        }

        Assert.Throws<InvalidDataException>(() => ReadAll(file.AsSpan(0, file.Length - 1).ToArray()));
        Assert.Throws<InvalidDataException>(() => ReadAll([.. file, 1]));
        Assert.Throws<InvalidDataException>(() => ReadAll([.. file, 0, 0]));
        Assert.Throws<InvalidDataException>(() => ReadAll(file[..1]));

        // Nothing at all reads as empty, as .NET's streams read it; the xz program refuses it.
        Assert.Empty(ReadAll([]));
        Assert.Equal(expected.Length, ReadAll([.. file, 0, 0, 0, 0]).Length);

    }

    [Fact]
    public void TheStreamReadsByteByByte()
    {
        var random = new Random(23);
        byte[] data = Shapes.Make(random, 20_000, 2);
        byte[] file = XzSamples.Encode(data, 1, Check.Crc32, 0, 0, XzSamples.Layout.OneShot, random);
        using var xz = new XzStream(new MemoryStream(file), CompressionMode.Decompress);
        byte[] content = new byte[data.Length];
        for (int i = 0; i < content.Length; i++)
        {
            int value = xz.ReadByte();
            Assert.InRange(value, 0, 255);
            content[i] = (byte)value;
        }

        Assert.True(data.AsSpan().SequenceEqual(content));
        Assert.Equal(-1, xz.ReadByte());
    }

    [Fact]
    public async Task TheStreamReadsAsynchronously()
    {
        var random = new Random(17);
        byte[] data = Shapes.Make(random, 500_000, 5);
        byte[] file = XzSamples.Encode(data, 3, Check.Crc32, FilterId.Delta, 3, XzSamples.Layout.Flushed, random);
        await using var xz = new XzStream(new MemoryStream(file), new XzDecompressionOptions());
        var output = new MemoryStream();
        await xz.CopyToAsync(output, 4096, TestContext.Current.CancellationToken);
        Assert.True(data.AsSpan().SequenceEqual(output.ToArray()));
    }

    [Fact]
    public void AWarmDecoderAllocatesNothing()
    {
        var random = new Random(19);
        byte[] data = Shapes.Make(random, 1_000_000, 2);
        byte[][] files =
        [
            XzSamples.Encode(data, 6, Check.Crc64, 0, 0, XzSamples.Layout.OneShot, random),
            XzSamples.Encode(data, 1, Check.Sha256, FilterId.X86, 0, XzSamples.Layout.Blocks, random),
            XzSamples.Encode(data, 3, Check.Crc32, FilterId.Delta, 4, XzSamples.Layout.Flushed, random),
        ];
        var decoder = new XzDecoder();
        byte[] output = new byte[10_000];
        int failures = 0;

        // Whole files into a small destination, then in pieces of 7,777 bytes. No assertion in the
        // loop: xUnit's allocate. The fewest bytes over a few rounds: the JIT's tiering allocates in
        // the first ones.
        long allocated = long.MaxValue;
        for (int round = 0; round < 6; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            foreach (byte[] file in files)
            {
                decoder.Reset();
                int position = 0;
                OperationStatus status;
                do
                {
                    int piece = round % 2 == 0 ? file.Length - position : Math.Min(7777, file.Length - position);
                    status = decoder.Decompress(file.AsSpan(position, piece), output, out int consumed, out _);
                    position += consumed;
                }
                while (status is OperationStatus.DestinationTooSmall or OperationStatus.NeedMoreData && position <= file.Length && !(status == OperationStatus.NeedMoreData && position == file.Length));

                if (status != OperationStatus.Done)
                {
                    failures++;
                }
            }

            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, failures);
        Assert.True(TestBuild.Debug || allocated == 0, $"{allocated} bytes allocated");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ACorruptedFileIsReadOrRefusedWithoutTouchingPastEitherEnd(int seed)
    {
        var random = new Random(seed * 99991);
        using var source = new GuardedBuffer(1 << 20);
        using var destination = new GuardedBuffer(1 << 17);
        var decoder = new XzDecoder();
        for (int trial = 0; trial < 120; trial++)
        {
            ulong filter = XzSamples.Filters[random.Next(XzSamples.Filters.Length)];
            int length = random.Next(4) == 0 ? random.Next(200) : random.Next(300_000);
            byte[] data = Shapes.Make(random, length, filter == 0 ? random.Next(Shapes.Count) : 8);
            byte[] file = XzSamples.Encode(data, random.Next(4), XzSamples.Checks[random.Next(4)], filter, XzSamples.Option(filter, random), (XzSamples.Layout)random.Next(4), random);
            for (int e = random.Next(0, 3); e > 0; e--)
            {
                file[random.Next(file.Length)] ^= (byte)(1 << random.Next(8));
            }

            decoder.Reset();
            int position = 0;
            for (int call = 0; call < 1_000_000; call++)
            {
                int piece = Math.Min(file.Length - position, random.Next(3) == 0 ? random.Next(1, 20) : random.Next(1, 100_000));
                int room = random.Next(3) == 0 ? random.Next(0, 20) : random.Next(0, destination.Capacity);
                bool atEnd = random.Next(2) == 0;
                Span<byte> src = atEnd ? source.AtEnd(piece) : source.AtStart(piece);
                file.AsSpan(position, piece).CopyTo(src);
                Span<byte> dst = atEnd ? destination.AtEnd(room) : destination.AtStart(room);
                OperationStatus status = decoder.Decompress(src, dst, out int consumed, out int written);
                Assert.InRange(consumed, 0, piece);
                Assert.InRange(written, 0, room);
                position += consumed;
                if (status == OperationStatus.InvalidData || (position == file.Length && status != OperationStatus.DestinationTooSmall))
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// <paramref name="file"/> through <paramref name="decoder"/>, reset first, in pieces of random
    /// sizes into destinations of random sizes; at the end, the verdict of its end of input.
    /// </summary>
    internal static (XzError Error, byte[] Content) Decode(XzDecoder decoder, byte[] file, Random random)
    {
        decoder.Reset();
        var content = new MemoryStream();
        byte[] output = new byte[1 << 17];
        int position = 0;
        while (true)
        {
            int piece = Math.Min(file.Length - position, random.Next(4) switch { 0 => 1, 1 => random.Next(1, 30), 2 => random.Next(1, 70_000), _ => file.Length });
            int room = random.Next(4) switch { 0 => 1, 1 => random.Next(0, 100), 2 => random.Next(0, 70_000), _ => output.Length };
            OperationStatus status = decoder.Decompress(file.AsSpan(position, piece), output.AsSpan(0, room), out int consumed, out int written);
            Assert.InRange(consumed, 0, piece);
            Assert.InRange(written, 0, room);
            if (status == OperationStatus.NeedMoreData)
            {
                Assert.Equal(piece, consumed);
            }

            if (status == OperationStatus.DestinationTooSmall)
            {
                Assert.Equal(room, written);
            }

            position += consumed;
            content.Write(output, 0, written);
            if (status == OperationStatus.InvalidData)
            {
                return (decoder.LastError, content.ToArray());
            }

            if (position == file.Length && status is OperationStatus.Done or OperationStatus.NeedMoreData)
            {
                // Another call with nothing changes nothing: the end of input decides.
                return (decoder.EndOfInput(), content.ToArray());
            }
        }
    }

    private static byte[] ReadAll(byte[] file)
    {
        using var xz = new XzStream(new MemoryStream(file), CompressionMode.Decompress);
        var output = new MemoryStream();
        xz.CopyTo(output);
        return output.ToArray();
    }
}
