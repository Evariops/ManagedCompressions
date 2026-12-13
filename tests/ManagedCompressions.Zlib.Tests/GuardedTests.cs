using System;
using System.Buffers;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// The codec's sources and destinations placed against inaccessible pages, so that one byte read or
/// written past either end faults: streams mutated a few bytes and decoded into destinations of the
/// edge sizes.
/// </summary>
public sealed class GuardedTests
{
    [Theory]
    [InlineData(ZlibFormat.Deflate, 1)]
    [InlineData(ZlibFormat.Deflate, 2)]
    [InlineData(ZlibFormat.Zlib, 3)]
    [InlineData(ZlibFormat.Zlib, 4)]
    [InlineData(ZlibFormat.Gzip, 5)]
    [InlineData(ZlibFormat.Gzip, 6)]
    public void A_mutated_stream_is_read_or_refused_without_touching_past_either_end(ZlibFormat format, int seed)
    {
        Random random = new(seed * 7919);
        using var source = new GuardedBuffer(1 << 19);
        using var destination = new GuardedBuffer(1 << 19);
        var decoder = new ZlibDecompressor(format);
        for (int trial = 0; trial < 300; trial++)
        {
            int length = random.Next(4) == 0 ? random.Next(0, 200) : random.Next(0, 100_000);
            byte[] data = DataKinds.Generate(DataKinds.All[random.Next(DataKinds.All.Length)], length, random.Next());
            byte[] stream = NativeZlib.Compress(data, random.Next(10), format, 9 + random.Next(7), 1 + random.Next(9), random.Next(5) == 0 ? random.Next(5) : 0);
            int edits = random.Next(0, 4);
            for (int e = edits; e > 0 && stream.Length > 0; e--)
            {
                int at = random.Next(stream.Length);
                stream[at] = random.Next(2) == 0 ? (byte)random.Next(256) : (byte)(stream[at] ^ (1 << random.Next(8)));
            }

            int sourceLength = random.Next(5) == 0 ? random.Next(stream.Length + 1) : stream.Length;
            int[] capacities = [0, 1, Math.Max(0, length - 1), length, length + 1, length + 64, random.Next(length + 200)];
            foreach (int capacity in capacities)
            {
                foreach (bool atEnd in new[] { true, false })
                {
                    Span<byte> src = atEnd ? source.AtEnd(sourceLength) : source.AtStart(sourceLength);
                    stream.AsSpan(0, sourceLength).CopyTo(src);
                    Span<byte> dst = atEnd ? destination.AtEnd(capacity) : destination.AtStart(capacity);
                    OperationStatus status = decoder.Decompress(src, dst, out int consumed, out int written);
                    Assert.True(consumed <= sourceLength && written <= capacity, $"seed {seed}, trial {trial}: {status}, {consumed}/{sourceLength} read, {written}/{capacity} written");
                    if (edits == 0 && sourceLength == stream.Length && capacity >= length)
                    {
                        // A stream left whole decodes, to its content.
                        Assert.Equal(OperationStatus.Done, status);
                        Assert.True(data.AsSpan().SequenceEqual(dst[..written]), $"seed {seed}, trial {trial}: content differs");
                    }
                }
            }
        }
    }
}
