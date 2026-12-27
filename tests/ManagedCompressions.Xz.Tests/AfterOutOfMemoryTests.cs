using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading.Tasks;
using ManagedCompressions.Tests;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// Codecs one of whose allocations failed, used again once there is memory. After a <c>Reset</c> they
/// write and read what new ones do; without one, they refuse, rather than go on without what the call
/// that threw had taken or given out.
/// </summary>
public sealed class AfterOutOfMemoryTests
{
    /// <summary>
    /// On several threads, the block a call has just handed to a worker keeps its buffer for itself,
    /// whatever fails after that: the next stream's blocks never share it.
    /// </summary>
    [Fact]
    public Task An_encoder_on_several_threads_writes_the_next_streams_whole() =>
        LimitedHeap.Run(80, () =>
        {
            const int BlockSize = 512 << 10;
            byte[] text = Shapes.Make(new Random(1), 6 * BlockSize, 2);
            byte[] output = new byte[3 << 20];
            byte[] decoded = new byte[5 * BlockSize];
            var decompressor = new XzDecompressor();
            int failures = 0;
            for (int kibibytes = 768; kibibytes < 4096; kibibytes += 256)
            {
                var encoder = new XzEncoder(new XzCompressionOptions { Preset = 0, BlockSize = BlockSize, MaxDegreeOfParallelism = 3 });
                if (!FailsShortOfMemory(kibibytes, () => encoder.Compress(text.AsSpan(0, 5 * BlockSize), output, out _, out _, isFinalBlock: true)))
                {
                    continue;
                }

                failures++;
                encoder.Reset();
                for (int file = 0; file < 2; file++)
                {
                    ReadOnlySpan<byte> content = text.AsSpan(file * (BlockSize / 2), 5 * BlockSize);
                    Assert.Equal(OperationStatus.Done, encoder.Compress(content, output, out _, out int written, isFinalBlock: true));
                    Assert.Equal(OperationStatus.Done, decompressor.Decompress(output.AsSpan(0, written), decoded, out _, out int size));
                    Assert.True(content.SequenceEqual(decoded.AsSpan(0, size)), $"{kibibytes} KiB left, file {file}: another content");
                }
            }

            Assert.True(failures > 5, $"{failures} failures");
        });

    /// <summary>Whether <paramref name="call"/> runs out of memory with some <paramref name="kibibytes"/> of it left; all of it is free again after.</summary>
    private static bool FailsShortOfMemory(int kibibytes, Action call)
    {
        List<byte[]>? ballast = LimitedHeap.LeaveOnly(kibibytes);
        try
        {
            call();
            return false;
        }
        catch (OutOfMemoryException)
        {
            return true;
        }
        finally
        {
            GC.KeepAlive(ballast);
            ballast = null;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
    }
}
