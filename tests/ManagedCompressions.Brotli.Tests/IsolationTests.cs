using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using ManagedCompressions.Brotli.Tests.Support;
using Xunit;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>
/// What a decoder decoded before, and what <see cref="ArrayPool{T}.Shared"/> holds, have no bearing on
/// what it decodes next. <see cref="BrotliStreamDecoder"/> rents its input and its window from the
/// shared pool, whose arrays hold whatever any code of the process left in them, and both decoders keep
/// their tables and buffers from one stream to the next: a byte read past what the stream wrote, and
/// let into the content, would be another party's.
/// </summary>
public sealed class IsolationTests
{
    /// <summary>The streams, valid or broken: fewer in Debug, whose assertions make each slower.</summary>
    private static readonly int Trials = TestBuild.Debug ? 800 : 4000;

    /// <summary>The content compared, at most: a broken stream may declare megabytes.</summary>
    private const int MaxContent = 1 << 20;

    /// <summary>The pool's buckets filled before a decoder rents: 16 bytes to 1 MiB, two arrays each.</summary>
    private const int PoisonedUpTo = 1 << 20;

    private static readonly Lazy<byte[][]> Corpus = new(BuildCorpus);

    /// <summary>
    /// Each stream, valid or broken, handed over in pieces of random sizes into destinations of random
    /// sizes, through a new <see cref="BrotliStreamDecoder"/> after the shared pool is filled with one
    /// byte, then with another, and through a decoder that decoded another stream before: the same
    /// verdict, the same error, the same input taken, the same content. The pieces cut the meta-blocks
    /// anywhere, so that the decoder goes back to its last checkpoint often, with input past the end
    /// of what it holds in its rented buffer.
    /// </summary>
    [Fact]
    public void A_stream_decodes_alike_whatever_the_pool_and_the_decoder_held_before()
    {
        byte[][] corpus = Corpus.Value;
        byte[] earlier = Compress(DataKinds.Generate("text", 60_000, 99), 5, 16);
        var random = new Random(20261128);
        var reused = new BrotliStreamDecoder();
        int poolDiffers = 0;
        int reuseDiffers = 0;
        int earlierRefused = 0;
        string? first = null;
        for (int i = 0; i < Trials; i++)
        {
            byte[] stream = Mutate(random, corpus[random.Next(corpus.Length)]);
            int seed = random.Next();

            Outcome a = Fresh(stream, seed, 0x11);
            Outcome b = Fresh(stream, seed, 0xEE);
            if (!a.SameAs(b))
            {
                poolDiffers++;
                first ??= $"stream {i}, pool 0x11: {a}; pool 0xEE: {b}";
            }

            // Every other stream right after the last one, decoded or refused; the others after a valid
            // one, checked after the comparisons: a decoder that fails it must still be compared.
            if (i % 2 == 0)
            {
                reused.Reset();
                earlierRefused += Feed(reused, earlier, seed).Status == OperationStatus.Done ? 0 : 1;
            }

            reused.Reset();
            Outcome c = Feed(reused, stream, seed);
            if (!a.SameAs(c))
            {
                reuseDiffers++;
                first ??= $"stream {i}, new decoder: {a}; reused decoder: {c}";
            }
        }

        Assert.True(poolDiffers + reuseDiffers == 0, $"of {Trials} streams, {poolDiffers} decode otherwise with another pool, {reuseDiffers} after another stream; first: {first}");
        Assert.True(earlierRefused == 0, $"the earlier stream, valid, failed to decode {earlierRefused} times");
    }

    /// <summary>
    /// The one-shot decoder, which decodes into the caller's destination, kept from stream to stream,
    /// against a new one, and a new one made on pinned memory dirtied with one byte then another (its
    /// tables are allocated uninitialized): each stream decodes to the same verdict and content, and
    /// leaves the same bytes in the whole destination, past the content too. Right after a refused
    /// stream as well as after a decoded one.
    /// </summary>
    [Fact]
    public void A_stream_decodes_alike_in_one_shot_whatever_the_decoder_decoded_before()
    {
        const int Room = 1 << 17;
        byte[][] corpus = Corpus.Value;
        byte[] earlier = Compress(DataKinds.Generate("json", 60_000, 98), 11, 16);
        var random = new Random(20261129);
        var reused = new BrotliDecompressor();
        byte[] scratch = new byte[Room];
        byte[] freshOutput = new byte[Room];
        byte[] reusedOutput = new byte[Room];
        int differ = 0;
        string? first = null;
        for (int i = 0; i < Trials; i++)
        {
            byte[] stream = Mutate(random, corpus[random.Next(corpus.Length)]);
            int capacity = random.Next(3) == 0 ? random.Next(Room) : Room;
            freshOutput.AsSpan(0, capacity).Fill(0xC3);
            reusedOutput.AsSpan(0, capacity).Fill(0xC3);
            if (i % 100 == 0)
            {
                DirtyPinnedHeap((byte)(i / 100 % 2 == 0 ? 0x11 : 0xEE));
            }

            var fresh = new BrotliDecompressor();
            OperationStatus a = fresh.Decompress(stream, freshOutput.AsSpan(0, capacity), out int aConsumed, out int aWritten);

            // Every other stream right after the last one, decoded or refused; the others after a valid one.
            if (i % 2 == 0)
            {
                Assert.Equal(OperationStatus.Done, reused.Decompress(earlier, scratch, out _, out _));
            }

            OperationStatus b = reused.Decompress(stream, reusedOutput.AsSpan(0, capacity), out int bConsumed, out int bWritten);
            if (a != b || fresh.LastError != reused.LastError || aConsumed != bConsumed || aWritten != bWritten
                || !freshOutput.AsSpan(0, capacity).SequenceEqual(reusedOutput.AsSpan(0, capacity)))
            {
                differ++;
                first ??= $"stream {i}: new {a} ({fresh.LastError}) {aConsumed}/{aWritten}, reused {b} ({reused.LastError}) {bConsumed}/{bWritten}";
            }
        }

        Assert.True(differ == 0, $"of {Trials} streams, {differ} decode otherwise after another stream; first: {first}");
    }

    /// <summary>
    /// Pinned arrays filled with <paramref name="fill"/>, then let go and collected: the pinned heap's next
    /// allocations that skip clearing may land on that memory.
    /// </summary>
    private static void DirtyPinnedHeap(byte fill)
    {
        var arrays = new List<byte[]>();
        for (int size = 4096; size <= 1 << 20; size <<= 1)
        {
            for (int n = 0; n < 2; n++)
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

    /// <summary>Content of every kind and three sizes, at qualities and windows across their ranges.</summary>
    private static byte[][] BuildCorpus()
    {
        var streams = new List<byte[]>();
        int seed = 1;
        foreach (int quality in (int[])[0, 1, 2, 4, 5, 9, 10, 11])
        {
            foreach (int window in (int[])[10, 12, 16])
            {
                foreach (string kind in DataKinds.All)
                {
                    foreach (int size in (int[])[50, 2000, 30_000])
                    {
                        if (quality >= 10 && size > 2000)
                        {
                            continue;
                        }

                        streams.Add(Compress(DataKinds.Generate(kind, size, seed++), quality, window));
                    }
                }
            }
        }

        // Meta-blocks that grow past the room the window leaves, a flush after each: the stream decoder
        // must then grow its history while it keeps the window, into a buffer it rents.
        foreach (int quality in (int[])[1, 5, 9])
        {
            foreach (int window in (int[])[10, 12])
            {
                foreach (string kind in (string[])["text", "mixed", "repeats", "random64"])
                {
                    streams.Add(CompressFlushed(DataKinds.Generate(kind, 60_000, seed++), quality, window, [50, 300, 2000, 9000, 25_000]));
                }
            }
        }

        return [.. streams];
    }

    /// <summary>The content in chunks of the given sizes, then the rest, each chunk flushed: a meta-block each, at least.</summary>
    private static byte[] CompressFlushed(byte[] content, int quality, int window, int[] chunks)
    {
        var encoder = new BrotliStreamEncoder(quality, window);
        var output = new ArrayBufferWriter<byte>();
        int at = 0;
        foreach (int chunk in chunks.Append(content.Length))
        {
            int end = Math.Min(content.Length, at + chunk);
            bool last = end == content.Length;
            ReadOnlySpan<byte> source = content.AsSpan(at, end - at);
            while (true)
            {
                OperationStatus status = encoder.Compress(source, output.GetSpan(1 << 16), out int consumed, out int written, last);
                output.Advance(written);
                source = source[consumed..];
                if (status == OperationStatus.Done && source.IsEmpty)
                {
                    break;
                }

                Assert.True(status is OperationStatus.Done or OperationStatus.DestinationTooSmall, $"compress: {status}");
            }

            if (last)
            {
                break;
            }

            OperationStatus flush;
            do
            {
                flush = encoder.Flush(output.GetSpan(1 << 16), out int flushed);
                output.Advance(flushed);
            }
            while (flush == OperationStatus.DestinationTooSmall);

            at = end;
        }

        return output.WrittenSpan.ToArray();
    }

    private static byte[] Compress(byte[] content, int quality, int window)
    {
        byte[] output = new byte[BrotliCompressor.GetMaxCompressedLength(content.Length)];
        Assert.Equal(OperationStatus.Done, new BrotliCompressor(quality, window).Compress(content, output, out _, out int written));
        return output.AsSpan(0, written).ToArray();
    }

    /// <summary>The stream as it is, or with bits flipped, a byte changed, its end cut, a range overwritten, or a range repeated.</summary>
    private static byte[] Mutate(Random random, byte[] stream)
    {
        byte[] mutated = (byte[])stream.Clone();
        int at = random.Next(mutated.Length);
        switch (random.Next(6))
        {
            case 0:
                return mutated;
            case 1:
                for (int n = random.Next(1, 5); n > 0; n--)
                {
                    mutated[random.Next(mutated.Length)] ^= (byte)(1 << random.Next(8));
                }

                return mutated;
            case 2:
                mutated[at] = (byte)random.Next(256);
                return mutated;
            case 3:
                return mutated.AsSpan(0, at).ToArray();
            case 4:
                random.NextBytes(mutated.AsSpan(at, Math.Min(random.Next(1, 64), mutated.Length - at)));
                return mutated;
            default:
                int length = Math.Min(random.Next(1, 256), mutated.Length - at);
                return [.. mutated.AsSpan(0, at + length), .. mutated.AsSpan(at)];
        }
    }

    /// <summary>A new decoder, after the shared pool's arrays are filled with <paramref name="fill"/>.</summary>
    private static Outcome Fresh(byte[] stream, int seed, byte fill)
    {
        Poison(fill);
        using var decoder = new BrotliStreamDecoder();
        return Feed(decoder, stream, seed);
    }

    /// <summary>
    /// Fills two arrays of each of the shared pool's buckets up to <see cref="PoisonedUpTo"/> and returns
    /// them: the next arrays this thread rents there hold that byte.
    /// </summary>
    private static void Poison(byte fill)
    {
        for (int size = 16; size <= PoisonedUpTo; size <<= 1)
        {
            byte[] one = ArrayPool<byte>.Shared.Rent(size);
            byte[] two = ArrayPool<byte>.Shared.Rent(size);
            one.AsSpan().Fill(fill);
            two.AsSpan().Fill(fill);
            ArrayPool<byte>.Shared.Return(one);
            ArrayPool<byte>.Shared.Return(two);
        }
    }

    /// <summary>
    /// The stream through the decoder in pieces of the sizes <paramref name="seed"/> draws, into
    /// destinations of the sizes it draws, until it ends, is refused, runs out, or passes <see cref="MaxContent"/>.
    /// </summary>
    private static Outcome Feed(BrotliStreamDecoder decoder, byte[] stream, int seed)
    {
        var random = new Random(seed);
        var content = new ArrayBufferWriter<byte>();
        int at = 0;
        int stalls = 0;
        OperationStatus status;
        while (true)
        {
            int take = Math.Min(Draw(random), stream.Length - at);
            int room = Math.Min(Draw(random), MaxContent - content.WrittenCount);
            Span<byte> destination = room == 0 ? [] : content.GetSpan(room)[..room];
            status = decoder.Decompress(stream.AsSpan(at, take), destination, out int consumed, out int written);
            content.Advance(written);
            at += consumed;
            if (status is OperationStatus.Done or OperationStatus.InvalidData || content.WrittenCount >= MaxContent)
            {
                break;
            }

            if (status == OperationStatus.NeedMoreData && at == stream.Length)
            {
                break;
            }

            stalls = consumed == 0 && written == 0 ? stalls + 1 : 0;
            if (stalls > 8)
            {
                break;
            }
        }

        return new Outcome(status, decoder.LastError, at, content.WrittenSpan.ToArray());
    }

    /// <summary>Mostly a few bytes to a few KiB, sometimes nothing or a single byte.</summary>
    private static int Draw(Random random) => random.Next(8) switch
    {
        0 => random.Next(2),
        1 => random.Next(2, 16),
        2 => random.Next(16, 300),
        _ => random.Next(300, 20_000),
    };

    private sealed record Outcome(OperationStatus Status, BrotliError Error, int Consumed, byte[] Content)
    {
        public bool SameAs(Outcome other) =>
            Status == other.Status && Error == other.Error && Consumed == other.Consumed && Content.AsSpan().SequenceEqual(other.Content);

        public override string ToString() => $"{Status} ({Error}), {Consumed} bytes taken, {Content.Length} written";
    }
}
