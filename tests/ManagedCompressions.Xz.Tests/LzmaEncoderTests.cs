using System;
using System.Buffers;
using System.IO;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary><see cref="LzmaEncoder"/> against liblzma's <c>lzma_alone_encoder</c>, given the same pieces, byte for byte.</summary>
public sealed class LzmaEncoderTests
{
    /// <summary>Every preset, extreme or not, contents from empty to past a few MiB, in pieces or at once.</summary>
    public static TheoryData<int, bool, int, int> Cases()
    {
        var rows = new TheoryData<int, bool, int, int>();
        int[] lengths = [0, 1, 70_000, 1_200_000];
        for (int preset = 0; preset <= 9; preset++)
        {
            for (int e = 0; e < 2; e++)
            {
                int turn = (preset * 2) + e;
                rows.Add(preset, e == 1, lengths[turn % lengths.Length], turn % Shapes.Count);
            }
        }

        return rows;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void WritesLiblzmasFiles(int preset, bool extreme, int length, int shape)
    {
        var random = new Random((preset * 10) + length);
        byte[] data = Shapes.Make(random, length, shape);
        OptionsLzma native = Preset((uint)preset | (extreme ? PresetExtreme : 0));
        native.DictSize = Math.Min(native.DictSize, 1u << 22);
        var options = LzmaOptions.FromPreset(preset, extreme);
        options.DictionarySize = (int)native.DictSize;
        int[] steps = XzSamples.Steps(random, data.Length);
        byte[] expected = AloneEncode(data, native, steps);
        var encoder = new LzmaEncoder(options);
        for (int round = 0; round < 2; round++)
        {
            Lzma2EncoderTests.AssertSame(expected, Encode(encoder, data, steps, random), $"round {round}");
        }
    }

    [Fact]
    public void OptionsOffThePresetsWriteLiblzmasBytes()
    {
        var random = new Random(71);
        byte[] data = Shapes.Make(random, 400_000, 7);
        foreach ((int lc, int lp, int pb, int dict) in ((int, int, int, int)[])[(0, 0, 0, 4096), (4, 0, 4, 5000), (1, 3, 1, 70_000), (0, 4, 2, 3 << 20)])
        {
            OptionsLzma native = Preset(5);
            native.Lc = (uint)lc;
            native.Lp = (uint)lp;
            native.Pb = (uint)pb;
            native.DictSize = (uint)dict;
            var options = LzmaOptions.FromPreset(5);
            options.LiteralContextBits = lc;
            options.LiteralPositionBits = lp;
            options.PositionBits = pb;
            options.DictionarySize = dict;
            Lzma2EncoderTests.AssertSame(AloneEncode(data, native), Encode(new LzmaEncoder(options), data, [], random), $"lc {lc} lp {lp} pb {pb}, {dict}");
        }
    }

    [Fact]
    public void AWarmEncoderAllocatesNothing()
    {
        byte[] data = Shapes.Make(new Random(73), 300_000, 2);
        var encoder = new LzmaEncoder(LzmaOptions.FromPreset(4));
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

    /// <summary>The pieces, then the rest with the end, into destinations of random sizes.</summary>
    internal static byte[] Encode(LzmaEncoder encoder, byte[] data, int[] steps, Random random)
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
