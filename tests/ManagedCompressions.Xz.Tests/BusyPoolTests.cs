using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
using ManagedCompressions.Tests;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>A thread pool with no thread to give, for as long as a codec on several threads is at work.</summary>
public sealed class BusyPoolTests
{
    private const int BlockSize = 64 << 10;

    /// <summary>
    /// The pool may be held to a number of threads, all of them in calls that wait for its workers: the
    /// calling thread then compresses and decodes the blocks no worker has begun, and the calls end. In a
    /// process of its own, whose pool is taken whole.
    /// </summary>
    [Fact]
    public Task Codecs_end_without_a_thread_of_the_pool() =>
        LimitedHeap.Run(512, () =>
        {
            byte[] content = Shapes.Make(new Random(6), 9 * BlockSize, 2);
            byte[] file = new byte[2 * content.Length];
            byte[] decoded = new byte[content.Length];
            var options = new XzCompressionOptions { Preset = 0, BlockSize = BlockSize };
            Assert.Equal(OperationStatus.Done, new XzEncoder(options).Compress(content, file, out _, out int length, isFinalBlock: true));
            byte[] expected = file[..length];

            // Not disposed of: this test may itself hold a thread of the pool, and the last of the waits below
            // then begins once it has ended.
            var free = new ManualResetEventSlim();
            ThreadPool.GetMinThreads(out int threads, out int ports);
            Assert.True(ThreadPool.SetMaxThreads(threads, ports));
            for (int i = 0; i < threads; i++)
            {
                ThreadPool.UnsafeQueueUserWorkItem(static free => free.Wait(), free, preferLocal: false);
            }

            Assert.True(SpinWait.SpinUntil(() => FreeThreads() == 0, TimeSpan.FromSeconds(30)), "the pool has threads left");
            options.MaxDegreeOfParallelism = 3;
            int written = 0;
            int size = 0;
            Exception? thrown = null;
            var caller = new Thread(() => thrown = Record.Exception(() =>
            {
                var encoder = new XzEncoder(options);
                Assert.Equal(OperationStatus.Done, encoder.Compress(content, file, out _, out written, isFinalBlock: true));
                Assert.InRange(encoder.IdleWorkerCount, 0, 1);
                var decoder = new XzDecoder(new XzDecompressionOptions { MaxDegreeOfParallelism = 3 });
                Assert.Equal(OperationStatus.Done, decoder.Decompress(expected, decoded, out _, out size));
                Assert.Equal(1, decoder.IdleWorkerCount);
            }))
            { IsBackground = true };
            caller.Start();
            bool ended = caller.Join(TimeSpan.FromSeconds(30));
            Assert.Equal(0, FreeThreads());
            free.Set();
            Assert.True(ended, "the calls wait for a thread of the pool");
            Assert.Null(thrown);
            Assert.True(expected.AsSpan().SequenceEqual(file.AsSpan(0, written)), "another file");
            Assert.True(content.AsSpan().SequenceEqual(decoded.AsSpan(0, size)), "another content");
        });

    private static int FreeThreads()
    {
        ThreadPool.GetAvailableThreads(out int threads, out _);
        return threads;
    }
}
