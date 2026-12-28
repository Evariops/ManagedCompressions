using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Brotli.Tests.Support;
using Xunit;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>
/// A ratchet: a warm decompressor or compressor allocates nothing per stream, and the bound below only
/// ever goes down.
/// </summary>
public sealed class AllocationTests
{
    /// <summary>Bytes a warm decompressor may allocate per stream. Never raise it.</summary>
    private const long MaxBytesPerStream = 0;

    public static IEnumerable<TheoryDataRow<string, int, int>> Streams()
    {
        yield return new("text", 400_000, 5);
        yield return new("json", 131_073, 11);
        yield return new("repeats", 400_000, 1);
        yield return new("mixed", 400_000, 9);
        yield return new("urls", 4096, 11);
        yield return new("walk64", 1000, 0);
    }

    [Theory]
    [MemberData(nameof(Streams))]
    public void A_warm_decompressor_allocates_nothing(string kind, int size, int quality)
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        byte[] data = DataKinds.Generate(kind, size);
        byte[] stream = NativeBrotli.Compress(data, quality, 22);
        var decompressor = new BrotliDecompressor();
        byte[] output = new byte[size];
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(OperationStatus.Done, decompressor.Decompress(stream, output, out _, out _));
        }

        // The least of several rounds: an allocation the decoder makes shows in every round, while
        // the runtime's own (tiering, the test framework on a shared thread) come and go.
        const int Streams = 20;
        long perStream = long.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Streams; i++)
            {
                decompressor.Decompress(stream, output, out _, out _);
            }

            perStream = Math.Min(perStream, (GC.GetAllocatedBytesForCurrentThread() - before) / Streams);
        }

        Assert.True(perStream <= MaxBytesPerStream, $"{kind} q{quality}: {perStream} bytes allocated per stream");
    }

    public static IEnumerable<TheoryDataRow<string, int, int>> Contents()
    {
        foreach (int quality in new[] { 0, 1, 2, 3, 4, 5, 7, 9, 10, 11 })
        {
            yield return new("text", quality >= 10 ? 100_000 : 400_000, quality);
            yield return new("json", 2000, quality);
        }

        yield return new("mixed", 1 << 20, 4);
        yield return new("mixed", 1 << 20, 6);
    }

    [Theory]
    [MemberData(nameof(Contents))]
    public void A_warm_compressor_allocates_nothing(string kind, int size, int quality)
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        AssertAllocatesNothing(DataKinds.Generate(kind, size), quality, kind);
    }

    /// <summary>
    /// Random content of a few symbols, a genome's letters for one, or whose symbols change every 1,000 bytes:
    /// qualities 10 and 11 find many matches at each position of the first, and many kinds of block in the
    /// second, for which their buffers grow in the middle of a block.
    /// </summary>
    [Theory]
    [InlineData(2, false, 10)]
    [InlineData(2, false, 11)]
    [InlineData(4, false, 10)]
    [InlineData(4, false, 11)]
    [InlineData(16, true, 10)]
    [InlineData(16, true, 11)]
    public void A_warm_compressor_allocates_nothing_whatever_the_alphabet(int symbols, bool changing, int quality)
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        byte[] data = new byte[200_000];
        var random = new Random(1);
        int first = 0;
        for (int i = 0; i < data.Length; i++)
        {
            if (changing && i % 1000 == 0)
            {
                first = random.Next(256);
            }

            data[i] = (byte)(first + random.Next(symbols));
        }

        AssertAllocatesNothing(data, quality, $"{symbols} symbols{(changing ? ", changing" : "")}");
    }

    private static void AssertAllocatesNothing(byte[] data, int quality, string content)
    {
        var compressor = new BrotliCompressor(quality);
        byte[] output = new byte[BrotliCompressor.GetMaxCompressedLength(data.Length)];
        byte[] expected = NativeBrotli.Compress(data, quality, 22);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(OperationStatus.Done, compressor.Compress(data, output, out _, out int written));
            Assert.True(expected.AsSpan().SequenceEqual(output.AsSpan(0, written)), $"{content} q{quality}: not brotli's bytes");
        }

        int streams = quality >= 10 ? 2 : 10;
        long perStream = long.MaxValue;
        for (int round = 0; round < 3; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < streams; i++)
            {
                compressor.Compress(data, output, out _, out _);
            }

            perStream = Math.Min(perStream, (GC.GetAllocatedBytesForCurrentThread() - before) / streams);
        }

        Assert.True(perStream <= MaxBytesPerStream, $"{content} q{quality}: {perStream} bytes allocated per stream");
    }
}
