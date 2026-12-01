using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading.Tasks;
using ManagedCompressions.Zstd.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zstd.Tests.Compression;

/// <summary>
/// The compressors write nothing past a destination too small for the frame, whatever its size: each
/// destination ends against an inaccessible page, so that a single byte written past it faults. libzstd
/// promises a frame into <c>ZSTD_compressBound</c> bytes only, and wrote a byte past a smaller destination
/// before 1.3.8 (CVE-2019-11922): here every size around the frame's is tried, down to nothing.
/// </summary>
public sealed class TightDestinationTests
{
    public static TheoryData<int> Levels() => [-5, -1, 1, 2, 3, 4, 5, 6, 7, 9, 12, 13, 16, 17, 19, 22];

    [Theory]
    [MemberData(nameof(Levels))]
    public void A_frame_is_written_whole_or_refused_without_a_byte_past_the_destination(int level)
    {
        var random = new Random(7000 + level);
        using var guarded = new GuardedBuffer(1 << 20);
        foreach (string kind in DataKinds.All)
        {
            foreach (int size in Sizes(level, random))
            {
                byte[] data = DataKinds.Generate(kind, size, random.Next());
                bool checksum = random.Next(2) == 0;
                bool longDistance = level >= 16 && random.Next(2) == 0;
                AssertTight(() => new ZstdCompressor(level) { AppendChecksum = checksum, LongDistanceMatching = longDistance }, data, guarded, random, $"{kind}, {size} bytes, level {level}");

                // With a dictionary: the content itself, raw, which every block can match.
                byte[] dictionary = DataKinds.Generate(kind, 4096, random.Next());
                AssertTight(() => new ZstdCompressor(level, dictionary), data, guarded, random, $"{kind}, {size} bytes, level {level}, dictionary");
            }
        }
    }

    [Theory]
    [InlineData(-3)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(9)]
    [InlineData(19)]
    public void The_stream_encoder_writes_its_frame_into_destinations_of_a_few_bytes(int level)
    {
        var random = new Random(7100 + level);
        using var guarded = new GuardedBuffer(1 << 16);
        foreach (string kind in DataKinds.All)
        {
            byte[] data = DataKinds.Generate(kind, random.Next(level >= 19 ? 50_000 : 300_000), random.Next());
            byte[] roomy = new byte[1 << 16];
            byte[] expected = Stream(new ZstdEncoder(level), data, () => roomy);

            // Each piece of destination, of 1 to 17 bytes, ends against the guard page.
            byte[] actual = Stream(new ZstdEncoder(level), data, () => guarded.AtEnd(random.Next(1, 18)));
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"{kind}, level {level}: the frame depends on the destinations' sizes");
            Assert.Equal(OperationStatus.Done, new ZstdDecompressor().Decompress(actual, new byte[data.Length], out _, out int decoded));
            Assert.Equal(data.Length, decoded);
        }
    }

    [Theory]
    [InlineData(ZstdJobFrames.Single)]
    [InlineData(ZstdJobFrames.Independent)]
    public async Task The_parallel_compressor_refuses_a_destination_too_small_without_a_byte_past_it(ZstdJobFrames frames)
    {
        var random = new Random(7200 + (int)frames);
        using var guarded = new GuardedBuffer(1 << 21);
        byte[] data = DataKinds.Generate("mixed", (1 << 20) + random.Next(1 << 18), random.Next());
        var compressor = new ZstdCompressor(3) { JobFrames = frames, JobSizeOverride = 256 << 10 };
        byte[] bounded = new byte[ZstdCompressor.GetMaxCompressedLength(data.Length)];
        int exact = await compressor.CompressAsync(data, bounded, cancellationToken: TestContext.Current.CancellationToken);
        foreach (int capacity in Capacities(exact, random))
        {
            Memory<byte> destination = guarded.MemoryAtEnd(capacity);
            if (capacity >= exact)
            {
                int written = await compressor.CompressAsync(data, destination, cancellationToken: TestContext.Current.CancellationToken);
                Assert.True(bounded.AsSpan(0, exact).SequenceEqual(destination.Span[..written]), $"capacity {capacity}");
            }
            else
            {
                await Assert.ThrowsAsync<ArgumentException>(async () => await compressor.CompressAsync(data, destination, cancellationToken: TestContext.Current.CancellationToken));
            }
        }
    }

    private static void AssertTight(Func<ZstdCompressor> create, byte[] data, GuardedBuffer guarded, Random random, string name)
    {
        ZstdCompressor compressor = create();
        byte[] bounded = new byte[ZstdCompressor.GetMaxCompressedLength(data.Length)];
        Assert.Equal(OperationStatus.Done, compressor.Compress(data, bounded, out _, out int exact));
        foreach (int capacity in Capacities(exact, random))
        {
            Span<byte> destination = guarded.AtEnd(capacity);
            OperationStatus status = compressor.Compress(data, destination, out int consumed, out int written);
            if (capacity >= exact)
            {
                Assert.Equal(OperationStatus.Done, status);
                Assert.True(bounded.AsSpan(0, exact).SequenceEqual(destination[..written]), $"{name}: capacity {capacity}");
            }
            else
            {
                Assert.True(status == OperationStatus.DestinationTooSmall, $"{name}: {status} into {capacity} bytes, {exact} needed");
                Assert.Equal(0, consumed);
                Assert.Equal(0, written);
            }
        }
    }

    /// <summary>Destination sizes around the frame's: nothing, the header's sizes, and each of the last bytes short.</summary>
    private static IEnumerable<int> Capacities(int exact, Random random)
    {
        var sizes = new SortedSet<int> { 0, 1, 2, 5, 6, 9, 14, 18, exact / 2, exact, exact + 1, random.Next(exact + 1) };
        for (int shortBy = 1; shortBy <= 12; shortBy++)
        {
            sizes.Add(exact - shortBy);
        }

        sizes.RemoveWhere(size => size < 0 || size > exact + 1);
        return sizes;
    }

    private static int[] Sizes(int level, Random random) => level >= 16
        ? [random.Next(300), random.Next(1000, 20_000), 131_072 + random.Next(9_000)]
        : [random.Next(300), random.Next(1000, 20_000), 131_072 + random.Next(200_000)];

    private delegate Span<byte> Destination();

    private static byte[] Stream(ZstdEncoder encoder, byte[] data, Destination next)
    {
        var output = new List<byte>();
        ReadOnlySpan<byte> rest = data;
        OperationStatus status;
        do
        {
            Span<byte> destination = next();
            status = encoder.Compress(rest, destination, out int consumed, out int written, isFinalBlock: true);
            output.AddRange(destination[..written]);
            rest = rest[consumed..];
        }
        while (status == OperationStatus.DestinationTooSmall);

        Assert.Equal(OperationStatus.Done, status);
        Assert.True(rest.IsEmpty);
        return [.. output];
    }
}
