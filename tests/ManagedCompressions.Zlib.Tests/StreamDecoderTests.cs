using System;
using System.Buffers;
using System.IO;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// <see cref="ZlibStreamDecoder"/> fed streams in pieces of every size, into destinations of every size:
/// the content and the verdict of the whole stream, zlib-ng's, whatever the pieces; every call taking or
/// writing something, or saying what it needs; nothing taken past the stream.
/// </summary>
public sealed class StreamDecoderTests
{
    public static TheoryData<ZlibFormat, int> FormatsAndSeeds()
    {
        TheoryData<ZlibFormat, int> cases = [];
        foreach (ZlibFormat format in new[] { ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip })
        {
            for (int seed = 1; seed <= 4; seed++)
            {
                cases.Add(format, seed);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(FormatsAndSeeds))]
    public void Any_pieces_into_any_rooms_give_the_whole_content(ZlibFormat format, int seed)
    {
        var random = new Random(seed * 7_919 + (int)format);
        var decoder = new ZlibStreamDecoder(format);
        for (int trial = 0; trial < 60; trial++)
        {
            int size = random.Next(4) == 0 ? random.Next(300) : random.Next(400_000);
            byte[] data = DataKinds.Generate(DataKinds.All[random.Next(DataKinds.All.Length)], size, random.Next());
            int level = random.Next(10);
            int strategy = random.Next(4) == 0 ? random.Next(5) : 0;
            byte[] stream = NativeZlib.Compress(data, level, format, 9 + random.Next(7), 1 + random.Next(9), strategy);
            byte[] followed = [.. stream, 0x5A, 0xA5, 0x00, 0xFF];
            string what = $"{format} l{level} s{strategy}, {size} bytes, trial {trial}";

            decoder.Reset();
            var outcome = Drive(decoder, followed, random, Rooms(random), what);
            Assert.True(outcome.Status == OperationStatus.Done, $"{what}: {outcome.Status} {outcome.Error}");
            Assert.Equal(stream.Length, outcome.Consumed);
            Assert.True(data.AsSpan().SequenceEqual(outcome.Content), $"{what}: content differs");
            Assert.True(decoder.IsFinished);

            // Done again, taking nothing, until a reset.
            Assert.Equal(OperationStatus.Done, decoder.Decompress(followed.AsSpan(stream.Length), new byte[10], out int consumed, out int written));
            Assert.Equal(0, consumed);
            Assert.Equal(0, written);
        }
    }

    [Theory]
    [MemberData(nameof(FormatsAndSeeds))]
    public void Damaged_and_truncated_streams_get_zlib_ngs_verdict_whatever_the_pieces(ZlibFormat format, int seed)
    {
        var random = new Random(seed * 104_729 + (int)format);
        var decoder = new ZlibStreamDecoder(format);
        for (int trial = 0; trial < 400; trial++)
        {
            byte[] data = DataKinds.Generate(DataKinds.All[random.Next(DataKinds.All.Length)], random.Next(20_000), random.Next());
            byte[] stream = NativeZlib.Compress(data, random.Next(10), format, 9 + random.Next(7), 8, random.Next(4) == 0 ? random.Next(5) : 0);
            for (int e = random.Next(4); e > 0 && stream.Length > 0; e--)
            {
                int at = random.Next(stream.Length);
                stream[at] = random.Next(2) == 0 ? (byte)random.Next(256) : (byte)(stream[at] ^ (1 << random.Next(8)));
            }

            if (random.Next(3) == 0)
            {
                stream = stream.AsSpan(0, random.Next(stream.Length + 1)).ToArray();
            }

            var expected = Oracle.Expected(stream, 1 << 22, format);
            string what = $"{format} trial {trial}";
            decoder.Reset();
            var outcome = Drive(decoder, stream, random, Rooms(random), what);
            Assert.True(
                expected.Status == outcome.Status && expected.Error == outcome.Error,
                $"{what}: zlib-ng {expected.Status}/{expected.Error}, managed {outcome.Status}/{outcome.Error}");
            if (outcome.Status == OperationStatus.Done)
            {
                Assert.Equal(expected.Consumed, outcome.Consumed);
            }

            if (outcome.Status == OperationStatus.NeedMoreData)
            {
                Assert.Equal(stream.Length, outcome.Consumed);
            }

            // What came out before a refusal or the end of the source is what zlib-ng wrote.
            Assert.True(expected.Content.AsSpan().SequenceEqual(outcome.Content), $"{what}: content differs from zlib-ng's");

            if (outcome.Status == OperationStatus.InvalidData)
            {
                // Refused again, taking nothing, until a reset.
                Assert.Equal(OperationStatus.InvalidData, decoder.Decompress(stream, new byte[100], out int consumed, out int written));
                Assert.Equal(0, consumed);
                Assert.Equal(0, written);
                Assert.Equal(expected.Error, decoder.LastError);
            }
        }
    }

    [Fact]
    public void Reset_forgets_a_stream_left_half_way()
    {
        var random = new Random(31);
        foreach (ZlibFormat format in new[] { ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip })
        {
            var decoder = new ZlibStreamDecoder(format);
            byte[] first = NativeZlib.Compress(DataKinds.Generate("text", 200_000, 1), 6, format);
            byte[] data = DataKinds.Generate("json", 150_000, 2);
            byte[] second = NativeZlib.Compress(data, 9, format);
            byte[] room = new byte[1000];
            decoder.Decompress(first.AsSpan(0, first.Length / 2), room, out _, out _);
            decoder.Reset();
            var outcome = Drive(decoder, second, random, 70_000, format.ToString());
            Assert.Equal(OperationStatus.Done, outcome.Status);
            Assert.True(data.AsSpan().SequenceEqual(outcome.Content));
        }
    }

    /// <summary>
    /// The end of a stream needs no room: a destination exactly the content's size, then an empty one for
    /// the trailer, ends the stream.
    /// </summary>
    [Theory]
    [InlineData(ZlibFormat.Zlib)]
    [InlineData(ZlibFormat.Gzip)]
    public void The_trailer_needs_no_room(ZlibFormat format)
    {
        byte[] data = DataKinds.Generate("text", 10_000, 5);
        byte[] stream = NativeZlib.Compress(data, 6, format);
        var decoder = new ZlibStreamDecoder(format);
        byte[] content = new byte[data.Length];
        OperationStatus status = decoder.Decompress(stream.AsSpan(0, stream.Length - 4), content, out int consumed, out int written);
        Assert.Equal(data.Length, written);
        Assert.Equal(OperationStatus.NeedMoreData, status);
        Assert.Equal(stream.Length - 4, consumed);
        Assert.Equal(OperationStatus.Done, decoder.Decompress(stream.AsSpan(consumed), [], out consumed, out written));
        Assert.Equal(4, consumed);
        Assert.Equal(0, written);

        Assert.True(data.AsSpan().SequenceEqual(content));
    }

    private static int Rooms(Random random) => random.Next(4) switch
    {
        0 => 1 + random.Next(16),
        1 => 1 + random.Next(1000),
        2 => 1 + random.Next(70_000),
        _ => 1 << 20,
    };

    /// <summary>A size up to <paramref name="max"/>: nothing, a few bytes, or more, as the random draws.</summary>
    private static int Draw(Random random, int max) => Math.Min(max, random.Next(8) switch
    {
        0 => 0,
        1 => 1,
        2 => random.Next(8),
        3 => random.Next(64),
        4 => random.Next(1000),
        5 => random.Next(70_000),
        _ => max,
    });

    /// <summary>
    /// Feeds the input in random pieces into random rooms up to <paramref name="maxRoom"/> bytes until the
    /// decoder ends the stream, refuses it, or has taken the whole input and needs more; checks each call
    /// against the contract on the way.
    /// </summary>
    private static (OperationStatus Status, ZlibError Error, int Consumed, byte[] Content) Drive(ZlibStreamDecoder decoder, byte[] input, Random random, int maxRoom, string what)
    {
        var content = new MemoryStream();
        byte[] room = new byte[maxRoom];
        int at = 0;
        for (int calls = 0; ; calls++)
        {
            Assert.True(calls < 50_000_000, $"{what}: no end");
            int piece = Draw(random, input.Length - at);
            int space = Draw(random, maxRoom);
            OperationStatus status = decoder.Decompress(input.AsSpan(at, piece), room.AsSpan(0, space), out int consumed, out int written);
            Assert.True(consumed >= 0 && consumed <= piece && written >= 0 && written <= space, $"{what}: {consumed}/{piece} taken, {written}/{space} written");
            content.Write(room, 0, written);
            at += consumed;
            switch (status)
            {
                case OperationStatus.Done:
                case OperationStatus.InvalidData:
                    return (status, decoder.LastError, at, content.ToArray());
                case OperationStatus.NeedMoreData:
                    Assert.True(consumed == piece, $"{what}: NeedMoreData with {piece - consumed} bytes left");
                    if (at == input.Length)
                    {
                        // The whole input taken: the stream goes on past it.
                        return (status, decoder.LastError, at, content.ToArray());
                    }

                    break;
                case OperationStatus.DestinationTooSmall:
                    Assert.True(written == space, $"{what}: DestinationTooSmall with {space - written} bytes of room left");
                    break;
            }

            if (consumed == 0 && written == 0)
            {
                Assert.True(
                    status == OperationStatus.InvalidData || (status == OperationStatus.NeedMoreData && piece == 0) || (status == OperationStatus.DestinationTooSmall && space == 0),
                    $"{what}: {status} without progress, {piece} bytes given, {space} of room");
            }
        }
    }
}
