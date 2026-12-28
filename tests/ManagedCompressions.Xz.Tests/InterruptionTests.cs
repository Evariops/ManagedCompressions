using System;
using System.Buffers;
using System.Threading;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// A thread interrupted (<see cref="Thread.Interrupt"/>) while a codec on several threads waits for its
/// workers. The interruption is the caller's, not a worker's failure: it comes out of the call, once no
/// worker reads or writes the codec's buffers any more, and a reset begins anew.
/// </summary>
public sealed class InterruptionTests
{
    private const int BlockSize = 64 << 10;

    /// <summary>
    /// Three blocks in flight, whose workers are held. The end of their stream waits for them, and is
    /// interrupted over and over; or a reset does.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void An_interrupted_wait_lets_go_of_no_buffer_a_worker_uses(bool encodes, bool resets)
    {
        byte[] content = Shapes.Make(new Random(5), 3 * BlockSize, 2);
        byte[] room = new byte[content.Length + 4096];
        var options = new XzCompressionOptions { Preset = 0, BlockSize = BlockSize, MaxDegreeOfParallelism = 2 };
        Assert.Equal(OperationStatus.Done, new XzEncoder(options).Compress(content, room, out _, out int length, isFinalBlock: true));
        byte[] file = room[..length];

        using var held = new CountdownEvent(2);
        using var free = new ManualResetEventSlim();
        int working = 0;
        void Hold()
        {
            Interlocked.Increment(ref working);
            if (!free.IsSet)
            {
                held.Signal();
                free.Wait();
            }

            Interlocked.Decrement(ref working);
        }

        var encoder = new XzEncoder(options) { BlockFault = Hold };
        var decoder = new XzDecoder(new XzDecompressionOptions { MaxDegreeOfParallelism = 2 }) { BlockFault = Hold };

        // The blocks left to the workers, by a call that waits for none of them.
        if (encodes)
        {
            Assert.Equal(OperationStatus.Done, encoder.Compress(content, room, out _, out _, isFinalBlock: false));
        }
        else
        {
            Assert.Equal(OperationStatus.NeedMoreData, decoder.Decompress(file.AsSpan(0, length - 40), room, out _, out _));
        }

        held.Wait(TestContext.Current.CancellationToken);
        Exception? thrown = null;
        int left = -1;
        bool interrupted = false;
        var caller = new Thread(() =>
        {
            thrown = Record.Exception(() =>
            {
                if (resets)
                {
                    encoder.Reset();
                    decoder.Reset();
                }
                else if (encodes)
                {
                    encoder.Compress([], room, out _, out _, isFinalBlock: true);
                }
                else
                {
                    decoder.Decompress(file.AsSpan(length - 40), room, out _, out _);
                }
            });
            left = Volatile.Read(ref working);
            interrupted = Record.Exception(() => Thread.Sleep(1)) is ThreadInterruptedException;
        });
        caller.Start();
        for (int i = 0; i < 20; i++)
        {
            caller.Interrupt();
            Thread.Sleep(10);
        }

        Assert.True(caller.IsAlive, "the call ended while the workers were at work");
        free.Set();
        caller.Join();
        Assert.Equal(0, left);

        // A reset ends whatever interrupts it; the thread stays interrupted.
        Assert.True(interrupted, "the interruption is lost");
        if (resets)
        {
            Assert.Null(thrown);
        }
        else
        {
            Assert.IsType<ThreadInterruptedException>(thrown);
            if (encodes)
            {
                Assert.Throws<InvalidOperationException>(() => encoder.Compress([], room, out _, out _, isFinalBlock: true));
            }
            else
            {
                Assert.Throws<InvalidOperationException>(() => decoder.Decompress(file, room, out _, out _));
            }
        }

        // The next streams are whole.
        byte[] decoded = new byte[content.Length];
        for (int stream = 0; stream < 3; stream++)
        {
            encoder.Reset();
            decoder.Reset();
            Assert.Equal(OperationStatus.Done, encoder.Compress(content, room, out _, out int written, isFinalBlock: true));
            Assert.True(file.AsSpan().SequenceEqual(room.AsSpan(0, written)), $"stream {stream}: another file");
            Assert.Equal(OperationStatus.Done, decoder.Decompress(file, decoded, out _, out int size));
            Assert.Equal(content.Length, size);
            Assert.True(content.AsSpan().SequenceEqual(decoded), $"stream {stream}: another content");
        }
    }
}
