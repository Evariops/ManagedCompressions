using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary><see cref="XzEncoder"/> and <see cref="XzStream"/> against liblzma's <c>lzma_stream_encoder</c>, given the same calls.</summary>
public sealed class XzEncoderTests
{
    public static TheoryData<int, int, int, int> Cases()
    {
        var rows = new TheoryData<int, int, int, int>();
        for (int f = 0; f < XzSamples.Filters.Length; f++)
        {
            for (int between = 0; between < 3; between++)
            {
                // Filter, action between pieces (run, sync flush, full flush), preset, check.
                rows.Add(f, between, (f + (between * 3)) % 10, (f + between) % 4);
            }
        }

        return rows;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public unsafe void WritesLiblzmasStreams(int filterIndex, int between, int preset, int checkIndex)
    {
        var random = new Random((filterIndex * 100) + (between * 10) + preset);
        ulong filter = XzSamples.Filters[filterIndex];
        if (between == 1 && filter is not (0 or FilterId.Delta))
        {
            // liblzma refuses LZMA_SYNC_FLUSH with a branch filter.
            between = 2;
        }

        Check check = XzSamples.Checks[checkIndex];
        uint option = XzSamples.Option(filter, random);
        byte[] data = Shapes.Make(random, random.Next(100_000, 600_000), filter == 0 ? random.Next(Shapes.Count) : 8);
        int[] steps = XzSamples.Steps(random, data.Length);
        var action = (NativeLzma.Action)between;

        OptionsLzma native = Preset((uint)preset);
        native.DictSize = Math.Min(native.DictSize, 1u << 22);
        BcjOptions bcj = new() { StartOffset = option };
        DeltaOptions delta = new() { Type = 0, Dist = option };
        Filter[] chain = filter == 0 ? [] : [new Filter { Id = filter, Options = filter == FilterId.Delta ? &delta : option == 0 ? null : &bcj }];
        byte[] expected = StreamEncodeInSteps(data, native, check, steps, action, chain);

        var options = new XzCompressionOptions { Check = (XzCheck)check, Lzma2 = LzmaOptions.FromPreset(preset) };
        options.Lzma2.DictionarySize = (int)native.DictSize;
        if (filter != 0)
        {
            options.Filters.Add(Managed(filter, option));
        }

        var encoder = new XzEncoder(options);
        for (int round = 0; round < 2; round++)
        {
            byte[] actual = Encode(encoder, data, steps, between, random);
            Lzma2EncoderTests.AssertSame(expected, actual, $"round {round}");
        }
    }

    [Fact]
    public void TheStreamWritesLiblzmasBytes()
    {
        var random = new Random(31);
        byte[] data = Shapes.Make(random, 1_500_000, 2);
        byte[] expected = StreamEncodeInSteps(data, Preset(6), Check.Crc64, [], NativeLzma.Action.Run);
        var output = new MemoryStream();
        using (var xz = new XzStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            for (int pos = 0; pos < data.Length;)
            {
                int piece = Math.Min(data.Length - pos, random.Next(1, 100_000));
                xz.Write(data, pos, piece);
                pos += piece;
            }
        }

        Lzma2EncoderTests.AssertSame(expected, output.ToArray(), "XzStream");
        using var back = new XzStream(new MemoryStream(output.ToArray()), CompressionMode.Decompress);
        var content = new MemoryStream();
        back.CopyTo(content);
        Assert.True(data.AsSpan().SequenceEqual(content.ToArray()));
    }

    [Fact]
    public async Task TheStreamWritesAsynchronously()
    {
        var random = new Random(37);
        byte[] data = Shapes.Make(random, 400_000, 5);
        var output = new MemoryStream();
        await using (var xz = new XzStream(output, new XzCompressionOptions { Preset = 1, Check = XzCheck.Sha256 }, leaveOpen: true))
        {
            await xz.WriteAsync(data.AsMemory(0, 100_000), TestContext.Current.CancellationToken);
            await xz.FlushAsync(TestContext.Current.CancellationToken);
            await xz.WriteAsync(data.AsMemory(100_000), TestContext.Current.CancellationToken);
        }

        byte[] back = new byte[data.Length];
        Assert.Equal(OperationStatus.Done, new XzDecompressor().Decompress(output.ToArray(), back, out _, out _));
        Assert.True(data.AsSpan().SequenceEqual(back));
    }

    [Fact]
    public async Task TheStreamWritesNothingEmpty()
    {
        // The encoder hands out nothing until a chunk is whole: a write that brings no output reaches
        // nothing, which a network or encrypting stream would otherwise pay for.
        var random = new Random(43);
        byte[] data = Shapes.Make(random, 600_000, 2);
        foreach (bool asynchronous in (bool[])[false, true])
        {
            var output = new RecordingStream();
            var xz = new XzStream(output, CompressionLevel.Fastest, leaveOpen: true);
            int pieces = 0;
            for (int pos = 0; pos < data.Length; pos += 4096, pieces++)
            {
                int piece = Math.Min(4096, data.Length - pos);
                if (asynchronous)
                {
                    await xz.WriteAsync(data.AsMemory(pos, piece), TestContext.Current.CancellationToken);
                }
                else
                {
                    xz.Write(data, pos, piece);
                }
            }

            if (asynchronous)
            {
                await xz.FlushAsync(TestContext.Current.CancellationToken);
                await xz.FlushAsync(TestContext.Current.CancellationToken);
                await xz.DisposeAsync();
            }
            else
            {
                xz.Flush();
                xz.Flush();
                xz.Dispose();
            }

            Assert.DoesNotContain(0, output.Writes);
            Assert.True(output.Writes.Count < pieces / 4, $"{output.Writes.Count} writes for {pieces} pieces");
            byte[] back = new byte[data.Length];
            Assert.Equal(OperationStatus.Done, new XzDecompressor().Decompress(output.Content, back, out _, out _));
            Assert.True(data.AsSpan().SequenceEqual(back));
        }
    }

    [Fact]
    public void AWarmEncoderAllocatesNothing()
    {
        var random = new Random(41);
        byte[] data = Shapes.Make(random, 300_000, 2);
        var encoder = new XzEncoder(new XzCompressionOptions { Preset = 4, Filters = { XzFilter.X86() } });
        byte[] output = new byte[10_000];
        long allocated = long.MaxValue;
        int failures = 0;
        for (int round = 0; round < 4; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            int pos = 0;
            OperationStatus status;
            do
            {
                status = encoder.Compress(data.AsSpan(pos), output, out int consumed, out _, isFinalBlock: true);
                pos += consumed;
            }
            while (status == OperationStatus.DestinationTooSmall);

            failures += status == OperationStatus.Done ? 0 : 1;
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, failures);
        Assert.True(TestBuild.Debug || allocated == 0, $"{allocated} bytes allocated");
    }

    internal static XzFilter Managed(ulong filter, uint option) => filter switch
    {
        FilterId.Delta => XzFilter.Delta((int)option),
        FilterId.X86 => XzFilter.X86(option),
        FilterId.PowerPC => XzFilter.PowerPC(option),
        FilterId.IA64 => XzFilter.IA64(option),
        FilterId.Arm => XzFilter.Arm(option),
        FilterId.ArmThumb => XzFilter.ArmThumb(option),
        FilterId.Sparc => XzFilter.Sparc(option),
        FilterId.Arm64 => XzFilter.Arm64(option),
        _ => XzFilter.RiscV(option),
    };

    /// <summary>The pieces, each followed by the action between them, then the rest with the end, into destinations of random sizes.</summary>
    internal static byte[] Encode(XzEncoder encoder, byte[] data, int[] steps, int between, Random random)
    {
        var output = new MemoryStream();
        byte[] buffer = new byte[1 << 17];
        int pos = 0;
        foreach (int step in steps)
        {
            int end = pos + step;
            while (pos < end)
            {
                int room = Room(random, buffer.Length);
                OperationStatus status = encoder.Compress(data.AsSpan(pos, end - pos), buffer.AsSpan(0, room), out int consumed, out int written, isFinalBlock: false);
                pos += consumed;
                output.Write(buffer, 0, written);
                Assert.True(status == OperationStatus.Done || written == room);
            }

            if (between != 0)
            {
                OperationStatus status;
                do
                {
                    int room = Room(random, buffer.Length);
                    status = between == 1 ? encoder.Flush(buffer.AsSpan(0, room), out int written) : encoder.FlushBlock(buffer.AsSpan(0, room), out written);
                    output.Write(buffer, 0, written);
                }
                while (status == OperationStatus.DestinationTooSmall);
            }
        }

        while (true)
        {
            int room = Room(random, buffer.Length);
            OperationStatus status = encoder.Compress(data.AsSpan(pos), buffer.AsSpan(0, room), out int consumed, out int written, isFinalBlock: true);
            pos += consumed;
            output.Write(buffer, 0, written);
            if (status == OperationStatus.Done)
            {
                return output.ToArray();
            }
        }
    }

    private static int Room(Random random, int max) => random.Next(4) switch { 0 => 1, 1 => random.Next(1, 100), 2 => random.Next(1, 70_000), _ => max };
}
