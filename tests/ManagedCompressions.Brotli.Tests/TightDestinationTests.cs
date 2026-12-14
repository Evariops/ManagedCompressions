using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Brotli.Tests.Support;
using Xunit;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>
/// The compressors write nothing past a destination too small for the stream, whatever its size: each
/// destination ends against an inaccessible page, so that a single byte written past it faults. Every
/// size around the stream's is tried, down to nothing, where <see cref="GuardedTests"/> tries a few
/// below the bound, most of them larger than the stream.
/// </summary>
public sealed class TightDestinationTests
{
    /// <summary>
    /// The decompressor leaves the destination past the content as it was, as .NET's
    /// <see cref="System.IO.Compression.BrotliDecoder"/> (brotli, which decodes into a ring buffer of its
    /// own) leaves it: its wide stores, 32 bytes past a copy and 64 past a dictionary word, stay within
    /// the content. Text of dictionary words at every quality, into destinations with room to spare.
    /// </summary>
    [Fact]
    public void The_decompressor_leaves_the_destination_past_the_content_as_it_was()
    {
        var random = new Random(9500);
        string[] words = ["the ", "of ", "and ", "time ", "people ", "world ", "Hello", " which ", "ABC", "http://"];
        var decompressor = new BrotliDecompressor();
        for (int trial = 0; trial < 600; trial++)
        {
            var text = new System.Text.StringBuilder();
            for (int i = random.Next(1, 400); i > 0; i--)
            {
                text.Append(random.Next(5) == 0 ? ((char)('a' + random.Next(26))).ToString() : words[random.Next(words.Length)]);
            }

            byte[] content = System.Text.Encoding.ASCII.GetBytes(text.ToString());
            int quality = trial % 12;
            byte[] compressed = new byte[BrotliCompressor.GetMaxCompressedLength(content.Length)];
            Assert.True(new BrotliCompressor(quality, 22).TryCompress(content, compressed, out int length));
            byte[] destination = new byte[content.Length + 100];
            destination.AsSpan().Fill(0xCC);
            Assert.Equal(OperationStatus.Done, decompressor.Decompress(compressed.AsSpan(0, length), destination, out _, out int written));
            Assert.True(content.AsSpan().SequenceEqual(destination.AsSpan(0, written)), $"trial {trial}: the content");
            Assert.True(destination.AsSpan(written).IndexOfAnyExcept((byte)0xCC) < 0, $"trial {trial}, quality {quality}: a byte past the content written");
        }
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(1, 16)]
    [InlineData(2, 22)]
    [InlineData(4, 18)]
    [InlineData(5, 22)]
    [InlineData(7, 16)]
    [InlineData(9, 22)]
    [InlineData(10, 18)]
    [InlineData(11, 22)]
    public void A_stream_is_written_whole_or_refused_without_a_byte_past_the_destination(int quality, int window)
    {
        var random = new Random(9000 + (quality * 32) + window);
        var compressor = new BrotliCompressor(quality, window);
        using var guarded = new GuardedBuffer(1 << 19);
        foreach (string kind in DataKinds.All)
        {
            foreach (int length in new[] { random.Next(0, 300), random.Next(300, 20_000), random.Next(20_000, quality >= 10 ? 40_000 : 200_000) })
            {
                byte[] data = DataKinds.Generate(kind, length, random.Next());
                byte[] bounded = new byte[BrotliCompressor.GetMaxCompressedLength(length)];
                Assert.True(compressor.TryCompress(data, bounded, out int exact));
                foreach (int capacity in Capacities(exact, random))
                {
                    Span<byte> destination = guarded.AtEnd(capacity);
                    string name = $"{kind}, quality {quality}, window {window}, length {length}, capacity {capacity} of {exact}";
                    OperationStatus status = compressor.Compress(data, destination, out int consumed, out int written);
                    if (status == OperationStatus.Done)
                    {
                        Assert.True(capacity >= exact, name);
                        Assert.True(bounded.AsSpan(0, exact).SequenceEqual(destination[..written]), name);
                    }
                    else
                    {
                        // Refused, even with room for the stream sometimes: brotli's BrotliEncoderCompress
                        // falls back on an uncompressed stream only with room for its bound.
                        Assert.True(status == OperationStatus.DestinationTooSmall, $"{name}: {status}");
                        Assert.Equal(0, consumed);
                        Assert.Equal(0, written);
                    }
                }
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(9)]
    [InlineData(11)]
    public void The_stream_encoder_writes_its_stream_into_destinations_of_a_few_bytes(int quality)
    {
        var random = new Random(9100 + quality);
        using var guarded = new GuardedBuffer(1 << 16);
        foreach (string kind in DataKinds.All)
        {
            byte[] data = DataKinds.Generate(kind, random.Next(quality >= 10 ? 40_000 : 300_000), random.Next());
            byte[] roomy = new byte[1 << 16];
            byte[] expected = Stream(new BrotliStreamEncoder(quality), data, () => roomy);

            // Each piece of destination, of 1 to 17 bytes, ends against the guard page.
            byte[] actual = Stream(new BrotliStreamEncoder(quality), data, () => guarded.AtEnd(random.Next(1, 18)));
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"{kind}, quality {quality}: the stream depends on the destinations' sizes");
            byte[] read = new byte[data.Length];
            Assert.True(new BrotliDecompressor().TryDecompress(actual, read, out int decoded) && decoded == data.Length);
            Assert.True(data.AsSpan().SequenceEqual(read));
        }
    }

    private delegate Span<byte> Destination();

    private static byte[] Stream(BrotliStreamEncoder encoder, byte[] data, Destination next)
    {
        var output = new List<byte>();
        ReadOnlySpan<byte> rest = data;
        OperationStatus status;
        do
        {
            Span<byte> destination = next();
            status = encoder.Compress(rest, destination, out int consumed, out int written, isFinalBlock: true);
            output.AddRange(destination[..written]);
            rest = rest[consumed..];
        }
        while (status == OperationStatus.DestinationTooSmall);

        Assert.Equal(OperationStatus.Done, status);
        Assert.True(rest.IsEmpty);
        return [.. output];
    }

    private static IEnumerable<int> Capacities(int exact, Random random)
    {
        var sizes = new SortedSet<int> { 0, 1, 2, 3, 7, exact / 2, exact, exact + 1, random.Next(exact + 1) };
        for (int shortBy = 1; shortBy <= 12; shortBy++)
        {
            sizes.Add(exact - shortBy);
        }

        sizes.RemoveWhere(size => size < 0 || size > exact + 1);
        return sizes;
    }
}
