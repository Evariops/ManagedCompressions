using System;
using System.Buffers;
using System.Collections.Generic;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// The codecs write nothing past a destination too small, whatever its size: each destination ends
/// against an inaccessible page, so that a single byte written past it faults (Linux, macOS). The
/// compressors at every size around their file's. And the filters, whose output 7-Zip's decoder
/// wrote past the room left after earlier writes, given the whole buffer's length on each pass
/// (CVE-2026-14266): files of every filter decoded into destinations of every size around their
/// content, and in pieces into destinations of a few bytes.
/// </summary>
public sealed class TightDestinationTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(6)]
    public void A_file_is_written_whole_or_refused_without_a_byte_past_the_destination(int preset)
    {
        var random = new Random(61_000 + preset);
        using var guarded = new GuardedBuffer(1 << 19);
        for (int round = 0; round < 24; round++)
        {
            var options = new XzCompressionOptions { Lzma2 = LzmaOptions.FromPreset(preset), Check = XzSamples.Checks[round % 4] switch { Check.None => XzCheck.None, Check.Crc32 => XzCheck.Crc32, Check.Crc64 => XzCheck.Crc64, _ => XzCheck.Sha256 } };
            options.Lzma2.DictionarySize = Math.Min(options.Lzma2.DictionarySize, 1 << 20);
            if (round % 3 == 1)
            {
                options.Filters.Add(XzEncoderTests.Managed(XzSamples.Filters[1 + (round % (XzSamples.Filters.Length - 1))], 0));
            }

            int length = (round % 3) switch { 0 => random.Next(0, 300), 1 => random.Next(300, 20_000), _ => random.Next(20_000, 200_000) };
            byte[] data = Shapes.Make(random, length, random.Next(Shapes.Count));
            byte[] bounded = new byte[XzCompressor.GetMaxCompressedLength(length)];
            Assert.Equal(OperationStatus.Done, new XzCompressor(options).Compress(data, bounded, out _, out int exact));
            var compressor = new XzCompressor(options);
            foreach (int capacity in Capacities(exact, random))
            {
                Span<byte> destination = guarded.AtEnd(capacity);
                string name = $"preset {preset}, round {round}, {length} bytes, capacity {capacity} of {exact}";
                OperationStatus status = compressor.Compress(data, destination, out int consumed, out int written);
                if (status == OperationStatus.Done)
                {
                    Assert.True(written == exact && consumed == length && bounded.AsSpan(0, exact).SequenceEqual(destination[..written]), name);
                }
                else
                {
                    Assert.True(status == OperationStatus.DestinationTooSmall && capacity < exact && written == 0, $"{name}: {status}, {written}");
                }
            }
        }
    }

    /// <summary>The streaming encoders into destinations of a few bytes, each against the page: the same file as into a large one.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public void The_encoders_write_into_destinations_of_a_few_bytes(int preset)
    {
        var random = new Random(62_000 + preset);
        using var guarded = new GuardedBuffer(64);
        foreach (int length in (int[])[0, 1, 5000, 150_000])
        {
            byte[] data = Shapes.Make(random, length, random.Next(Shapes.Count));
            var lzma = LzmaOptions.FromPreset(preset);
            lzma.DictionarySize = 1 << 20;
            var xzOptions = new XzCompressionOptions { Lzma2 = lzma };
            xzOptions.Filters.Add(XzFilter.Delta(3));
            byte[] expectedXz = XzEncoderTests.Encode(new XzEncoder(xzOptions), data, [], 0, new Random(1));
            byte[] expectedLzma = LzmaEncoderTests.Encode(new LzmaEncoder(lzma), data, [], new Random(1));
            var encoder = new XzEncoder(xzOptions);
            AssertEqual(expectedXz, Drain((s, d) => (encoder.Compress(s, d, out int c, out int w, isFinalBlock: true), c, w), data, guarded, random), $"XzEncoder, preset {preset}, {length} bytes");
            var lzmaEncoder = new LzmaEncoder(lzma);
            AssertEqual(expectedLzma, Drain((s, d) => (lzmaEncoder.Compress(s, d, out int c, out int w, isFinalBlock: true), c, w), data, guarded, random), $"LzmaEncoder, preset {preset}, {length} bytes");
        }
    }

    /// <summary>
    /// Files of every filter, decoded whole into destinations of every size around their content by
    /// <see cref="XzDecompressor"/>, and in pieces into destinations of a few bytes by
    /// <see cref="XzDecoder"/>, each destination against the page: the content, or a destination too
    /// small, never a byte past it.
    /// </summary>
    [Fact]
    public void The_filters_write_nothing_past_the_destination()
    {
        var random = new Random(63_000);
        using var guarded = new GuardedBuffer(1 << 19);
        foreach (ulong filter in XzSamples.Filters)
        {
            foreach (int length in (int[])[1, 37, 4096, 150_000])
            {
                byte[] data = Shapes.Make(random, length, random.Next(Shapes.Count));
                foreach (XzSamples.Layout layout in (XzSamples.Layout[])[XzSamples.Layout.OneShot, XzSamples.Layout.Blocks])
                {
                    byte[] file = XzSamples.Encode(data, 1, Check.Crc32, filter, XzSamples.Option(filter, random), layout, random);
                    string name = $"filter {filter:X}, {length} bytes, {layout}";
                    var decompressor = new XzDecompressor();
                    for (int capacity = Math.Max(0, length - 40); capacity <= length + 1; capacity++)
                    {
                        Span<byte> destination = guarded.AtEnd(capacity);
                        OperationStatus status = decompressor.Decompress(file, destination, out _, out int written);
                        Assert.True(capacity >= length ? status == OperationStatus.Done && written == length : status == OperationStatus.DestinationTooSmall, $"{name}, into {capacity}: {status}");
                    }

                    var decoder = new XzDecoder();
                    var content = new List<byte>();
                    int position = 0;
                    OperationStatus streamed;
                    do
                    {
                        int room = random.Next(4) == 0 ? random.Next(1, 4) : random.Next(1, 64);
                        Span<byte> destination = guarded.AtEnd(room);
                        streamed = decoder.Decompress(file.AsSpan(position, Math.Min(file.Length - position, random.Next(1, 5000))), destination, out int consumed, out int written);
                        position += consumed;
                        content.AddRange(destination[..written]);
                    }
                    while (streamed != OperationStatus.InvalidData && !(streamed == OperationStatus.Done && position == file.Length));

                    Assert.True(streamed == OperationStatus.Done && data.AsSpan().SequenceEqual(content.ToArray()), $"{name}, in pieces: {streamed}");
                }
            }
        }
    }

    private static byte[] Drain(Func<ReadOnlySpan<byte>, Span<byte>, (OperationStatus Status, int Consumed, int Written)> call, byte[] data, GuardedBuffer guarded, Random random)
    {
        var output = new List<byte>();
        int position = 0;
        OperationStatus status;
        do
        {
            Span<byte> destination = guarded.AtEnd(random.Next(1, 41));
            (status, int consumed, int written) = call(data.AsSpan(position), destination);
            position += consumed;
            output.AddRange(destination[..written]);
        }
        while (status == OperationStatus.DestinationTooSmall);

        Assert.Equal(OperationStatus.Done, status);
        return [.. output];
    }

    private static void AssertEqual(byte[] expected, byte[] actual, string name) =>
        Assert.True(expected.AsSpan().SequenceEqual(actual), $"{name}: {actual.Length} bytes, into a large destination {expected.Length}");

    private static IEnumerable<int> Capacities(int exact, Random random)
    {
        var sizes = new SortedSet<int> { 0, 1, 2, 11, 12, 13, 24, exact / 2, exact, exact + 1, random.Next(exact + 1) };
        for (int shortBy = 1; shortBy <= 16; shortBy++)
        {
            sizes.Add(exact - shortBy);
        }

        sizes.RemoveWhere(size => size < 0 || size > exact + 1);
        return sizes;
    }
}
