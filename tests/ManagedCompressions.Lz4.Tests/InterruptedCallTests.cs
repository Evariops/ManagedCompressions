using System;
using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Threading;
using ManagedCompressions.Lz4.Internal;
using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// <see cref="Thread.Interrupt"/> on the thread of a call that shares its work: the call goes on to its
/// end, as on one thread, which waits for nothing; the memory is the caller's again when it returns; and
/// the interruption is still there, for the thread's next wait.
/// </summary>
/// <remarks>Alone in the process, as <see cref="BlocksOnThreadsTests"/>: the pool's threads must come.</remarks>
[Collection(nameof(AloneCollection))]
public sealed class InterruptedCallTests
{
    private const int Kb64 = 64 << 10;

    /// <summary>
    /// The work closed while a thread of the pool is in it, the caller interrupted before the wait and
    /// again and again during it: closed only once that thread has left.
    /// </summary>
    [Fact]
    public void No_thread_is_in_the_work_once_closed_by_an_interrupted_caller() => OnItsOwnThread(() =>
    {
        for (int round = 0; round < 20; round++)
        {
            var work = new Held();
            Exception? thrown = Record.Exception(work.CloseInterrupted);
            Assert.Equal(0, work.Inside);
            Assert.Null(thrown);
            Assert.True(TakeInterruption(), $"round {round}: the interruption is lost");
        }
    });

    /// <summary>
    /// Frames whose first block is short, which ends the sharing while the pool's threads decode the
    /// others: the content is whole, and the destination no longer written once the call has returned.
    /// </summary>
    [Fact]
    public void An_interrupted_decoder_returns_once_the_blocks_are_done()
    {
        byte[] data = Lz4FrameEncoderTests.Record(new Random(81_000), (24 * Kb64) + 1000);
        var encoder = new Lz4FrameEncoder(new Lz4FrameCompressionOptions { IndependentBlocks = true });
        byte[] frame = new byte[encoder.GetMaxCompressedLength(data.Length) + 1000];
        encoder.Compress(data.AsSpan(0, 1000), frame, out _, out int length, isFinalBlock: false);
        encoder.Flush(frame.AsSpan(length), out int flushed);
        length += flushed;
        encoder.Compress(data.AsSpan(1000), frame.AsSpan(length), out _, out int rest, isFinalBlock: true);
        frame = frame[..(length + rest)];

        OnItsOwnThread(() =>
        {
            var decoder = new Lz4FrameDecoder(new Lz4FrameDecompressionOptions { MaxDegreeOfParallelism = 4 });
            decoder.Shared.FirstGroupOnly = true;
            byte[] back = new byte[data.Length];
            for (int call = 0; call < 400; call++)
            {
                Thread.CurrentThread.Interrupt();
                OperationStatus status = decoder.Decompress(frame, back, out int consumed, out int written);
                Assert.Equal((OperationStatus.Done, frame.Length, data.Length), (status, consumed, written));
                Assert.True(data.AsSpan().SequenceEqual(back), $"call {call}");
                Assert.True(TakeInterruption(), $"call {call}: the interruption is lost");
            }
        });
    }

    /// <summary>Every group but the first left to the pool's threads, which the interrupted caller waits for: the frame, then its content.</summary>
    [Fact]
    public void An_interrupted_call_waits_for_the_blocks_of_the_other_threads() => OnItsOwnThread(() =>
    {
        byte[] data = Lz4FrameEncoderTests.Record(new Random(82_000), 1_500_000);
        Lz4FrameCompressionOptions Options(int degree) => new() { Level = 3, IndependentBlocks = true, MaxDegreeOfParallelism = degree };
        var one = new Lz4FrameCompressor(Options(1));
        byte[] expected = new byte[one.GetMaxCompressedLength(data.Length)];
        int length = one.Compress(data, expected);

        var compressor = new Lz4FrameCompressor(Options(4));
        var decoder = new Lz4FrameDecoder(new Lz4FrameDecompressionOptions { MaxDegreeOfParallelism = 4 });
        compressor.Shared.FirstGroupOnly = true;
        decoder.Shared.FirstGroupOnly = true;
        byte[] frame = new byte[expected.Length];
        byte[] back = new byte[data.Length];
        for (int call = 0; call < 20; call++)
        {
            Thread.CurrentThread.Interrupt();
            Assert.True(compressor.TryCompress(data, frame, out int written));
            Assert.True(expected.AsSpan(0, length).SequenceEqual(frame.AsSpan(0, written)), $"call {call}: another frame");
            Assert.True(TakeInterruption(), $"call {call}: the compressor lost the interruption");

            Thread.CurrentThread.Interrupt();
            Assert.Equal(OperationStatus.Done, decoder.Decompress(frame.AsSpan(0, written), back, out _, out _));
            Assert.True(data.AsSpan().SequenceEqual(back), $"call {call}: another content");
            Assert.True(TakeInterruption(), $"call {call}: the decoder lost the interruption");
        }
    });

    /// <summary>
    /// The content checksum on another thread, of linked blocks, which nothing else shares: a call that
    /// leaves the frame in its middle, then one that ends it; and a decoder reset after either reads a valid
    /// frame.
    /// </summary>
    [Fact]
    public void An_interrupted_decoder_waits_for_the_content_checksum() => OnItsOwnThread(() =>
    {
        byte[] data = Lz4FrameEncoderTests.Record(new Random(83_000), 12 << 20);
        var compressor = new Lz4FrameCompressor(new Lz4FrameCompressionOptions { BlockSize = Lz4BlockSize.Max1MB, ContentChecksum = true });
        byte[] frame = new byte[compressor.GetMaxCompressedLength(data.Length)];
        frame = frame[..compressor.Compress(data, frame)];
        var decoder = new Lz4FrameDecoder(new Lz4FrameDecompressionOptions { MaxDegreeOfParallelism = 2 });
        byte[] back = new byte[data.Length];
        for (int call = 0; call < 30; call++)
        {
            int room = call % 2 == 0 ? 5 << 20 : back.Length;
            Thread.CurrentThread.Interrupt();
            Exception? thrown = Record.Exception(() => Assert.Equal(
                room < back.Length ? OperationStatus.DestinationTooSmall : OperationStatus.Done,
                decoder.Decompress(frame, back.AsSpan(0, room), out _, out _)));
            bool interrupted = TakeInterruption();

            decoder.Reset();
            OperationStatus status = decoder.Decompress(frame, back, out _, out int written);
            Assert.True(status == OperationStatus.Done, $"call {call}: a valid frame is refused, {status} {decoder.LastError}");
            Assert.True(data.AsSpan().SequenceEqual(back.AsSpan(0, written)), $"call {call}: another content");
            Assert.Null(thrown);
            Assert.True(interrupted, $"call {call}: the interruption is lost");
        }
    });

    /// <summary>The same of a compressor, whose helper hashes the source: a frame, and one that does not fit, given up half-way.</summary>
    [Fact]
    public void An_interrupted_compressor_waits_for_the_content_checksum() => OnItsOwnThread(() =>
    {
        byte[] data = Lz4FrameEncoderTests.Record(new Random(84_000), 12 << 20);
        Lz4FrameCompressionOptions Options(int degree) => new() { Level = -20, BlockSize = Lz4BlockSize.Max1MB, ContentChecksum = true, MaxDegreeOfParallelism = degree };
        var one = new Lz4FrameCompressor(Options(1));
        byte[] expected = new byte[one.GetMaxCompressedLength(data.Length)];
        int length = one.Compress(data, expected);
        var compressor = new Lz4FrameCompressor(Options(2));
        byte[] frame = new byte[expected.Length];
        for (int call = 0; call < 20; call++)
        {
            Thread.CurrentThread.Interrupt();
            Assert.False(compressor.TryCompress(data, frame.AsSpan(0, 1000), out _));
            Assert.True(TakeInterruption(), $"call {call}: the interruption is lost");

            Thread.CurrentThread.Interrupt();
            Assert.True(compressor.TryCompress(data, frame, out int written));
            Assert.True(expected.AsSpan(0, length).SequenceEqual(frame.AsSpan(0, written)), $"call {call}: another frame");
            Assert.True(TakeInterruption(), $"call {call}: the interruption is lost");
        }
    });

    /// <summary>Whether the thread was interrupted and has not been told yet; it is told here.</summary>
    private static bool TakeInterruption()
    {
        try
        {
            Thread.Sleep(1);
            return false;
        }
        catch (ThreadInterruptedException)
        {
            return true;
        }
    }

    /// <summary>Runs <paramref name="body"/> on a thread of its own: no other test's waits are interrupted.</summary>
    private static void OnItsOwnThread(Action body)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                body();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        });
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    /// <summary>Groups a thread of the pool stays in for some milliseconds after the caller has begun to close the work.</summary>
    private sealed class Held : SharedWork
    {
        private int _inside;
        private volatile bool _released;

        /// <summary>The threads in <see cref="Work"/>.</summary>
        public int Inside => Volatile.Read(ref _inside);

        public void CloseInterrupted()
        {
            Thread caller = Thread.CurrentThread;
            try
            {
                Open(groups: 4, helpers: 2);
                Assert.True(SpinWait.SpinUntil(() => Inside > 0, TimeSpan.FromSeconds(60)), "no thread of the pool came");
                new Thread(() =>
                {
                    for (int i = 0; i < 5; i++)
                    {
                        Thread.Sleep(2);
                        caller.Interrupt();
                    }

                    _released = true;
                }).Start();
                caller.Interrupt();
            }
            finally
            {
                Close();
            }
        }

        protected override void Work(int worker, int group)
        {
            Interlocked.Increment(ref _inside);
            while (!_released)
            {
                Thread.Yield();
            }

            Interlocked.Decrement(ref _inside);
        }
    }
}
