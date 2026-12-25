using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary><see cref="LzmaRawEncoder"/> and <see cref="LzmaRawDecoder"/> against liblzma's <c>lzma_raw_encoder</c> and <c>lzma_raw_decoder</c>.</summary>
public sealed class LzmaRawTests
{
    /// <summary>Format (0 LZMA1, 1 LZMA2), preset, end marker, action between pieces (run, sync flush).</summary>
    public static TheoryData<int, int, bool, int> EncoderCases()
    {
        var rows = new TheoryData<int, int, bool, int>();
        for (int preset = 0; preset <= 9; preset++)
        {
            rows.Add(0, preset, preset % 2 == 0, 0);
            rows.Add(1, preset, true, preset % 2);
        }

        return rows;
    }

    [Theory]
    [MemberData(nameof(EncoderCases))]
    public void EncodersWriteLiblzmasBytes(int format, int preset, bool endMarker, int between)
    {
        var random = new Random((format * 100) + (preset * 10) + between);
        byte[] data = Shapes.Make(random, random.Next(1, 400_000), random.Next(Shapes.Count));
        OptionsLzma native = Preset((uint)preset);
        native.DictSize = Math.Min(native.DictSize, 1u << 20);
        var options = LzmaOptions.FromPreset(preset);
        options.DictionarySize = (int)native.DictSize;
        int[] steps = XzSamples.Steps(random, data.Length);
        byte[] expected = RawEncodeInSteps(data, native, format == 1, endMarker, steps, between == 1 ? NativeLzma.Action.SyncFlush : NativeLzma.Action.Run);

        var encoder = new LzmaRawEncoder((LzmaRawFormat)format, options, endMarker);
        byte[] properties = format == 0
            ? [(byte)((((native.Pb * 5) + native.Lp) * 9) + native.Lc), .. BitConverter.GetBytes(native.DictSize)]
            : [Xz.Internal.Lzma2Encoder.PropertiesByte(native.DictSize)];
        Assert.Equal(properties, encoder.Properties.ToArray());
        for (int round = 0; round < 2; round++)
        {
            Lzma2EncoderTests.AssertSame(expected, Encode(encoder, data, steps, between, random), $"round {round}");
        }
    }

    /// <summary>Raw data cut short, corrupted, followed by other bytes, in pieces: liblzma's verdicts, and nothing taken past the end.</summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    public void DecodersGiveLiblzmasVerdicts(int format, int seed)
    {
        var random = new Random((format * 1000) + seed);
        bool lzma2 = format == 1;
        for (int trial = 0; trial < 40; trial++)
        {
            int length = random.Next(3) == 0 ? random.Next(300) : random.Next(150_000);
            byte[] data = Shapes.Make(random, length, random.Next(Shapes.Count));
            OptionsLzma native = Preset((uint)random.Next(7));
            native.DictSize = 1u << random.Next(12, 21);
            bool endMarker = lzma2 || random.Next(2) == 0;
            byte[] raw = RawEncodeInSteps(data, native, lzma2, endMarker, []);
            byte[] properties = lzma2
                ? [Xz.Internal.Lzma2Encoder.PropertiesByte(native.DictSize)]
                : [(byte)((((native.Pb * 5) + native.Lp) * 9) + native.Lc), .. BitConverter.GetBytes(native.DictSize)];
            for (int m = 0; m < 8; m++)
            {
                byte[] input = (byte[])raw.Clone();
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
                    input = [.. input, .. Shapes.Make(random, random.Next(1, 40), 0)];
                }

                // LZMA1 with its size known (the marker then allowed) or unknown (the marker required).
                long size = !lzma2 && (!endMarker || random.Next(2) == 0) ? length + (m >= 6 ? random.Next(-2, 3) : 0) : -1;
                size = Math.Max(size, -1);
                Ret ret = RawDecodeWhole(input, native, lzma2, size < 0 ? ulong.MaxValue : (ulong)size, out byte[] content, out int leftover);
                var decoder = new LzmaRawDecoder((LzmaRawFormat)format, properties, size);
                (OperationStatus status, byte[] actual, int consumed) = Decode(decoder, input, random);
                XzError error = status == OperationStatus.Done ? XzError.None : status == OperationStatus.NeedMoreData ? decoder.EndOfInput() : decoder.LastError;
                string because = $"format {format}, seed {seed}, trial {trial}, case {m}, size {size}: liblzma says {ret} ({leftover} left), the decoder {status} ({error})";
                bool same = ret switch
                {
                    Ret.StreamEnd => error == XzError.None && consumed == input.Length - leftover,
                    Ret.BufError => error == XzError.Truncated,
                    _ => XzVerdict.Kind(error) == ret,
                };
                Assert.True(same, because);
                if (error == XzError.None)
                {
                    Assert.True(content.AsSpan().SequenceEqual(actual), because);
                }
            }
        }
    }

    [Fact]
    public void PropertiesAreChecked()
    {
        Assert.Throws<ArgumentException>(() => new LzmaRawDecoder(LzmaRawFormat.Lzma1, [0x5D, 0, 0, 1]));
        Assert.Throws<ArgumentException>(() => new LzmaRawDecoder(LzmaRawFormat.Lzma1, [13, 0, 0, 1, 0]));
        Assert.Throws<ArgumentException>(() => new LzmaRawDecoder(LzmaRawFormat.Lzma2, [41]));
        Assert.Throws<ArgumentException>(() => new LzmaRawDecoder(LzmaRawFormat.Lzma2, [16], 100));
        Assert.Throws<NotSupportedException>(() => new LzmaRawEncoder(LzmaRawFormat.Lzma1, new LzmaOptions()).Flush(new byte[10], out _));
        var decoder = new LzmaRawDecoder(LzmaRawFormat.Lzma2, [40], options: new XzDecompressionOptions { MaxDictionarySize = 1 << 20 });
        Assert.Equal(OperationStatus.InvalidData, decoder.Decompress([0], new byte[10], out _, out _));
        Assert.Equal(XzError.DictionaryTooLarge, decoder.LastError);
    }

    /// <summary>The range decoder's first byte, not zero, is refused as soon as it comes, as <c>rc_read_init</c> refuses it.</summary>
    [Fact]
    public void TheRangeDecodersFirstByteIsCheckedAtOnce()
    {
        foreach (long size in (long[])[-1, 0, 100])
        {
            var decoder = new LzmaRawDecoder(LzmaRawFormat.Lzma1, [0x5D, 0, 0, 1, 0], size);
            Assert.Equal(OperationStatus.InvalidData, decoder.Decompress([0xF4, 0x00], new byte[10], out _, out _));
            Assert.Equal(XzError.CorruptData, decoder.LastError);
            Assert.Equal(Ret.DataError, RawDecodeWhole([0xF4, 0x00], Preset(6), false, size < 0 ? ulong.MaxValue : (ulong)size, out _, out _));
        }
    }

    /// <summary>The pieces, each followed by the action, then the rest with the end, into destinations of random sizes.</summary>
    internal static byte[] Encode(LzmaRawEncoder encoder, byte[] data, int[] steps, int between, Random random)
    {
        var output = new MemoryStream();
        byte[] buffer = new byte[1 << 17];
        int pos = 0;
        foreach (int step in steps)
        {
            int end = pos + step;
            while (pos < end)
            {
                encoder.Compress(data.AsSpan(pos, end - pos), buffer.AsSpan(0, Room(random, buffer.Length)), out int consumed, out int written, isFinalBlock: false);
                pos += consumed;
                output.Write(buffer, 0, written);
            }

            if (between == 1)
            {
                OperationStatus status;
                do
                {
                    status = encoder.Flush(buffer.AsSpan(0, Room(random, buffer.Length)), out int written);
                    output.Write(buffer, 0, written);
                }
                while (status == OperationStatus.DestinationTooSmall);
            }
        }

        while (true)
        {
            OperationStatus status = encoder.Compress(data.AsSpan(pos), buffer.AsSpan(0, Room(random, buffer.Length)), out int consumed, out int written, isFinalBlock: true);
            pos += consumed;
            output.Write(buffer, 0, written);
            if (status == OperationStatus.Done)
            {
                return output.ToArray();
            }
        }
    }

    /// <summary>The input in pieces of random sizes into destinations of random sizes: the last status, the content, the bytes taken.</summary>
    private static (OperationStatus Status, byte[] Content, int Consumed) Decode(LzmaRawDecoder decoder, byte[] input, Random random)
    {
        var content = new MemoryStream();
        byte[] buffer = new byte[1 << 17];
        int pos = 0;
        int idle = 0;
        while (true)
        {
            int piece = Math.Min(input.Length - pos, random.Next(4) switch { 0 => 1, 1 => random.Next(1, 30), 2 => random.Next(1, 70_000), _ => input.Length });
            int room = Room(random, buffer.Length);
            OperationStatus status = decoder.Decompress(input.AsSpan(pos, piece), buffer.AsSpan(0, room), out int consumed, out int written);
            Assert.True(consumed <= piece && written <= room);
            pos += consumed;
            content.Write(buffer, 0, written);
            idle = consumed == 0 && written == 0 ? idle + 1 : 0;
            Assert.True(idle < 100, $"no progress: {status} at {pos} of {input.Length}");
            if (status is OperationStatus.Done or OperationStatus.InvalidData || (status == OperationStatus.NeedMoreData && pos == input.Length))
            {
                return (status, content.ToArray(), pos);
            }
        }
    }

    private static int Room(Random random, int max) => random.Next(4) switch { 0 => 1, 1 => random.Next(1, 300), 2 => random.Next(1, 70_000), _ => max };
}
