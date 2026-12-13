using System;
using System.Buffers;
using System.IO;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// <see cref="ZlibStreamEncoder"/> given its content in pieces of every size, into destinations of every
/// size, with sync flushes between some: every stream decodes back through zlib-ng, .NET and the
/// decompressor; what is written up to a flush decodes up to it; the statuses keep their contract; after
/// <see cref="ZlibStreamEncoder.Reset"/>, the stream is a new encoder's.
/// </summary>
public sealed class StreamEncoderTests
{
    public static TheoryData<int, ZlibFormat> LevelsAndFormats()
    {
        TheoryData<int, ZlibFormat> cases = [];
        foreach (int level in new[] { 0, 1, 2, 4, 6, 9 })
        {
            foreach (ZlibFormat format in new[] { ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip })
            {
                cases.Add(level, format);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(LevelsAndFormats))]
    public void Every_stream_decodes_back_and_every_flush_decodes_up_to_it(int level, ZlibFormat format)
    {
        var random = new Random((level * 3) + (int)format);
        var encoder = new ZlibStreamEncoder(new ZlibCompressionOptions { Level = level, WindowLog = 8 + random.Next(8) }, format);
        for (int trial = 0; trial < 12; trial++)
        {
            int size = random.Next(4) == 0 ? random.Next(500) : random.Next(400_000);
            byte[] data = DataKinds.Generate(DataKinds.All[random.Next(DataKinds.All.Length)], size, random.Next());
            string what = $"{format} l{level}, {size} bytes, trial {trial}";
            encoder.Reset();
            var stream = new MemoryStream();
            byte[] room = new byte[1 + random.Next(100_000)];
            using var inflater = new NativeZlib.Inflater(format);
            var decoded = new MemoryStream();
            int fed = 0;
            for (int at = 0; at < size;)
            {
                int piece = Math.Min(size - at, random.Next(4) == 0 ? random.Next(10) : random.Next(70_000));
                Drain(encoder, data.AsSpan(at, piece), room, stream, final: false, what);
                at += piece;
                if (random.Next(5) == 0)
                {
                    Flush(encoder, room, stream, what);

                    // What is written so far decodes to the content so far.
                    byte[] written = stream.ToArray();
                    byte[] content = new byte[at - decoded.Length + 1];
                    int code = inflater.Inflate(written.AsSpan(fed), content, out int consumed, out int produced, out _);
                    Assert.True(code is NativeZlib.Ok or NativeZlib.BufError, $"{what}: zlib-ng {code} at a flush");
                    fed += consumed;
                    decoded.Write(content, 0, produced);
                    Assert.True(data.AsSpan(0, at).SequenceEqual(decoded.ToArray()), $"{what}: the content up to the flush at {at}, {decoded.Length} bytes decoded");
                }
            }

            Drain(encoder, [], room, stream, final: true, what);
            Assert.True(encoder.IsFinished);
            CompressorTests.Verify(stream.ToArray(), data, format, encoder.WindowLog, what);
        }
    }

    [Fact]
    public void After_a_reset_the_stream_is_a_new_encoders()
    {
        var random = new Random(5);
        foreach (ZlibFormat format in new[] { ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip })
        {
            foreach (int level in new[] { 1, 6, 9 })
            {
                var reused = new ZlibStreamEncoder(level, format);
                for (int trial = 0; trial < 6; trial++)
                {
                    byte[] earlier = DataKinds.Generate("text", random.Next(200_000), random.Next());
                    byte[] data = DataKinds.Generate(DataKinds.All[random.Next(DataKinds.All.Length)], random.Next(200_000), random.Next());
                    int seed = random.Next();
                    reused.Reset();
                    Encode(reused, earlier, seed, finish: trial % 2 == 0);
                    reused.Reset();
                    byte[] again = Encode(reused, data, seed, finish: true);
                    byte[] fresh = Encode(new ZlibStreamEncoder(level, format), data, seed, finish: true);
                    Assert.True(fresh.AsSpan().SequenceEqual(again), $"{format} l{level} trial {trial}: {again.Length} bytes after a reset, a new encoder's {fresh.Length}");
                }
            }
        }
    }

    [Fact]
    public void An_empty_stream_decodes_to_nothing()
    {
        foreach (ZlibFormat format in new[] { ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip })
        {
            var encoder = new ZlibStreamEncoder(6, format);
            var stream = new MemoryStream();
            Drain(encoder, [], new byte[3], stream, final: true, "empty");
            CompressorTests.Verify(stream.ToArray(), [], format, 15, $"{format}, empty");

            // A flush with nothing taken writes the empty stored block alone.
            encoder.Reset();
            stream.SetLength(0);
            Flush(encoder, new byte[7], stream, "flush");
            Flush(encoder, new byte[7], stream, "flush again");
            Drain(encoder, [], new byte[7], stream, final: true, "empty after a flush");
            CompressorTests.Verify(stream.ToArray(), [], format, 15, $"{format}, empty after a flush");
        }
    }

    [Fact]
    public void An_ended_stream_takes_nothing_more()
    {
        var encoder = new ZlibStreamEncoder();
        Drain(encoder, [1, 2, 3], new byte[100], new MemoryStream(), final: true, "ended");
        Assert.True(encoder.IsFinished);
        Assert.Equal(OperationStatus.Done, encoder.Compress([], new byte[10], out int consumed, out int written, isFinalBlock: true));
        Assert.Equal((0, 0), (consumed, written));
        Assert.Throws<InvalidOperationException>(() => encoder.Compress([1], new byte[10], out _, out _, isFinalBlock: false));
        encoder.Reset();
        Assert.False(encoder.IsFinished);
    }

    /// <summary>The content in the pieces and flushes the seed draws, into rooms of 1 to 5,000 bytes.</summary>
    private static byte[] Encode(ZlibStreamEncoder encoder, byte[] data, int seed, bool finish)
    {
        var random = new Random(seed);
        var stream = new MemoryStream();
        byte[] room = new byte[5000];
        for (int at = 0; at < data.Length;)
        {
            int piece = Math.Min(data.Length - at, random.Next(30_000));
            Drain(encoder, data.AsSpan(at, piece), room.AsSpan(0, 1 + random.Next(room.Length)), stream, final: false, "encode");
            at += piece;
            if (random.Next(4) == 0)
            {
                Flush(encoder, room, stream, "encode");
            }
        }

        if (finish)
        {
            Drain(encoder, [], room, stream, final: true, "encode");
        }

        return stream.ToArray();
    }

    /// <summary>Calls until the piece is taken (and with <paramref name="final"/>, the stream ended), checking each status.</summary>
    private static void Drain(ZlibStreamEncoder encoder, ReadOnlySpan<byte> piece, Span<byte> room, MemoryStream stream, bool final, string what)
    {
        for (int calls = 0; ; calls++)
        {
            Assert.True(calls < 1_000_000, $"{what}: no end");
            OperationStatus status = encoder.Compress(piece, room, out int consumed, out int written, final);
            Assert.True(consumed <= piece.Length && written <= room.Length, $"{what}: {consumed} taken, {written} written");
            stream.Write(room[..written]);
            piece = piece[consumed..];
            if (status == OperationStatus.Done)
            {
                Assert.True(piece.IsEmpty, $"{what}: Done with {piece.Length} bytes left");
                return;
            }

            Assert.True(status == OperationStatus.DestinationTooSmall && written == room.Length, $"{what}: {status} with {room.Length - written} bytes of room left");
        }
    }

    private static void Flush(ZlibStreamEncoder encoder, Span<byte> room, MemoryStream stream, string what)
    {
        for (int calls = 0; ; calls++)
        {
            Assert.True(calls < 1_000_000, $"{what}: no end");
            OperationStatus status = encoder.Flush(room, out int written);
            stream.Write(room[..written]);
            if (status == OperationStatus.Done)
            {
                return;
            }

            Assert.True(status == OperationStatus.DestinationTooSmall && written == room.Length, $"{what}: flush {status} with room left");
        }
    }
}
