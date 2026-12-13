using System;
using System.Buffers;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// The stream encoder's pending buffer, which a block is written into whole: content made to give the
/// largest blocks (noise, and repeats of 3 and 4 bytes from far back, whose distances' extra bits do
/// not compress), at every window, in pieces large and small so that the buffer slides with a block
/// gathered. Every stream decodes back, and the buffer never holds more than one block's bound: the
/// input buffer's bytes, stored, and the 20 bytes of stored headers, flush marker and trailer around
/// them (see the remarks on <c>CompressEngine._pending</c>).
/// </summary>
public sealed class PendingBufferTests
{
    public static TheoryData<int, int> Kinds()
    {
        TheoryData<int, int> cases = [];
        for (int kind = 0; kind < 5; kind++)
        {
            foreach (int level in new[] { 1, 4, 6, 9 })
            {
                cases.Add(kind, level);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void The_largest_blocks_fit_the_pending_buffer_one_at_a_time(int kind, int level)
    {
        byte[] data = Make(kind, 1 << 20, (kind * 10) + level);
        foreach (int windowLog in new[] { 15, 12, 9 })
        {
            foreach (int piece in new[] { 1 << 20, 4096 })
            {
                var encoder = new ZlibStreamEncoder(new ZlibCompressionOptions { Level = level, WindowLog = windowLog }, ZlibFormat.Gzip);
                byte[] file = new byte[data.Length + (1 << 16)];
                int at = 0;
                int written = 0;
                for (int round = 0; at < data.Length; round++)
                {
                    int length = Math.Min(piece, data.Length - at);
                    encoder.Compress(data.AsSpan(at, length), file.AsSpan(written), out int consumed, out int count, isFinalBlock: false);
                    at += consumed;
                    written += count;
                    if (round % 7 == 6)
                    {
                        Assert.Equal(OperationStatus.Done, encoder.Flush(file.AsSpan(written), out count));
                        written += count;
                    }
                }

                Assert.Equal(OperationStatus.Done, encoder.Compress([], file.AsSpan(written), out _, out int last, isFinalBlock: true));
                written += last;

                string what = $"kind {kind}, level {level}, window {windowLog}, pieces of {piece}";
                int bound = encoder.Engine.PendingCapacity - 64 + 20;
                Assert.True(encoder.Engine.MostPending <= bound, $"{what}: {encoder.Engine.MostPending} bytes pending, over {bound}");

                byte[] back = new byte[data.Length + 1];
                new ZlibDecompressor(ZlibFormat.Gzip).Decompress(file.AsSpan(0, written), back, out _, out int got);
                Assert.True(got == data.Length && back.AsSpan(0, got).SequenceEqual(data), $"{what}: the content differs");
            }
        }
    }

    /// <summary>40,000 bytes of noise, then <paramref name="kind"/>'s symbols: those that take the most bits each.</summary>
    private static byte[] Make(int kind, int length, int seed)
    {
        var random = new Random(seed);
        byte[] data = new byte[length];
        random.NextBytes(data.AsSpan(0, Math.Min(length, 40_000)));
        for (int i = 40_000; i < length;)
        {
            switch (kind)
            {
                case 0:
                    // Repeats of 3 bytes from far back.
                    i = Repeat(data, i, 3, random.Next(4096, 32_000));
                    break;
                case 1:
                    // A literal, then a repeat of 3 bytes from far back.
                    data[i++] = (byte)random.Next(256);
                    i = Repeat(data, i, 3, random.Next(4096, 32_000));
                    break;
                case 2:
                    // Repeats of 4 bytes from far back.
                    i = Repeat(data, i, 4, random.Next(4096, 32_000));
                    break;
                case 3:
                    // Repeats of 3 bytes from near.
                    i = Repeat(data, i, 3, random.Next(1, 4096));
                    break;
                default:
                    // Noise: stored blocks.
                    data[i++] = (byte)random.Next(256);
                    break;
            }
        }

        return data;
    }

    private static int Repeat(byte[] data, int at, int length, int distance)
    {
        for (int k = 0; k < length && at < data.Length; k++, at++)
        {
            data[at] = data[at - distance];
        }

        return at;
    }
}
