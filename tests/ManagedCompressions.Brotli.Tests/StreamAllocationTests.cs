using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using ManagedCompressions.Brotli.Tests.Support;
using ManagedCompressions.Tests;
using Xunit;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>
/// A ratchet: a new <see cref="BrotliCompressionStream"/> allocates nothing but itself once the pool holds
/// its codec and the shared array pool its buffer, and the bound below only ever goes down.
/// </summary>
[Collection(nameof(PoolCollection))]
public sealed class StreamAllocationTests
{
    /// <summary>Bytes a new warm stream may allocate: the stream object. Never raise it.</summary>
    private const long MaxBytesPerStream = 72;

    /// <summary>Contents whose encoder holds less than the pool keeps, at the default window.</summary>
    public static IEnumerable<TheoryDataRow<string, int, int>> Contents()
    {
        yield return new("json", 64 << 10, 1);
        yield return new("text", 64 << 10, 4);
        yield return new("mixed", 1 << 20, 5);
        yield return new("text", 64 << 10, 11);
    }

    public static IEnumerable<TheoryDataRow<string, int, int>> Streams()
    {
        yield return new("text", 400_000, 5);
        yield return new("json", 131_073, 11);
        yield return new("repeats", 4 << 20, 1);
        yield return new("mixed", 400_000, 9);
        yield return new("walk64", 1000, 0);
    }

    [Theory]
    [MemberData(nameof(Contents))]
    public void A_new_compressing_stream_allocates_only_itself(string kind, int size, int quality)
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        byte[] data = DataKinds.Generate(kind, size);
        var compressed = new MemoryStream(BrotliCompressor.GetMaxCompressedLength(size));
        void Compress()
        {
            compressed.SetLength(0);
            using var stream = new BrotliCompressionStream(compressed, quality, leaveOpen: true);
            stream.Write(data);
        }

        Compress();
        Compress();
        Assert.Equal(data, NativeBrotli.Decompress(compressed.ToArray(), size + 1).Output);
        long perStream = StreamAllocations.LeastPerStream(Compress, quality >= 10 ? 2 : 10);
        Assert.True(perStream <= MaxBytesPerStream, $"{kind} q{quality}: {perStream} bytes allocated per stream");
    }

    [Theory]
    [MemberData(nameof(Streams))]
    public void A_new_decompressing_stream_allocates_only_itself(string kind, int size, int quality)
    {
        Assert.SkipWhen(TestBuild.Debug, "allocations are a property of the optimized build");
        byte[] data = DataKinds.Generate(kind, size);
        var compressed = new MemoryStream(NativeBrotli.Compress(data, quality, 22), writable: false);
        byte[] output = new byte[size + 1];
        int total = 0;
        void Decompress()
        {
            compressed.Position = 0;
            using var stream = new BrotliCompressionStream(compressed, CompressionMode.Decompress, leaveOpen: true);
            total = 0;
            int read;
            while ((read = stream.Read(output, total, output.Length - total)) > 0)
            {
                total += read;
            }
        }

        Decompress();
        Decompress();
        Assert.Equal(size, total);
        Assert.True(data.AsSpan().SequenceEqual(output.AsSpan(0, size)));
        long perStream = StreamAllocations.LeastPerStream(Decompress, 20);
        Assert.True(perStream <= MaxBytesPerStream, $"{kind} q{quality}: {perStream} bytes allocated per stream");
    }
}
