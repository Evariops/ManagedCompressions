using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Zlib.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zlib.Tests;

/// <summary>
/// What a zlib decoder did before, and what the memory it allocates without clearing held, have no bearing
/// on what it does next. The decoders keep their tables, allocated uninitialized, and the stream decoder its
/// history buffer. A stream decoded by a decoder after any history, or by one made on memory another array
/// left dirty, must give the same statuses, counts and reasons as a new decoder on clean memory, and leave
/// the same bytes in the whole destination, past the content too.
/// </summary>
public sealed class IsolationTests
{
    private static readonly ZlibFormat[] Formats = [ZlibFormat.Deflate, ZlibFormat.Zlib, ZlibFormat.Gzip];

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
}
