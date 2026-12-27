using System;
using System.Buffers;
using System.Collections.Generic;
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

    /// <summary>
    /// Level 0 in pieces stores the content, as it does in one call and as .NET's
    /// <c>CompressionLevel.NoCompression</c> does: it searched for matches as level 1 does, at level 1's
    /// speed, for a caller that asked for none.
    /// </summary>
    [Theory]
    [InlineData(ZlibFormat.Deflate)]
    [InlineData(ZlibFormat.Gzip)]
    public void Level_0_stores_the_content(ZlibFormat format)
    {
        byte[] data = DataKinds.Generate("text", 1 << 20);
        foreach (int piece in new[] { 1 << 20, 10_000, 1 })
        {
            var encoder = new ZlibStreamEncoder(level: 0, format: format);
            byte[] stream = new byte[data.Length + (1 << 16)];
            int written = 0;
            for (int at = 0; at < data.Length; at += piece)
            {
                Assert.Equal(OperationStatus.Done, encoder.Compress(data.AsSpan(at, Math.Min(piece, data.Length - at)), stream.AsSpan(written), out _, out int count, isFinalBlock: false));
                written += count;
            }

            Assert.Equal(OperationStatus.Done, encoder.Compress([], stream.AsSpan(written), out _, out int last, isFinalBlock: true));
            written += last;

            // Stored blocks: the content and 5 bytes per block of 32 KiB at least, besides the wrapper.
            Assert.InRange(written, data.Length, data.Length + (5 * ((data.Length >> 15) + 1)) + 18);
            using var inflate = new System.IO.Compression.DeflateStream(new MemoryStream(stream, format == ZlibFormat.Gzip ? 10 : 0, written - (format == ZlibFormat.Gzip ? 18 : 0)), System.IO.Compression.CompressionMode.Decompress);
            var content = new MemoryStream();
            inflate.CopyTo(content);
            Assert.True(content.ToArray().AsSpan().SequenceEqual(data), $"pieces of {piece}");
        }
    }

    /// <summary>
    /// The same content written in pieces of any size gives the same stream: the search ran at each call
    /// up to what had arrived, where the lazy levels took the match they held without looking at the byte
    /// after, and one-byte writes made the stream 9.5 % larger.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(9)]
    public void The_stream_does_not_depend_on_the_size_of_the_writes(int level)
    {
        byte[] data = DataKinds.Generate("text", 1 << 20, level);
        byte[]? expected = null;
        foreach (int piece in new[] { 1 << 20, 4096, 100, 16, 1 })
        {
            var encoder = new ZlibStreamEncoder(level: level, format: ZlibFormat.Zlib);
            byte[] stream = new byte[data.Length + (1 << 16)];
            int written = 0;
            for (int at = 0; at < data.Length; at += piece)
            {
                Assert.Equal(OperationStatus.Done, encoder.Compress(data.AsSpan(at, Math.Min(piece, data.Length - at)), stream.AsSpan(written), out _, out int count, isFinalBlock: false));
                written += count;
            }

            Assert.Equal(OperationStatus.Done, encoder.Compress([], stream.AsSpan(written), out _, out int last, isFinalBlock: true));
            byte[] actual = stream[..(written + last)];
            expected ??= actual;
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"writes of {piece}: {actual.Length} bytes, {expected.Length} in one write");
        }
    }

    /// <summary>
    /// A content that ends as it fills the encoder's buffer, at once (65,802 bytes) or once the buffer has
    /// moved: the search ran before the end was known, and stopped short of the last bytes for a match to
    /// come, unless the call that brought them was the final one or a flush came with it.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    public void The_stream_does_not_depend_on_the_writes_when_the_content_fills_the_buffer(int level)
    {
        int filled = 0;
        for (int seed = 0; seed < 20; seed++)
        {
            byte[] content = DataKinds.Generate(seed % 2 == 0 ? "text" : "json", 200_000, seed);
            foreach (int length in FillingLengths(level, content))
            {
                filled++;
                byte[] data = content[..length];
                byte[] whole = new byte[length + 1000];
                Assert.Equal(OperationStatus.Done, new ZlibStreamEncoder(level).Compress(data, whole, out _, out int expected, isFinalBlock: true));
                string what = $"level {level}, {length} bytes, seed {seed}";
                CompressorTests.Verify(whole[..expected], data, ZlibFormat.Zlib, 15, what);

                foreach (int last in new[] { 0, 1, 100, length - 1 })
                {
                    var encoder = new ZlibStreamEncoder(level);
                    var stream = new MemoryStream();
                    byte[] room = new byte[5000];
                    Drain(encoder, data.AsSpan(0, length - last), room, stream, final: false, what);
                    Drain(encoder, data.AsSpan(length - last), room, stream, final: false, what);
                    Drain(encoder, [], room, stream, final: true, what);
                    Assert.True(whole.AsSpan(0, expected).SequenceEqual(stream.ToArray()), $"{what}: {stream.Length} bytes in calls of {length - last} and {last}, {expected} in one");
                }
            }
        }

        Assert.True(filled >= 40, $"{filled} contents that fill the buffer");
    }

    /// <summary>The lengths at which <paramref name="content"/> fills the buffer of an encoder, found a byte at a time.</summary>
    private static List<int> FillingLengths(int level, byte[] content)
    {
        var lengths = new List<int>();
        var encoder = new ZlibStreamEncoder(level);
        byte[] room = new byte[1 << 17];
        for (int at = 0; at < content.Length; at++)
        {
            Assert.Equal(OperationStatus.Done, encoder.Compress(content.AsSpan(at, 1), room, out _, out _, isFinalBlock: false));
            if (encoder.Engine.InputFull)
            {
                lengths.Add(at + 1);
            }
        }

        return lengths;
    }
}
