using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading.Tasks;
using ManagedCompressions.Tests;
using ManagedCompressions.Zstd.Tests.Support;
using Xunit;

namespace ManagedCompressions.Zstd.Tests.Compression;

/// <summary>
/// A compressor or an encoder one of whose allocations failed, used again once there is memory: its
/// buffers grow with the contents, and none may be thought larger than it is.
/// </summary>
public sealed class AfterOutOfMemoryTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(16)]
    public Task A_compressor_whose_buffers_could_not_grow_compresses_the_next_content(int level) =>
        LimitedHeap.Run(96, () =>
        {
            byte[] small = DataKinds.Generate("json", 1000, 1);
            byte[] large = DataKinds.Generate("mixed", 128 << 10, 2);
            byte[] output = new byte[ZstdCompressor.GetMaxCompressedLength(large.Length)];
            byte[] decoded = new byte[large.Length];
            var decompressor = new ZstdDecompressor();
            int failures = 0;
            for (int kibibytes = 0; kibibytes < 1600; kibibytes += 32)
            {
                var compressor = new ZstdCompressor(level);
                Assert.Equal(OperationStatus.Done, compressor.Compress(small, output, out _, out _));
                List<byte[]>? ballast = LimitedHeap.LeaveOnly(kibibytes);
                try
                {
                    compressor.Compress(large, output, out _, out _);
                }
                catch (OutOfMemoryException)
                {
                    failures++;
                }

                GC.KeepAlive(ballast);
                ballast = null;
                GC.Collect();
                for (int i = 0; i < 2; i++)
                {
                    Assert.Equal(OperationStatus.Done, compressor.Compress(large, output, out _, out int written));
                    Assert.Equal(OperationStatus.Done, decompressor.Decompress(output.AsSpan(0, written), decoded, out _, out int size));
                    Assert.True(large.AsSpan().SequenceEqual(decoded.AsSpan(0, size)), $"L{level}, {kibibytes} KiB left: another content");
                }
            }

            Assert.True(failures > 5, $"L{level}: {failures} failures");
        });
}
