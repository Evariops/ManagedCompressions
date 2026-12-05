using System;
using System.Buffers;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// The codec's sources and destinations placed against inaccessible pages, so that one byte read or
/// written past either end faults: streams mutated a few bytes and decoded whole or in pieces, into destinations of the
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

    [Theory]
    [InlineData(ZlibFormat.Deflate, 1)]
    [InlineData(ZlibFormat.Zlib, 2)]
    [InlineData(ZlibFormat.Gzip, 3)]
    [InlineData(ZlibFormat.Gzip, 4)]
    public void A_stream_decoder_keeps_inside_each_calls_spans(ZlibFormat format, int seed)
    {
        Random random = new(seed * 6151);
        using var source = new GuardedBuffer(1 << 17);
        using var destination = new GuardedBuffer(1 << 17);
        var guarded = new ZlibStreamDecoder(format);
        var plain = new ZlibStreamDecoder(format);
        for (int trial = 0; trial < 80; trial++)
        {
            guarded.Reset();
            plain.Reset();
            int length = random.Next(4) == 0 ? random.Next(0, 300) : random.Next(0, 150_000);
            byte[] data = DataKinds.Generate(DataKinds.All[random.Next(DataKinds.All.Length)], length, random.Next());
            byte[] stream = NativeZlib.Compress(data, random.Next(10), format, 9 + random.Next(7), 1 + random.Next(9), random.Next(5) == 0 ? random.Next(5) : 0);
            for (int e = random.Next(3) == 0 ? 1 + random.Next(3) : 0; e > 0; e--)
            {
                int at = random.Next(stream.Length);
                stream[at] ^= (byte)(1 << random.Next(8));
            }

            for (int at = 0, call = 0; ; call++)
            {
                Assert.True(call < 1_000_000);
                int piece = Math.Min(stream.Length - at, Size(random));
                int room = Size(random);
                bool atEnd = random.Next(2) == 0;
                Span<byte> src = atEnd ? source.AtEnd(piece) : source.AtStart(piece);
                stream.AsSpan(at, piece).CopyTo(src);
                Span<byte> dst = atEnd ? destination.AtEnd(room) : destination.AtStart(room);
                byte[] expected = new byte[room];
                OperationStatus want = plain.Decompress(stream.AsSpan(at, piece), expected, out int wantConsumed, out int wantWritten);
                OperationStatus got = guarded.Decompress(src, dst, out int consumed, out int written);
                string where = $"seed {seed}, trial {trial}, call {call}: {piece} bytes at {at} into {room}";
                Assert.True((want, wantConsumed, wantWritten) == (got, consumed, written), $"{where}: {(got, consumed, written)}, {(want, wantConsumed, wantWritten)} unguarded");
                Assert.True(expected.AsSpan(0, written).SequenceEqual(dst[..written]), $"{where}: other bytes");
                at += consumed;
                if (got is OperationStatus.Done or OperationStatus.InvalidData || (at == stream.Length && got == OperationStatus.NeedMoreData))
                {
                    break;
                }
            }
        }
    }

    private static int Size(Random random) => random.Next(5) switch
    {
        0 => 0,
        1 => 1 + random.Next(8),
        2 => 1 + random.Next(300),
        3 => 1 + random.Next(5000),
        _ => 1 + random.Next(100_000),
    };
}
