using System;
using System.IO;
using System.Threading.Tasks;
using ManagedCompressions.Brotli.Tests.Support;
using ManagedCompressions.Internal;
using ManagedCompressions.Tests;
using Xunit;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>What the pool of the streams' encoders keeps, in a process that has little memory.</summary>
public sealed class PoolMemoryTests
{
    /// <summary>
    /// Five streams of 8 MiB open at once at the default quality, then an array of 114 MiB, in a heap of 240:
    /// the encoders kept, of some 30 MiB each, left no room for it, even after a full collection.
    /// </summary>
    [Fact]
    public Task The_encoders_kept_leave_a_small_heap_to_the_application() =>
        LimitedHeap.Run(240, () =>
        {
            Compress();
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            Assert.Equal(114 << 20, new byte[114 << 20].Length);
        });

    [Theory]
    [InlineData(0, 4, 24)]
    [InlineData(240, 16, 24)]
    [InlineData(767, 2, 24)]
    [InlineData(768, 2, 48)]
    [InlineData(768, 1, 48)]
    [InlineData(1536, 4, 48)]
    [InlineData(6143, 16, 24)]
    [InlineData(6144, 16, 48)]
    [InlineData(6144, 64, 48)]
    public void An_encoder_keeps_less_where_there_is_less_memory(int mebibytes, int processors, int kept) =>
        Assert.Equal((long)kept << 20, PoolLimits.GrownLimitOf((long)mebibytes << 20, processors));

    /// <summary>The streams, in a method of their own, as a local lives to the end of its method in Debug.</summary>
    private static void Compress()
    {
        byte[] piece = DataKinds.Generate("text", 1 << 20);
        var streams = new BrotliCompressionStream[5];
        for (int i = 0; i < streams.Length; i++)
        {
            streams[i] = new BrotliCompressionStream(Stream.Null, System.IO.Compression.CompressionMode.Compress);
            for (int written = 0; written < 8; written++)
            {
                streams[i].Write(piece);
            }
        }

        foreach (BrotliCompressionStream stream in streams)
        {
            stream.Dispose();
        }
    }
}
