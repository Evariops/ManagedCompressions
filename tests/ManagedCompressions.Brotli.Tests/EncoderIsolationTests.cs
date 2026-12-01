using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using ManagedCompressions.Brotli.Tests.Support;
using Xunit;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>
/// What a Brotli encoder compressed before, and what the memory it allocates without clearing held, have
/// no bearing on what it writes next. The encoders keep their ring buffer, hashers and tables from stream
/// to stream, and allocate them uninitialized (<see cref="GC.AllocateUninitializedArray{T}"/>): a stream
/// written after any history, or from memory another array left dirty, must be the stream a new encoder
/// writes on clean memory, the same bytes, so the same size.
/// </summary>
public sealed class EncoderIsolationTests
{
    public static TheoryData<int, int> QualitiesAndWindows()
    {
        var data = new TheoryData<int, int>();
        foreach (int quality in (int[])[0, 1, 2, 3, 4, 5, 7, 9, 10, 11])
        {
            foreach (int window in (int[])[10, 16, 22])
            {
                data.Add(quality, window);
            }
        }

        return data;
    }

    private static readonly string[] Kinds = ["text", "json", "mixed", "incompressible", "repeats"];

    /// <summary>
    /// <see cref="BrotliCompressor"/> kept from stream to stream: the probe after itself, after content
    /// that holds it twice, and after content of every size, then the probe from a new compressor made on
    /// memory dirtied with one byte, then with another.
    /// </summary>
    [Theory]
    [MemberData(nameof(QualitiesAndWindows))]
    public void A_stream_is_the_same_whatever_the_compressor_compressed_before(int quality, int window)
    {
        int[] sizes = quality >= 10 ? [1, 100, 5000] : [1, 100, 5000, 70_000, 300_000];
        var reused = new BrotliCompressor(quality, window);
        int seed = quality * 100 + window;
        foreach (int size in sizes)
        {
            foreach (string kind in Kinds)
            {
                byte[] probe = DataKinds.Generate(kind, size, seed++);
                byte[] expected = Compress(new BrotliCompressor(quality, window), probe);
                string name = $"quality {quality}, window {window}, {kind} of {size} bytes";

                Compress(reused, probe);
                AssertSame(expected, Compress(reused, probe), name + ", after itself");

                Compress(reused, [.. DataKinds.Generate("text", 3000, seed++), .. probe, .. probe]);
                AssertSame(expected, Compress(reused, probe), name + ", after content that holds it twice");

                foreach (int before in sizes)
                {
                    Compress(reused, DataKinds.Generate(Kinds[before % Kinds.Length], before, seed++));
                }

                AssertSame(expected, Compress(reused, probe), name + ", after content of every size");
            }
        }

        // Once per quality and window, the collections being slow: a new compressor on dirtied memory.
        byte[] mixed = DataKinds.Generate("mixed", sizes[^1], seed);
        byte[] clean = Compress(new BrotliCompressor(quality, window), mixed);
        foreach (byte fill in (byte[])[0x11, 0xEE])
        {
            DirtyPinnedHeap(fill);
            AssertSame(clean, Compress(new BrotliCompressor(quality, window), mixed), $"quality {quality}, window {window}, a new compressor on memory dirtied with {fill:X2}");
        }
    }

    /// <summary>
    /// <see cref="BrotliStreamEncoder"/> after <see cref="BrotliStreamEncoder.Reset"/>, in pieces with
    /// flushes between some: the stream a new encoder writes from the same pieces.
    /// </summary>
    [Theory]
    [InlineData(1, 16)]
    [InlineData(4, 22)]
    [InlineData(6, 12)]
    [InlineData(9, 22)]
    [InlineData(11, 16)]
    public void A_streamed_stream_is_the_same_whatever_the_encoder_encoded_before(int quality, int window)
    {
        var reused = new BrotliStreamEncoder(quality, window);
        int seed = quality * 100 + window;
        foreach (int size in quality >= 10 ? (int[])[1, 5000, 30_000] : [1, 5000, 70_000, 400_000])
        {
            foreach (string kind in Kinds)
            {
                byte[] probe = DataKinds.Generate(kind, size, seed++);
                int pieces = seed;
                byte[] expected = Stream(new BrotliStreamEncoder(quality, window), probe, pieces);
                reused.Reset();
                Stream(reused, [.. probe, .. DataKinds.Generate("json", 3000, seed++), .. probe], seed);
                reused.Reset();
                AssertSame(expected, Stream(reused, probe, pieces), $"quality {quality}, window {window}, {kind} of {size} bytes");
            }
        }

        byte[] mixed = DataKinds.Generate("mixed", quality >= 10 ? 30_000 : 400_000, seed);
        byte[] clean = Stream(new BrotliStreamEncoder(quality, window), mixed, seed);
        foreach (byte fill in (byte[])[0x11, 0xEE])
        {
            DirtyPinnedHeap(fill);
            AssertSame(clean, Stream(new BrotliStreamEncoder(quality, window), mixed, seed), $"quality {quality}, window {window}, a new encoder on memory dirtied with {fill:X2}");
        }
    }

    /// <summary>
    /// The bit writers OR their bits into the byte at their position, which must hold zeros past it: a
    /// stream written into a destination that held zeros, ones, or random bytes, as a rented buffer may,
    /// must be the same bytes, from either encoder.
    /// </summary>
    [Theory]
    [MemberData(nameof(QualitiesAndWindows))]
    public void A_stream_is_the_same_whatever_its_destination_held(int quality, int window)
    {
        int seed = quality * 100 + window;
        foreach (int size in quality >= 10 ? (int[])[1, 100, 5000] : [1, 100, 5000, 70_000])
        {
            foreach (string kind in Kinds)
            {
                byte[] source = DataKinds.Generate(kind, size, seed++);
                byte[]? first = null;
                byte[]? firstStream = null;
                foreach (int fill in (int[])[0x00, 0xFF, -1])
                {
                    byte[] destination = Dirty(BrotliCompressor.GetMaxCompressedLength(source.Length), fill, seed);
                    Assert.Equal(OperationStatus.Done, new BrotliCompressor(quality, window).Compress(source, destination, out _, out int written));
                    byte[] stream = destination.AsSpan(0, written).ToArray();
                    first ??= stream;
                    AssertSame(first, stream, $"quality {quality}, window {window}, {kind} of {size} bytes, into a destination of {fill:X}");

                    byte[] streamed = StreamInto(new BrotliStreamEncoder(quality, window), source, fill, seed);
                    firstStream ??= streamed;
                    AssertSame(firstStream, streamed, $"quality {quality}, window {window}, {kind} of {size} bytes, streamed into destinations of {fill:X}");
                }
            }
        }
    }

    /// <summary>A destination of <paramref name="length"/> bytes holding <paramref name="fill"/>, or random bytes for -1.</summary>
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

    /// <summary>The source through the encoder in pieces, each call's output written into a dirty buffer first.</summary>
    private static byte[] StreamInto(BrotliStreamEncoder encoder, byte[] source, int fill, int seed)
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

    private static byte[] Compress(BrotliCompressor compressor, byte[] source)
    {
        byte[] destination = new byte[BrotliCompressor.GetMaxCompressedLength(source.Length)];
        Assert.Equal(OperationStatus.Done, compressor.Compress(source, destination, out _, out int written));
        return destination.AsSpan(0, written).ToArray();
    }

    /// <summary>The source in pieces of the sizes <paramref name="seed"/> draws, a flush after some, the last one final.</summary>
    private static byte[] Stream(BrotliStreamEncoder encoder, byte[] source, int seed)
    {
        var random = new Random(seed);
        var output = new ArrayBufferWriter<byte>();
        int at = 0;
        while (true)
        {
            int take = Math.Min(random.Next(4) == 0 ? random.Next(1, 64) : random.Next(1000, 100_000), source.Length - at);
            bool last = at + take == source.Length;
            ReadOnlySpan<byte> piece = source.AsSpan(at, take);
            OperationStatus status;
            do
            {
                status = encoder.Compress(piece, output.GetSpan(1 << 17), out int consumed, out int written, last);
                output.Advance(written);
                piece = piece[consumed..];
            }
            while (status == OperationStatus.DestinationTooSmall || !piece.IsEmpty);

            at += take;
            if (last)
            {
                return output.WrittenSpan.ToArray();
            }

            if (random.Next(3) == 0)
            {
                OperationStatus flush;
                do
                {
                    flush = encoder.Flush(output.GetSpan(1 << 17), out int flushed);
                    output.Advance(flushed);
                }
                while (flush == OperationStatus.DestinationTooSmall);
            }
        }
    }

    /// <summary>
    /// Pinned arrays of the sizes the encoders allocate, filled with <paramref name="fill"/>, then let go
    /// and collected: the pinned heap's next allocations that skip clearing may land on that memory.
    /// </summary>
    private static void DirtyPinnedHeap(byte fill)
    {
        var arrays = new List<byte[]>();
        for (int size = 4096; size <= 4 << 20; size <<= 1)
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

    private static void AssertSame(byte[] expected, byte[] actual, string name) =>
        Assert.True(expected.AsSpan().SequenceEqual(actual), $"{name}: {actual.Length} bytes, a new encoder's {expected.Length}");
}
