using System;
using System.Buffers;
using System.Linq;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary><see cref="LzmaDecompressor"/> against liblzma's <c>lzma_alone_decoder</c>, and the <c>xz</c> program's refusal of trailing data.</summary>
public sealed class LzmaDecompressorTests
{
    /// <summary>How a test file ends its LZMA data.</summary>
    public enum Ending
    {
        /// <summary><c>lzma_alone_encoder</c>'s: an unknown size and the end of payload marker.</summary>
        Marker,

        /// <summary>The size in the header and the marker after it, which liblzma accepts.</summary>
        SizeAndMarker,

        /// <summary>The size in the header and no marker.</summary>
        Size,
    }

    /// <summary>A <c>.lzma</c> file of <paramref name="data"/> at <paramref name="preset"/>, ended as <paramref name="ending"/> says.</summary>
    internal static byte[] Encode(byte[] data, int preset, Ending ending, uint dictionary = 1 << 20)
    {
        OptionsLzma options = Preset((uint)preset);
        options.DictSize = Math.Min(options.DictSize, dictionary);
        if (ending == Ending.Marker)
        {
            return AloneEncode(data, options);
        }

        byte[] header = AloneHeader(options, options.DictSize, (ulong)data.Length);
        return [.. header, .. RawLzma1Encode(data, options, ending == Ending.SizeAndMarker)];
    }


    public static TheoryData<int, int, int> Cases()
    {
        var rows = new TheoryData<int, int, int>();
        for (int preset = 0; preset <= 9; preset++)
        {
            for (int ending = 0; ending < 3; ending++)
            {
                rows.Add(preset, ending, (preset + ending) % Shapes.Count);
            }
        }

        return rows;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void DecodesLiblzmasFiles(int preset, int ending, int shape)
    {
        var random = new Random((preset * 10) + ending);
        var decompressor = new LzmaDecompressor();
        foreach (int length in (int[])[0, 1, 5_000, 300_000])
        {
            byte[] data = Shapes.Make(random, length, shape);
            byte[] file = Encode(data, preset, (Ending)ending);
            string because = $"preset {preset}, {(Ending)ending}, {length} bytes";
            Assert.Equal(Ret.StreamEnd, AloneDecode(file, out byte[] content, out int leftover));
            Assert.Equal(0, leftover);
            Assert.True(data.AsSpan().SequenceEqual(content), because);

            byte[] output = new byte[length + 10];
            Assert.Equal(OperationStatus.Done, decompressor.Decompress(file, output, out int consumed, out int written));
            Assert.Equal((file.Length, length), (consumed, written));
            Assert.True(data.AsSpan().SequenceEqual(output.AsSpan(0, written)), because);
            Assert.Equal(OperationStatus.Done, decompressor.Decompress(file, output.AsSpan(0, length), out _, out _));
            if (length > 0)
            {
                Assert.Equal(OperationStatus.DestinationTooSmall, decompressor.Decompress(file, output.AsSpan(0, length - 1), out consumed, out written));
                Assert.Equal((0, 0), (consumed, written));
            }

            // Data after the file: the xz program refuses it.
            Assert.Equal(OperationStatus.InvalidData, decompressor.Decompress([.. file, 0], output, out _, out _));
            Assert.Equal(XzError.TrailingData, decompressor.LastError);
            Assert.Equal(ending != (int)Ending.Marker, LzmaDecompressor.TryGetUncompressedLength(file, out long declared));
            Assert.Equal(ending != (int)Ending.Marker ? length : 0, declared);
        }
    }

    /// <summary>Files cut short, corrupted, with a header that lies, into destinations of any size: liblzma's verdicts.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void CutAndCorruptedAsLiblzma(int seed)
    {
        var random = new Random(seed * 7907);
        var decompressor = new LzmaDecompressor();
        for (int trial = 0; trial < 50; trial++)
        {
            int length = random.Next(3) == 0 ? random.Next(300) : random.Next(100_000);
            byte[] data = Shapes.Make(random, length, random.Next(Shapes.Count));
            byte[] file = Encode(data, random.Next(7), (Ending)random.Next(3), 1u << random.Next(12, 21));
            for (int m = 0; m < 12; m++)
            {
                byte[] input = (byte[])file.Clone();
                switch (m % 4)
                {
                    case 1:
                        for (int e = random.Next(1, 3); e > 0; e--)
                        {
                            input[random.Next(input.Length)] ^= (byte)(1 << random.Next(8));
                        }

                        break;
                    case 2:
                        input = input.AsSpan(0, random.Next(input.Length + 1)).ToArray();
                        break;
                    case 3:
                        // A declared size off by a little, or unknown, or a properties byte out of range.
                        ulong size = random.Next(4) == 0 ? ulong.MaxValue : (ulong)Math.Max(0, length + random.Next(-3, 4));
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(5), size);
                        if (random.Next(8) == 0)
                        {
                            input[0] = (byte)random.Next(220, 256);
                        }

                        break;
                }

                Ret ret = AloneDecode(input, out byte[] content, out int leftover);
                int room = m >= 6 ? random.Next(length + 2) : length + 100;
                XzError? expected = XzVerdict.Alone(ret, leftover, content, room);
                if (expected is null)
                {
                    continue;
                }

                OperationStatus status = decompressor.Decompress(input, new byte[room], out _, out _);
                Assert.True(expected == decompressor.LastError, $"seed {seed}, trial {trial}, case {m}, {room} bytes of room for {content.Length}: liblzma says {ret} ({leftover} left), the decompressor {status} ({decompressor.LastError})");
            }
        }
    }

    [Fact]
    public void AWarmDecompressorAllocatesNothing()
    {
        byte[] data = Shapes.Make(new Random(79), 200_000, 2);
        byte[] file = Encode(data, 6, Ending.Marker);
        var decompressor = new LzmaDecompressor();
        byte[] output = new byte[data.Length];
        long allocated = long.MaxValue;
        int failures = 0;
        for (int round = 0; round < 4; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            failures += decompressor.Decompress(file, output, out _, out _) == OperationStatus.Done ? 0 : 1;
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, failures);
        Assert.True(TestBuild.Debug || allocated == 0, $"{allocated} bytes allocated");
    }

    [Fact]
    public void TheHeadersFirstByteIsChecked()
    {
        var decompressor = new LzmaDecompressor();
        Assert.Equal(OperationStatus.InvalidData, decompressor.Decompress([225], new byte[10], out _, out _));
        Assert.Equal(XzError.NotLzma, decompressor.LastError);
        Assert.Equal(OperationStatus.InvalidData, decompressor.Decompress([13], new byte[10], out _, out _));   // lc 4, lp 1
        Assert.Equal(OperationStatus.NeedMoreData, decompressor.Decompress([0x5D, 0, 0], new byte[10], out _, out _));
        Assert.Equal(XzError.Truncated, decompressor.LastError);
        Assert.Equal(OperationStatus.NeedMoreData, decompressor.Decompress([], new byte[10], out _, out _));
    }
}
