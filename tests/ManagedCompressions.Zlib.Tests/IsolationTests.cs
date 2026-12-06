using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// What a zlib codec did before, and what the memory it allocates without clearing held, have no bearing
/// on what it does next. The compressor keeps its hash tables, chains and symbol buffer from stream to
/// stream; the decoders keep their tables, allocated uninitialized, and the stream decoder its history
/// buffer. A stream compressed after any history, or by a compressor made on memory another array left
/// dirty, must be the bytes a new one writes on clean memory, so the same size; a stream decoded so must
/// give the same statuses, counts and reasons as a new decoder on clean memory, and leave the same bytes
/// in the whole destination, past the content too.
/// </summary>
public sealed class IsolationTests
{
    private static readonly ZlibFormat[] Formats = [ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip];

    private static readonly string[] Kinds = ["text", "json", "mixed", "incompressible", "repeats", "zeros"];

    public static TheoryData<int> Levels() => [0, 1, 2, 3, 4, 5, 6, 7, 8, 9];

    /// <summary>
    /// <see cref="ZlibStreamDecoder"/>: each stream, valid or broken, handed over in pieces into rooms of
    /// random sizes, through a new decoder on memory dirtied with one byte, then with another, and through
    /// a decoder that decoded another stream before, to its end or half-way: call by call, the same status,
    /// counts and reason, and the same bytes in the whole destination, past the content too.
    /// </summary>
    [Fact]
    public void A_stream_decodes_alike_whatever_the_stream_decoder_decoded_before()
    {
        int trials = TestBuild.Debug ? 300 : 1500;
        var random = new Random(20261205);
        int differ = 0;
        string? first = null;
        foreach (ZlibFormat format in Formats)
        {
            byte[] earlier = NativeZlib.Compress(DataKinds.Generate("text", 100_000, 7), 6, format);
            var reused = new ZlibStreamDecoder(format);
            for (int i = 0; i < trials; i++)
            {
                byte[] stream = Probe(random, format);
                int seed = random.Next();
                if (i % 50 == 0)
                {
                    DirtyPinnedHeap((byte)(i / 50 % 2 == 0 ? 0x11 : 0xEE));
                }

                List<string> fresh = Feed(new ZlibStreamDecoder(format), stream, seed);
                reused.Reset();
                Feed(reused, earlier, seed ^ 1, giveUpAt: i % 2 == 0 ? int.MaxValue : 1 + random.Next(earlier.Length));
                reused.Reset();
                List<string> again = Feed(reused, stream, seed);
                if (!System.Linq.Enumerable.SequenceEqual(fresh, again))
                {
                    differ++;
                    int at = 0;
                    while (at < fresh.Count && at < again.Count && fresh[at] == again[at])
                    {
                        at++;
                    }

                    first ??= $"{format} stream {i}, call {at}: new {(at < fresh.Count ? fresh[at] : "none")}, reused {(at < again.Count ? again[at] : "none")}";
                }
            }
        }

        Assert.True(differ == 0, $"{differ} streams decode otherwise; first: {first}");
    }

    /// <summary>
    /// <see cref="ZlibDecompressor"/>, kept from stream to stream, against a new one made on memory
    /// dirtied with one byte, then another: each stream, valid or broken, decodes to the same verdict,
    /// reason and counts, and leaves the same bytes in the whole destination, past the content too.
    /// </summary>
    [Fact]
    public void A_stream_decodes_alike_in_one_shot_whatever_the_decompressor_decoded_before()
    {
        const int Room = 1 << 18;
        int trials = TestBuild.Debug ? 300 : 1500;
        var random = new Random(20261206);
        byte[] freshOutput = new byte[Room];
        byte[] reusedOutput = new byte[Room];
        byte[] scratch = new byte[Room];
        foreach (ZlibFormat format in Formats)
        {
            byte[] earlier = NativeZlib.Compress(DataKinds.Generate("json", 100_000, 8), 9, format);
            var reused = new ZlibDecompressor(format);
            for (int i = 0; i < trials; i++)
            {
                byte[] stream = Probe(random, format);
                int capacity = random.Next(3) == 0 ? random.Next(Room) : Room;
                freshOutput.AsSpan(0, capacity).Fill(0xC3);
                reusedOutput.AsSpan(0, capacity).Fill(0xC3);
                if (i % 50 == 0)
                {
                    DirtyPinnedHeap((byte)(i / 50 % 2 == 0 ? 0x11 : 0xEE));
                }

                var fresh = new ZlibDecompressor(format);
                OperationStatus want = fresh.Decompress(stream, freshOutput.AsSpan(0, capacity), out int wantConsumed, out int wantWritten);
                reused.Decompress(i % 2 == 0 ? earlier : earlier.AsSpan(0, random.Next(earlier.Length)), scratch, out _, out _);
                OperationStatus got = reused.Decompress(stream, reusedOutput.AsSpan(0, capacity), out int consumed, out int written);
                string name = $"{format} stream {i} of {stream.Length} bytes into {capacity}";
                Assert.True((want, wantConsumed, wantWritten, fresh.LastError) == (got, consumed, written, reused.LastError), $"{name}: new {(want, wantConsumed, wantWritten, fresh.LastError)}, reused {(got, consumed, written, reused.LastError)}");
                Assert.True(freshOutput.AsSpan(0, capacity).SequenceEqual(reusedOutput.AsSpan(0, capacity)), $"{name}: other bytes in the destination, from {freshOutput.AsSpan(0, capacity).CommonPrefixLength(reusedOutput.AsSpan(0, capacity))}");
            }
        }
    }

    /// <summary>A stream of zlib-ng's, of any level, window and strategy, sometimes damaged or cut short.</summary>
    private static byte[] Probe(Random random, ZlibFormat format)
    {
        string kind = DataKinds.All[random.Next(DataKinds.All.Length)];
        int size = random.Next(4) == 0 ? random.Next(150_000) : random.Next(10_000);
        byte[] stream = NativeZlib.Compress(DataKinds.Generate(kind, size, random.Next(1000)), random.Next(10), format, windowLog: 9 + random.Next(7), memLevel: 1 + random.Next(9), strategy: random.Next(5));
        switch (random.Next(6))
        {
            case 0:
                stream[random.Next(stream.Length)] ^= (byte)(1 << random.Next(8));
                break;
            case 1:
                stream = stream[..random.Next(stream.Length)];
                break;
        }

        return stream;
    }

    /// <summary>
    /// The stream through the decoder, in the pieces and rooms <paramref name="seed"/> draws, each room
    /// filled with the same byte first: each call's status, counts, reason and whole destination.
    /// </summary>
    private static List<string> Feed(ZlibStreamDecoder decoder, byte[] stream, int seed, int giveUpAt = int.MaxValue)
    {
        var random = new Random(seed);
        var calls = new List<string>();
        int at = 0;
        for (int call = 0; call < 100_000 && at < giveUpAt; call++)
        {
            int piece = Math.Min(stream.Length - at, random.Next(3) == 0 ? random.Next(64) : random.Next(6000));
            byte[] room = new byte[random.Next(3) == 0 ? random.Next(400) : random.Next(20_000)];
            room.AsSpan().Fill(0xC3);
            OperationStatus status = decoder.Decompress(stream.AsSpan(at, piece), room, out int consumed, out int written);
            var hash = new HashCode();
            hash.AddBytes(room);
            calls.Add($"{status} {consumed} {written} {decoder.LastError} {room.Length} {hash.ToHashCode():X8}");
            at += consumed;
            if (status is OperationStatus.Done or OperationStatus.InvalidData || (status == OperationStatus.NeedMoreData && at == stream.Length && written == 0))
            {
                break;
            }
        }

        return calls;
    }

    /// <summary>Pinned arrays allocated, filled with <paramref name="fill"/> and collected: the memory the next pinned arrays may take.</summary>
    private static void DirtyPinnedHeap(byte fill)
    {
        var arrays = new List<byte[]>();
        for (int size = 256; size <= 1 << 20; size <<= 1)
        {
            for (int i = 0; i < 2; i++)
            {
                byte[] array = GC.AllocateUninitializedArray<byte>(size, pinned: true);
                array.AsSpan().Fill(fill);
                arrays.Add(array);
            }
        }

        arrays.Clear();
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    /// <summary>
    /// <see cref="ZlibCompressor"/> kept from stream to stream: the probe after other content, and after
    /// content that holds it twice, then the probe from a new compressor made on memory dirtied with one
    /// byte, then with another.
    /// </summary>
    [Theory]
    [MemberData(nameof(Levels))]
    public void A_stream_is_the_same_whatever_the_compressor_compressed_before(int level)
    {
        foreach (ZlibFormat format in Formats)
        {
            var reused = new ZlibCompressor(level, format);
            int seed = (level * 10) + (int)format;
            foreach (int size in (int[])[1, 100, 5000, 70_000])
            {
                foreach (string kind in Kinds)
                {
                    byte[] probe = DataKinds.Generate(kind, size, seed++);
                    byte[] expected = Compress(new ZlibCompressor(level, format), probe, format);
                    string name = $"{format} l{level}, {kind} of {size} bytes";

                    Compress(reused, DataKinds.Generate(Kinds[seed % Kinds.Length], 100_000, seed++), format);
                    AssertSame(expected, Compress(reused, probe, format), name + ", after other content");

                    Compress(reused, [.. probe, .. DataKinds.Generate("text", 3000, seed++), .. probe], format);
                    AssertSame(expected, Compress(reused, probe, format), name + ", after content that holds it twice");
                }
            }

            byte[] mixed = DataKinds.Generate("mixed", 300_000, seed);
            byte[] clean = Compress(new ZlibCompressor(level, format), mixed, format);
            foreach (byte fill in (byte[])[0x11, 0xEE])
            {
                DirtyPinnedHeap(fill);
                AssertSame(clean, Compress(new ZlibCompressor(level, format), mixed, format), $"{format} l{level}, a new compressor on memory dirtied with {fill:X2}");
            }
        }
    }


    /// <summary>
    /// The stream a compressor or an encoder writes into a destination that held zeros, ones or random
    /// bytes, as a rented buffer may: the same bytes.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    [InlineData(9)]
    public void A_stream_is_the_same_whatever_its_destination_held(int level)
    {
        int seed = level;
        foreach (ZlibFormat format in Formats)
        {
            foreach (int size in (int[])[1, 100, 5000, 70_000])
            {
                foreach (string kind in Kinds)
                {
                    byte[] source = DataKinds.Generate(kind, size, seed++);
                    byte[]? first = null;
                    byte[]? firstStream = null;
                    foreach (int fill in (int[])[0x00, 0xFF, -1])
                    {
                        byte[] destination = Dirty(ZlibCompressor.GetMaxCompressedLength(source.Length, format), fill, seed);
                        Assert.True(new ZlibCompressor(level, format).TryCompress(source, destination, out int written));
                        byte[] stream = destination.AsSpan(0, written).ToArray();
                        first ??= stream;
                        AssertSame(first, stream, $"{format} l{level}, {kind} of {size} bytes, into a destination of {fill:X}");

                        byte[] streamed = StreamInto(new ZlibStreamEncoder(level, format), source, fill, seed);
                        firstStream ??= streamed;
                        AssertSame(firstStream, streamed, $"{format} l{level}, {kind} of {size} bytes, streamed into destinations of {fill:X}");
                    }
                }
            }
        }
    }


    private static byte[] Compress(ZlibCompressor compressor, byte[] source, ZlibFormat format)
    {
        byte[] destination = new byte[ZlibCompressor.GetMaxCompressedLength(source.Length, format)];
        Assert.True(compressor.TryCompress(source, destination, out int written));
        return destination.AsSpan(0, written).ToArray();
    }

    private static byte[] Dirty(int length, int fill, int seed)
    {
        byte[] destination = new byte[length];
        if (fill < 0)
        {
            new Random(seed).NextBytes(destination);
        }
        else
        {
            destination.AsSpan().Fill((byte)fill);
        }

        return destination;
    }

    private static void AssertSame(byte[] expected, byte[] actual, string name) =>
        Assert.True(expected.AsSpan().SequenceEqual(actual), $"{name}: {actual.Length} bytes, a new codec's {expected.Length}");

    private static byte[] StreamInto(ZlibStreamEncoder encoder, byte[] source, int fill, int seed)
    {
        var random = new Random(seed);
        var output = new List<byte>();
        int at = 0;
        while (true)
        {
            int take = Math.Min(random.Next(1, 30_000), source.Length - at);
            bool last = at + take == source.Length;
            ReadOnlySpan<byte> piece = source.AsSpan(at, take);
            OperationStatus status;
            do
            {
                byte[] destination = Dirty(random.Next(1, 1 << 16), fill, random.Next());
                status = encoder.Compress(piece, destination, out int consumed, out int written, last);
                output.AddRange(destination.AsSpan(0, written));
                piece = piece[consumed..];
            }
            while (status == OperationStatus.DestinationTooSmall || !piece.IsEmpty);

            at += take;
            if (last)
            {
                return [.. output];
            }
        }
    }
}
