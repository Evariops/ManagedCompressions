using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ManagedCompressions.Zstd.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zstd.Tests.Compression;

/// <summary>
/// What an encoder compressed before has no bearing on what it writes next. The compressors keep their
/// tables, windows and buffers from frame to frame, some arrays they allocate are not cleared,
/// <see cref="ZstdStream"/> takes its encoder from a pool every stream of the process shares and its
/// buffers from the shared array pool, and <see cref="ZstdCompressor.CompressAsync"/> keeps its workers.
/// A frame written after any history must be the frame a new encoder writes: the same bytes, so the same
/// size, which would otherwise tell something of the data an earlier caller compressed.
/// </summary>
public sealed class EncoderIsolationTests
{
    public static TheoryData<int> Levels() => [ZstdCompressor.MinLevel, -5, -1, 1, 2, 3, 5, 7, 9, 12, 15, 17, 19, 22];

    private static readonly int[] Sizes = [1, 100, 5000, 70_000, 300_000];

    private static readonly string[] Kinds = ["text", "json", "mixed", "incompressible", "repeats"];

    /// <summary>
    /// A frame from a compressor that compressed before: the probe itself, content that holds it twice,
    /// and content of every size; with no dictionary and with one; into room for any frame and into one
    /// byte less than the probe's frame.
    /// </summary>
    [Theory]
    [MemberData(nameof(Levels))]
    public void A_frame_is_the_same_whatever_the_compressor_compressed_before(int level)
    {
        (byte[] dictionary, _) = Dictionaries.Get("json", "trained");
        foreach (bool withDictionary in (bool[])[false, true])
        {
            Func<ZstdCompressor> create = () => withDictionary
                ? new ZstdCompressor(new ZstdCompressionOptions { Level = level, Dictionary = dictionary })
                : new ZstdCompressor(level);
            ZstdCompressor reused = create();
            int seed = 1;
            foreach (int size in Sizes.Where(s => level < 16 || s <= 70_000))
            {
                foreach (string kind in Kinds)
                {
                    byte[] probe = DataKinds.Generate(kind, size, seed++);
                    byte[] expected = Compress(create(), probe);
                    string name = $"level {level}{(withDictionary ? ", dictionary" : "")}, {kind} of {size} bytes";

                    Compress(reused, probe);
                    AssertSame(expected, Compress(reused, probe), name + ", after itself");

                    Compress(reused, [.. DataKinds.Generate("text", 3000, seed++), .. probe, .. DataKinds.Generate("json", 500, seed++), .. probe]);
                    AssertSame(expected, Compress(reused, probe), name + ", after content that holds it twice");

                    foreach (int before in Sizes.Where(s => level < 16 || s <= 70_000))
                    {
                        Compress(reused, DataKinds.Generate(Kinds[before % Kinds.Length], before, seed++));
                    }

                    AssertSame(expected, Compress(reused, probe), name + ", after content of every size");

                    if (expected.Length > 1)
                    {
                        byte[] small = new byte[expected.Length - 1];
                        OperationStatus fresh = create().Compress(probe, small, out int freshConsumed, out int freshWritten);
                        Compress(reused, probe);
                        byte[] smallReused = new byte[expected.Length - 1];
                        OperationStatus again = reused.Compress(probe, smallReused, out int reusedConsumed, out int reusedWritten);
                        Assert.True(
                            fresh == again && freshConsumed == reusedConsumed && freshWritten == reusedWritten
                            && small.AsSpan(0, freshWritten).SequenceEqual(smallReused.AsSpan(0, reusedWritten)),
                            $"{name}, into {small.Length} bytes: {fresh}/{again}, {freshWritten}/{reusedWritten}");
                    }
                }
            }
        }
    }

    /// <summary>
    /// A frame streamed in pieces by an encoder that encoded other frames before, after <see cref="ZstdEncoder.Reset"/>:
    /// the frame a new encoder writes from the same pieces, with a known source length and without.
    /// </summary>
    [Theory]
    [InlineData(-5)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(9)]
    [InlineData(19)]
    public void A_streamed_frame_is_the_same_whatever_the_encoder_encoded_before(int level)
    {
        var reused = new ZstdEncoder(level);
        int seed = 1;
        foreach (int size in (int[])[1, 5000, 70_000, 400_000])
        {
            if (level >= 16 && size > 70_000)
            {
                continue;
            }

            foreach (string kind in Kinds)
            {
                foreach (bool known in (bool[])[false, true])
                {
                    byte[] probe = DataKinds.Generate(kind, size, seed++);
                    int pieces = seed;
                    byte[] expected = Stream(new ZstdEncoder(level), probe, pieces, known);
                    string name = $"level {level}, {kind} of {size} bytes, {(known ? "known" : "unknown")} length";

                    reused.Reset();
                    Stream(reused, [.. probe, .. DataKinds.Generate("text", 3000, seed++), .. probe], seed, known: false);
                    reused.Reset();
                    AssertSame(expected, Stream(reused, probe, pieces, known), name + ", after content that holds it twice");
                }
            }
        }
    }

    /// <summary>
    /// <see cref="ZstdStream"/>, whose encoder comes from the pool and whose buffers come from the shared
    /// array pool: a stream after other streams compressed other content, the probe among it, with the
    /// array pool filled with one byte then with another, writes the frame of a stream over a new encoder.
    /// </summary>
    [Fact]
    public void ZstdStream_compresses_alike_whatever_the_pools_held()
    {
        int seed = 1;
        foreach (CompressionLevel level in (CompressionLevel[])[CompressionLevel.Fastest, CompressionLevel.Optimal])
        {
            foreach (int size in (int[])[1, 5000, 200_000, 700_000])
            {
                foreach (string kind in (string[])["text", "mixed", "incompressible"])
                {
                    byte[] probe = DataKinds.Generate(kind, size, seed++);
                    int pieces = seed;
                    int numeric = level == CompressionLevel.Fastest ? 1 : ZstdCompressor.DefaultLevel;
                    byte[] expected = ThroughStream(output => new ZstdStream(output, new ZstdEncoder(numeric), leaveOpen: true), probe, pieces);
                    string name = $"{level}, {kind} of {size} bytes";
                    foreach (byte fill in (byte[])[0x11, 0xEE])
                    {
                        ThroughStream(output => new ZstdStream(output, level, leaveOpen: true), [.. probe, .. DataKinds.Generate("json", 4000, seed++), .. probe], seed);
                        Poison(fill);
                        AssertSame(expected, ThroughStream(output => new ZstdStream(output, level, leaveOpen: true), probe, pieces), $"{name}, pool filled with {fill:X2}");
                    }
                }
            }
        }
    }

    /// <summary>
    /// <see cref="ZstdCompressor.CompressAsync"/>, its jobs on workers it keeps and in buffers rented from
    /// the shared pool: after other content compressed, the probe among it, and with the pool filled with
    /// one byte then with another, the frames of a new compressor, as a single frame and as a frame per job.
    /// </summary>
    [Theory]
    [InlineData(1, ZstdJobFrames.Single)]
    [InlineData(1, ZstdJobFrames.Independent)]
    [InlineData(3, ZstdJobFrames.Single)]
    [InlineData(3, ZstdJobFrames.Independent)]
    public async Task CompressAsync_writes_alike_whatever_its_workers_compressed_before(int level, ZstdJobFrames frames)
    {
        Func<ZstdCompressor> create = () => new ZstdCompressor(level) { JobFrames = frames, JobSizeOverride = 256 << 10 };
        ZstdCompressor reused = create();
        int seed = 1;
        foreach (string kind in (string[])["text", "mixed", "repeats"])
        {
            byte[] probe = DataKinds.Generate(kind, 1_300_000, seed++);
            byte[] expected = await CompressAsync(create(), probe);
            foreach (byte fill in (byte[])[0x11, 0xEE])
            {
                await CompressAsync(reused, [.. probe.AsSpan(700_000), .. DataKinds.Generate("json", 300_000, seed++), .. probe.AsSpan(0, 700_000)]);
                Poison(fill);
                AssertSame(expected, await CompressAsync(reused, probe), $"level {level}, {frames}, {kind}, pool filled with {fill:X2}");
            }
        }
    }

    /// <summary>
    /// A frame written into a destination that held zeros, ones, or random bytes, as a rented buffer may,
    /// is the same bytes, from the one-shot compressor and from the streaming encoder.
    /// </summary>
    [Theory]
    [MemberData(nameof(Levels))]
    public void A_frame_is_the_same_whatever_its_destination_held(int level)
    {
        int seed = 1;
        foreach (int size in Sizes.Where(s => level < 16 || s <= 70_000))
        {
            foreach (string kind in Kinds)
            {
                byte[] source = DataKinds.Generate(kind, size, seed++);
                byte[]? first = null;
                byte[]? firstStream = null;
                foreach (int fill in (int[])[0x00, 0xFF, -1])
                {
                    byte[] destination = Dirty(ZstdCompressor.GetMaxCompressedLength(source.Length), fill, seed);
                    Assert.Equal(OperationStatus.Done, new ZstdCompressor(level).Compress(source, destination, out _, out int written));
                    byte[] frame = destination.AsSpan(0, written).ToArray();
                    first ??= frame;
                    AssertSame(first, frame, $"level {level}, {kind} of {size} bytes, into a destination of {fill:X}");

                    byte[] streamed = StreamInto(new ZstdEncoder(level), source, fill, seed);
                    firstStream ??= streamed;
                    AssertSame(firstStream, streamed, $"level {level}, {kind} of {size} bytes, streamed into destinations of {fill:X}");
                }
            }
        }
    }

    /// <summary>
    /// The compressors allocate some of their buffers uninitialized (the block buffer, the streaming
    /// encoder's input and output, the sequence store, the Huffman streams): a new compressor made on
    /// pinned memory dirtied with one byte, then with another, writes the frame one made on clean memory
    /// writes, one-shot and streamed.
    /// </summary>
    [Theory]
    [MemberData(nameof(Levels))]
    public void A_frame_is_the_same_whatever_the_memory_its_compressor_got(int level)
    {
        int seed = 1;
        foreach (string kind in Kinds)
        {
            byte[] source = DataKinds.Generate(kind, level >= 16 ? 70_000 : 300_000, seed++);
            byte[] clean = Compress(new ZstdCompressor(level), source);
            byte[] cleanStream = Stream(new ZstdEncoder(level), source, seed, known: false);
            foreach (byte fill in (byte[])[0x11, 0xEE])
            {
                DirtyPinnedHeap(fill);
                AssertSame(clean, Compress(new ZstdCompressor(level), source), $"level {level}, {kind}, memory dirtied with {fill:X2}");
                DirtyPinnedHeap(fill);
                AssertSame(cleanStream, Stream(new ZstdEncoder(level), source, seed, known: false), $"level {level}, {kind}, streamed, memory dirtied with {fill:X2}");
            }
        }
    }

    /// <summary>
    /// Pinned arrays filled with <paramref name="fill"/>, then let go and collected: the pinned heap's next
    /// allocations that skip clearing may land on that memory.
    /// </summary>
    private static void DirtyPinnedHeap(byte fill)
    {
        var arrays = new List<byte[]>();
        for (int size = 4096; size <= 8 << 20; size <<= 1)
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
    private static byte[] StreamInto(ZstdEncoder encoder, byte[] source, int fill, int seed)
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

    /// <summary>
    /// <see cref="ZstdCompressor.CompressAsync"/> after calls that failed: a destination too small, which
    /// stops the jobs and throws once those running have ended, and a cancellation mid-way. The next call
    /// writes a new compressor's frames, and so does <see cref="ZstdDecompressor.DecompressAsync"/>, kept,
    /// after frames it refused.
    /// </summary>
    [Theory]
    [InlineData(ZstdJobFrames.Single)]
    [InlineData(ZstdJobFrames.Independent)]
    public async Task The_parallel_codecs_are_clean_after_a_failed_call(ZstdJobFrames frames)
    {
        Func<ZstdCompressor> create = () => new ZstdCompressor(3) { JobFrames = frames, JobSizeOverride = 256 << 10 };
        ZstdCompressor reused = create();
        var decompressor = new ZstdDecompressor();
        CancellationToken token = TestContext.Current.CancellationToken;
        int seed = 1;
        foreach (string kind in (string[])["text", "mixed"])
        {
            byte[] probe = DataKinds.Generate(kind, 1_300_000, seed++);
            byte[] expected = await CompressAsync(create(), probe);

            byte[] other = DataKinds.Generate("incompressible", 1_300_000, seed++);
            await Assert.ThrowsAsync<ArgumentException>(async () => await reused.CompressAsync(other, new byte[100_000], 4, token));
            AssertSame(expected, await CompressAsync(reused, probe), $"{frames}, {kind}, after a destination too small");

            using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                cancel.CancelAfter(1);
                try
                {
                    await reused.CompressAsync(other, new byte[ZstdCompressor.GetMaxCompressedLength(other.Length) + (64 << 10)], 4, cancel.Token);
                }
                catch (OperationCanceledException)
                {
                }
            }

            AssertSame(expected, await CompressAsync(reused, probe), $"{frames}, {kind}, after a cancelled call");

            byte[] content = new byte[probe.Length + 100];
            byte[] broken = (byte[])expected.Clone();
            broken[broken.Length / 2] ^= 0x5A;
            try
            {
                await decompressor.DecompressAsync(broken, content, 4, token);
            }
            catch (InvalidDataException)
            {
            }

            byte[] decoded = new byte[probe.Length + 100];
            Assert.Equal(probe.Length, await decompressor.DecompressAsync(expected, decoded, 4, token));
            Assert.True(decoded.AsSpan(0, probe.Length).SequenceEqual(probe), $"{frames}, {kind}: decoded otherwise after a refused frame");
        }
    }

    private static byte[] Compress(ZstdCompressor compressor, byte[] source)
    {
        byte[] destination = new byte[ZstdCompressor.GetMaxCompressedLength(source.Length)];
        Assert.Equal(OperationStatus.Done, compressor.Compress(source, destination, out _, out int written));
        return destination.AsSpan(0, written).ToArray();
    }

    private static async Task<byte[]> CompressAsync(ZstdCompressor compressor, byte[] source)
    {
        byte[] destination = new byte[ZstdCompressor.GetMaxCompressedLength(source.Length) + (64 << 10)];
        int written = await compressor.CompressAsync(source, destination, maxDegreeOfParallelism: 4);
        return destination.AsSpan(0, written).ToArray();
    }

    /// <summary>The source through the encoder in pieces of the sizes <paramref name="seed"/> draws, the last one final.</summary>
    private static byte[] Stream(ZstdEncoder encoder, byte[] source, int seed, bool known)
    {
        if (known)
        {
            encoder.SetSourceLength(source.Length);
        }

        var random = new Random(seed);
        var output = new ArrayBufferWriter<byte>();
        int at = 0;
        while (true)
        {
            int take = Math.Min(Piece(random), source.Length - at);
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
        }
    }

    private static byte[] ThroughStream(Func<Stream, ZstdStream> open, byte[] source, int seed)
    {
        var random = new Random(seed);
        using var output = new MemoryStream();
        using (ZstdStream zstd = open(output))
        {
            for (int at = 0; at < source.Length;)
            {
                int take = Math.Min(Piece(random), source.Length - at);
                zstd.Write(source, at, take);
                at += take;
            }
        }

        return output.ToArray();
    }

    private static int Piece(Random random) => random.Next(6) switch
    {
        0 => random.Next(1, 16),
        1 => random.Next(16, 1000),
        2 => random.Next(128 << 10, 400 << 10),
        _ => random.Next(1000, 70_000),
    };

    /// <summary>Two arrays of each bucket of the shared pool up to 4 MiB, filled with <paramref name="fill"/>.</summary>
    private static void Poison(byte fill)
    {
        for (int size = 16; size <= 4 << 20; size <<= 1)
        {
            byte[] one = ArrayPool<byte>.Shared.Rent(size);
            byte[] two = ArrayPool<byte>.Shared.Rent(size);
            one.AsSpan().Fill(fill);
            two.AsSpan().Fill(fill);
            ArrayPool<byte>.Shared.Return(one);
            ArrayPool<byte>.Shared.Return(two);
        }
    }

    private static void AssertSame(byte[] expected, byte[] actual, string name) =>
        Assert.True(expected.AsSpan().SequenceEqual(actual), $"{name}: {actual.Length} bytes, a new encoder's {expected.Length}");
}
