using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using ManagedCompressions.Zstd.Tests.Fuzz;
using ManagedCompressions.Zstd.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zstd.Tests.Streaming;

/// <summary>
/// The decoding paths <see cref="EarlierFrameTests"/> leaves out: <see cref="ZstdStream"/>, whose
/// decoder comes from the pool and whose buffers come from the shared array pool; a dictionary given
/// with the call, copied into a buffer the decompressor keeps; and
/// <see cref="ZstdDecompressor.DecompressAsync"/>, its workers kept. Each decodes alike whatever was
/// decoded before and whatever the pools hold, and writes the same bytes into its destination,
/// past the content too.
/// </summary>
public sealed class DecoderIsolationTests
{
    private static readonly int Trials = TestBuild.Debug ? 200 : 600;

    /// <summary>
    /// Frames, valid or broken, read in pieces of random sizes through a <see cref="ZstdStream"/> over
    /// the pool's decoder, after another stream decoded other content, with the array pool filled with
    /// one byte then another: what a stream over a new decoder reads, and the same failure.
    /// </summary>
    [Fact]
    public void ZstdStream_decompresses_alike_whatever_the_pools_held()
    {
        var random = new Random(20261128);
        List<byte[]> frames = Frames(random);
        var mutator = new FrameMutator(random, frames);
        byte[] earlier = NativeZstd.Compress(DataKinds.Generate("text", 300_000, 77), new NativeZstdOptions { Quality = 3 }, noContentSize: true);
        int differ = 0;
        string? first = null;
        for (int i = 0; i < Trials; i++)
        {
            byte[] frame = random.Next(3) == 0 ? frames[random.Next(frames.Count)] : mutator.Mutate(frames[random.Next(frames.Count)]);
            int seed = random.Next();
            (string verdict, byte[] content) expected = Read(new ZstdDecoder(), frame, seed);
            foreach (byte fill in (byte[])[0x11, 0xEE])
            {
                Read(null, earlier, seed);
                Poison(fill);
                (string verdict, byte[] content) actual = Read(null, frame, seed);
                if (actual.verdict != expected.verdict || !actual.content.AsSpan().SequenceEqual(expected.content))
                {
                    differ++;
                    first ??= $"frame {i}, pool filled with {fill:X2}: {actual.verdict}, {actual.content.Length} bytes; a new decoder: {expected.verdict}, {expected.content.Length} bytes";
                }
            }
        }

        Assert.True(differ == 0, $"of {Trials} frames, {differ} read otherwise; first: {first}");
    }

    /// <summary>
    /// Frames compressed with raw dictionaries of several sizes, small ones copied by the decompressor
    /// into a buffer it keeps, each decoded with its dictionary given with the call, by a new
    /// decompressor and by one that decoded with a larger dictionary just before: the same verdict and
    /// content, and the same bytes in the whole destination, past the content too.
    /// </summary>
    [Fact]
    public void A_frame_decodes_alike_with_a_call_dictionary_whatever_was_decoded_before()
    {
        var random = new Random(20261129);
        int[] dictionarySizes = [64, 300, 1000, 2048, 2049, 6000];
        byte[][] dictionaries = [.. dictionarySizes.Select(size => DataKinds.Generate("json", size, size))];
        byte[] large = DataKinds.Generate("text", ZstdDecompressor.CopiedDictionaryMax, 5);
        byte[] largeFrame = NativeZstd.Compress(DataKinds.Generate("text", 20_000, 6), new NativeZstdOptions { Quality = 3, Dictionary = NativeZstdDictionary.Create(large) });
        var reused = new ZstdDecompressor();
        int differ = 0;
        string? first = null;
        for (int i = 0; i < Trials; i++)
        {
            int which = random.Next(dictionaries.Length);
            byte[] dictionary = dictionaries[which];
            byte[] content = [.. dictionary.AsSpan(random.Next(dictionary.Length)), .. DataKinds.Generate(DataKinds.All[random.Next(DataKinds.All.Length)], random.Next(1, 5000), i), .. dictionary.AsSpan(0, random.Next(dictionary.Length))];
            byte[] frame = NativeZstd.Compress(content, new NativeZstdOptions { Quality = random.Next(1, 20), Dictionary = NativeZstdDictionary.Create(dictionary) }, noContentSize: random.Next(2) == 0);
            int capacity = content.Length + random.Next(64);

            byte[] a = Filled(capacity);
            var fresh = new ZstdDecompressor();
            OperationStatus aStatus = fresh.Decompress(frame, a, dictionary, out int aConsumed, out int aWritten);

            byte[] scratch = new byte[100_000];
            Assert.Equal(OperationStatus.Done, reused.Decompress(largeFrame, scratch, large, out _, out _));
            byte[] b = Filled(capacity);
            OperationStatus bStatus = reused.Decompress(frame, b, dictionary, out int bConsumed, out int bWritten);
            if (aStatus != bStatus || aConsumed != bConsumed || aWritten != bWritten || !a.AsSpan().SequenceEqual(b))
            {
                differ++;
                first ??= $"frame {i}, dictionary of {dictionary.Length} bytes: new {aStatus} {aWritten}, reused {bStatus} {bWritten}, destinations {(a.AsSpan().SequenceEqual(b) ? "alike" : "differ")}";
            }
        }

        Assert.True(differ == 0, $"of {Trials} frames, {differ} decode otherwise; first: {first}");
    }

    /// <summary>
    /// What the decoders that write into the caller's destination leave past the content depends on the
    /// frame alone: frames, valid or broken, decoded into destinations filled alike, by
    /// <see cref="ZstdDecompressor"/> (whole and with <see cref="ZstdDecompressor.DecompressPrefix"/>) and
    /// by <see cref="ZstdDecoder"/>, whose frame decodes in place when it holds it whole with room for it.
    /// Each by a new instance made on pinned memory dirtied with one byte, then another, and by an
    /// instance that decoded other frames before: the same whole destinations.
    /// </summary>
    [Fact]
    public void The_destination_past_the_content_depends_on_the_frame_alone()
    {
        var random = new Random(20261130);
        List<byte[]> frames = Frames(random);
        var mutator = new FrameMutator(random, frames);
        byte[] earlier = NativeZstd.Compress(DataKinds.Generate("mixed", 200_000, 78), new NativeZstdOptions { Quality = 19 });
        var reusedDecompressor = new ZstdDecompressor();
        var reusedDecoder = new ZstdDecoder();
        int differ = 0;
        string? first = null;
        for (int i = 0; i < Trials; i++)
        {
            byte[] frame = random.Next(3) == 0 ? frames[random.Next(frames.Count)] : mutator.Mutate(frames[random.Next(frames.Count)]);
            int capacity = random.Next(4) == 0 ? random.Next(1 << 16) : 400_000;
            int prefix = random.Next(capacity + 1);

            // A new instance for each, on memory dirtied with one byte, then another; then the instances kept.
            byte[][] whole = new byte[3][];
            byte[][] prefixes = new byte[3][];
            byte[][] inPlace = new byte[3][];
            for (int run = 0; run < 3; run++)
            {
                ZstdDecompressor decompressor;
                ZstdDecoder decoder;
                if (run < 2)
                {
                    DirtyPinnedHeap(run == 0 ? (byte)0x11 : (byte)0xEE);
                    decompressor = new ZstdDecompressor();
                    decoder = new ZstdDecoder();
                }
                else
                {
                    decompressor = reusedDecompressor;
                    decoder = reusedDecoder;
                    Assert.Equal(OperationStatus.Done, decompressor.Decompress(earlier, new byte[300_000], out _, out _));
                    decoder.Reset();
                    Assert.Equal(OperationStatus.Done, decoder.Decompress(earlier, new byte[300_000], out _, out _));
                    decoder.Reset();
                }

                whole[run] = Filled(capacity);
                decompressor.Decompress(frame, whole[run], out _, out _);
                prefixes[run] = Filled(prefix);
                decompressor.DecompressPrefix(frame, prefixes[run], default, out _);
                inPlace[run] = Filled(capacity);
                decoder.Decompress(frame, inPlace[run], out _, out _);
            }

            for (int run = 1; run < 3; run++)
            {
                foreach ((string what, byte[][] outputs) in new (string, byte[][])[] { ("Decompress", whole), ("DecompressPrefix", prefixes), ("ZstdDecoder", inPlace) })
                {
                    if (!outputs[0].AsSpan().SequenceEqual(outputs[run]))
                    {
                        differ++;
                        first ??= $"frame {i}, {what} into {outputs[0].Length} bytes: {(run == 1 ? "another dirtied memory" : "a reused instance")} writes another destination";
                    }
                }
            }
        }

        Assert.True(differ == 0, $"of {Trials} frames, {differ} destinations differ; first: {first}");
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
    /// The room past the content, which the fast loop's copies write into: a match of the last 3 bytes
    /// of a small dictionary given with the call, which the fast loop copies 32 bytes at a time from the
    /// buffer the decompressor copies such dictionaries into, then a short last sequence. What the copy
    /// read past the dictionary stays past the content, in the caller's destination: the margin after
    /// the dictionary, which must hold zeros, not the end of a larger dictionary given before.
    /// </summary>
    [Fact]
    public void The_room_past_the_content_holds_nothing_of_an_earlier_dictionary()
    {
        byte[] small = DataKinds.Generate("json", 100, 1);
        byte[] large = DataKinds.Generate("text", ZstdDecompressor.CopiedDictionaryMax, 2);
        large.AsSpan(small.Length).Fill(0xA5);
        byte[] frame = new FrameBuilder { WindowLog = 10, ContentSize = 6 }
            .Compressed([.. FrameBuilder.RawLiterals([]), .. FrameBuilder.RleSequences(new Seq(0, 3, 3 + 3), new Seq(0, 3, 2 + 3))], last: true)
            .Build();
        byte[] content = [small[^3], small[^2], small[^1], small[^2], small[^1], small[^2]];

        byte[] expected = Filled(64);
        Assert.Equal(OperationStatus.Done, new ZstdDecompressor().Decompress(frame, expected, small, out _, out int written));
        Assert.Equal(content, expected.AsSpan(0, written).ToArray());

        var reused = new ZstdDecompressor();
        byte[] largeFrame = NativeZstd.Compress(DataKinds.Generate("text", 5000, 3), new NativeZstdOptions { Quality = 3, Dictionary = NativeZstdDictionary.Create(large) });
        Assert.Equal(OperationStatus.Done, reused.Decompress(largeFrame, new byte[10_000], large, out _, out _));
        byte[] actual = Filled(64);
        Assert.Equal(OperationStatus.Done, reused.Decompress(frame, actual, small, out _, out _));
        Assert.True(expected.AsSpan().SequenceEqual(actual), $"past the content: {Convert.ToHexString(actual.AsSpan(written))}, a new decompressor's {Convert.ToHexString(expected.AsSpan(written))}");
    }

    /// <summary>
    /// <see cref="ZstdDecompressor.DecompressAsync"/> on frames written a frame per job: by a new
    /// decompressor, and by one whose workers decoded other frames before, with the array pool filled
    /// with one byte then another: the same content, and the same whole destination.
    /// </summary>
    [Fact]
    public async Task DecompressAsync_decodes_alike_whatever_its_workers_decoded_before()
    {
        var compressor = new ZstdCompressor(3) { JobFrames = ZstdJobFrames.Independent, JobSizeOverride = 256 << 10 };
        var reused = new ZstdDecompressor();
        int seed = 1;
        foreach (string kind in (string[])["text", "mixed", "repeats"])
        {
            byte[] content = DataKinds.Generate(kind, 1_300_000, seed++);
            byte[] frames = await CompressAsync(compressor, content);
            byte[] expected = Filled(content.Length + 100);
            Assert.Equal(content.Length, await new ZstdDecompressor().DecompressAsync(frames, expected, maxDegreeOfParallelism: 4, cancellationToken: TestContext.Current.CancellationToken));
            foreach (byte fill in (byte[])[0x11, 0xEE])
            {
                byte[] other = await CompressAsync(compressor, DataKinds.Generate("json", 1_300_000, seed++));
                await reused.DecompressAsync(other, new byte[1_400_000], maxDegreeOfParallelism: 4, cancellationToken: TestContext.Current.CancellationToken);
                Poison(fill);
                byte[] actual = Filled(content.Length + 100);
                Assert.Equal(content.Length, await reused.DecompressAsync(frames, actual, maxDegreeOfParallelism: 4, cancellationToken: TestContext.Current.CancellationToken));
                Assert.True(expected.AsSpan().SequenceEqual(actual), $"{kind}, pool filled with {fill:X2}: the destinations differ");
            }
        }
    }

    /// <summary>libzstd's frames of every kind, at several levels, with and without a declared size.</summary>
    private static List<byte[]> Frames(Random random)
    {
        var frames = new List<byte[]>();
        foreach (string kind in DataKinds.All)
        {
            foreach (int size in (int[])[1, 3000, 60_000, 300_000])
            {
                var options = new NativeZstdOptions { Quality = random.Next(-3, 20), AppendChecksum = random.Next(2) == 0, WindowLog = random.Next(2) == 0 ? 10 : 0 };
                frames.Add(NativeZstd.Compress(DataKinds.Generate(kind, size, frames.Count), options, noContentSize: random.Next(2) == 0));
            }
        }

        return frames;
    }

    /// <summary>
    /// The frame through a <see cref="ZstdStream"/>, over <paramref name="decoder"/> or the pool's,
    /// read in pieces of the sizes <paramref name="seed"/> draws: what it read, and how it ended.
    /// </summary>
    private static (string Verdict, byte[] Content) Read(ZstdDecoder? decoder, byte[] frame, int seed)
    {
        var random = new Random(seed);
        var content = new ArrayBufferWriter<byte>();
        using var input = new MemoryStream(frame);
        using ZstdStream zstd = decoder is null ? new ZstdStream(input, CompressionMode.Decompress) : new ZstdStream(input, decoder);
        try
        {
            while (content.WrittenCount < 4 << 20)
            {
                int room = random.Next(4) == 0 ? random.Next(1, 16) : random.Next(16, 70_000);
                int read = zstd.Read(content.GetSpan(room)[..room]);
                if (read == 0)
                {
                    return ("end", content.WrittenSpan.ToArray());
                }

                content.Advance(read);
            }

            return ("capped", content.WrittenSpan.ToArray());
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            return (e.GetType().Name + ": " + e.Message, content.WrittenSpan.ToArray());
        }
    }

    private static async Task<byte[]> CompressAsync(ZstdCompressor compressor, byte[] source)
    {
        byte[] destination = new byte[ZstdCompressor.GetMaxCompressedLength(source.Length) + (64 << 10)];
        int written = await compressor.CompressAsync(source, destination, maxDegreeOfParallelism: 4);
        return destination.AsSpan(0, written).ToArray();
    }

    /// <summary>A destination filled with the same byte for every decoder compared, so that what each writes past the content shows.</summary>
    private static byte[] Filled(int length)
    {
        byte[] destination = new byte[length];
        destination.AsSpan().Fill(0xC3);
        return destination;
    }

    /// <summary>Two arrays of each bucket of the shared pool up to 512 KiB, past ZstdStream's buffers, filled with <paramref name="fill"/>.</summary>
    private static void Poison(byte fill)
    {
        for (int size = 16; size <= 512 << 10; size <<= 1)
        {
            byte[] one = ArrayPool<byte>.Shared.Rent(size);
            byte[] two = ArrayPool<byte>.Shared.Rent(size);
            one.AsSpan().Fill(fill);
            two.AsSpan().Fill(fill);
            ArrayPool<byte>.Shared.Return(one);
            ArrayPool<byte>.Shared.Return(two);
        }
    }
}
