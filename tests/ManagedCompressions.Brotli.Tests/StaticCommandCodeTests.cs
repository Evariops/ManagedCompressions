using System;
using System.Buffers;
using System.IO;
using ManagedCompressions.Brotli.Internal;
using ManagedCompressions.Brotli.Tests.Support;
using Xunit;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>
/// The command code brotli writes the same in every small meta-block of quality 2, which the decoder knows by
/// its bits rather than build its table (<c>StaticCommandCode</c>): the streams that have it decode as brotli
/// decodes them, whole, cut anywhere or changed, and next to meta-blocks that have codes of their own.
/// </summary>
public sealed unsafe class StaticCommandCodeTests
{
    [Fact]
    public void TheTableIsTheOneItsLengthsMake()
    {
        byte[] lengths = new byte[Prefix.NumCommandSymbols + 32];
        EncoderTables.StaticCommandCodeDepth.CopyTo(lengths);
        ushort[] count = new ushort[Huffman.MaxCodeLength + 1];
        foreach (byte length in EncoderTables.StaticCommandCodeDepth)
        {
            count[length]++;
        }

        ushort[] sorted = new ushort[Prefix.NumCommandSymbols];
        uint[] expected = new uint[Huffman.MaxTableSize(Prefix.NumCommandSymbols)];
        fixed (byte* l = lengths)
        fixed (ushort* c = count)
        fixed (ushort* s = sorted)
        fixed (uint* t = expected)
        {
            Huffman.SortSymbols(l, Prefix.NumCommandSymbols, c, s);
            int size = Huffman.BuildTable(t, StaticCommandCode.RootBits, s, c);
            Assert.True(expected.AsSpan(0, size).SequenceEqual(new ReadOnlySpan<uint>(StaticCommandCode.Table, size)));
        }
    }

    [Theory]
    [InlineData(120)]
    [InlineData(300)]
    [InlineData(900)]
    public void SmallStreamsWholeCutAndChanged(int size)
    {
        byte[] stream = NativeBrotli.Compress(Records(size, size), 2, 18);
        Assert.True(HasStaticCode(stream), "a stream without the code tests nothing");
        var decompressor = new BrotliDecompressor();
        using var input = new GuardedBuffer(1 << 14);
        Check(decompressor, input, stream, "whole");
        for (int length = 0; length < stream.Length; length++)
        {
            Check(decompressor, input, stream.AsSpan(0, length), $"cut at {length}");
        }

        for (int bit = 0; bit < Math.Min(stream.Length * 8, 1600); bit++)
        {
            byte[] changed = (byte[])stream.Clone();
            changed[bit >> 3] ^= (byte)(1 << (bit & 7));
            Check(decompressor, input, changed, $"bit {bit} changed");
        }
    }

    /// <summary>Small and large meta-blocks in one stream, the latter with codes of their own, by one call and byte by byte.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void MetaBlocksWithAndWithoutIt(int seed)
    {
        var random = new Random(seed);
        byte[] data = Records(200_000, seed);
        var compressed = new MemoryStream();
        using (var encoder = new System.IO.Compression.BrotliEncoder(2, 18))
        {
            byte[] piece = new byte[1 << 17];
            for (int position = 0; position < data.Length;)
            {
                int length = Math.Min(random.Next(3) == 0 ? random.Next(20_000, 40_000) : random.Next(1, 900), data.Length - position);
                bool final = position + length == data.Length;
                Assert.Equal(OperationStatus.Done, encoder.Compress(data.AsSpan(position, length), piece, out _, out int written, final));
                compressed.Write(piece, 0, written);
                if (!final)
                {
                    Assert.Equal(OperationStatus.Done, encoder.Flush(piece, out written));
                    compressed.Write(piece, 0, written);
                }

                position += length;
            }
        }

        byte[] stream = compressed.ToArray();
        byte[] output = new byte[data.Length];
        Assert.Equal(OperationStatus.Done, new BrotliDecompressor().Decompress(stream, output, out _, out int total));
        Assert.True(data.AsSpan().SequenceEqual(output.AsSpan(0, total)));

        var decoder = new BrotliStreamDecoder();
        byte[] buffer = new byte[1 << 16];
        var content = new MemoryStream();
        OperationStatus status = OperationStatus.NeedMoreData;
        for (int position = 0; status != OperationStatus.Done;)
        {
            status = decoder.Decompress(stream.AsSpan(position, Math.Min(1, stream.Length - position)), buffer, out int consumed, out int written);
            Assert.True(status is OperationStatus.Done or OperationStatus.NeedMoreData or OperationStatus.DestinationTooSmall, $"{status} at {position}");
            Assert.True(status == OperationStatus.Done || position < stream.Length || written != 0, "no end");
            content.Write(buffer, 0, written);
            position += consumed;
        }

        Assert.True(data.AsSpan().SequenceEqual(content.ToArray()));
    }

    private static void Check(BrotliDecompressor decompressor, GuardedBuffer input, ReadOnlySpan<byte> stream, string what)
    {
        Span<byte> guarded = input.AtEnd(stream.Length);
        stream.CopyTo(guarded);
        Verdict.Check(decompressor, guarded, 1 << 16, what);
    }

    /// <summary>Whether the 59 bits of the code are anywhere in the stream.</summary>
    private static bool HasStaticCode(ReadOnlySpan<byte> stream)
    {
        const ulong Bits = 0x0092624416307003;
        ulong last = 0;
        for (int bit = 0; bit < stream.Length * 8; bit++)
        {
            last = (last >> 1) | ((ulong)((stream[bit >> 3] >> (bit & 7)) & 1) << 58);
            if (last == Bits)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Text with repetitions, as small messages have.</summary>
    private static byte[] Records(int size, int seed)
    {
        var random = new Random(seed);
        var text = new System.Text.StringBuilder();
        while (text.Length < size)
        {
            text.Append("{\"id\":").Append(random.Next(1_000_000)).Append(",\"type\":\"").Append(random.Next(2) == 0 ? "PushEvent" : "WatchEvent")
                .Append("\",\"actor\":{\"login\":\"user").Append(random.Next(1000)).Append("\"},\"public\":true}\n");
        }

        return System.Text.Encoding.ASCII.GetBytes(text.ToString(0, size));
    }
}
