using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static ManagedCompressions.Xz.Tests.NativeLzma;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// <see cref="XzDecompressor.DecompressAsync"/>, its blocks on several threads, against
/// <see cref="XzDecompressor.Decompress"/>: the same content, the same verdicts.
/// </summary>
public sealed class XzDecompressAsyncTests
{
    [Fact]
    public async Task DecodesBlocksInParallel()
    {
        var random = new Random(61);
        byte[] data = Shapes.Make(random, 3_000_000, 5);
        var compressor = new XzCompressor(new XzCompressionOptions { Preset = 1, BlockSize = 200_000 });
        byte[] file = new byte[XzCompressor.GetMaxCompressedLength(data.Length, compressor.BlockSize)];
        file = file.AsSpan(0, await compressor.CompressAsync(data, file, 4, TestContext.Current.CancellationToken)).ToArray();
        var decompressor = new XzDecompressor();
        foreach (int degree in (int[])[0, 1, 2, 7])
        {
            byte[] back = new byte[data.Length + random.Next(3)];
            Assert.Equal(data.Length, await decompressor.DecompressAsync(file, back, degree, TestContext.Current.CancellationToken));
            Assert.True(data.AsSpan().SequenceEqual(back.AsSpan(0, data.Length)), $"degree {degree}");
            Assert.Equal(XzError.None, decompressor.LastError);
        }
    }

    /// <summary>Files of every layout, concatenated, cut short, corrupted, into destinations of any size: the verdicts of <see cref="XzDecompressor.Decompress"/>.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task TheVerdictsAreDecompresss(int seed)
    {
        var random = new Random(seed * 104_729);
        var serial = new XzDecompressor();
        var parallel = new XzDecompressor();
        for (int trial = 0; trial < 40; trial++)
        {
            ulong filter = XzSamples.Filters[random.Next(XzSamples.Filters.Length)];
            int length = random.Next(3) == 0 ? random.Next(300) : random.Next(200_000);
            byte[] data = Shapes.Make(random, length, filter == 0 ? random.Next(Shapes.Count) : 8);
            var layout = (XzSamples.Layout)(random.Next(3) == 0 ? random.Next(4) : (int)XzSamples.Layout.Threads);
            byte[] file = XzSamples.Encode(data, random.Next(4), XzSamples.Checks[random.Next(4)], filter, XzSamples.Option(filter, random), layout, random);
            if (random.Next(3) == 0)
            {
                file = XzSamples.Concatenate(random, file, XzSamples.Encode(data, 0, Check.Crc64, 0, 0, (XzSamples.Layout)random.Next(4), random));
            }

            for (int m = 0; m < 8; m++)
            {
                byte[] input = (byte[])file.Clone();
                if (m % 4 is 1 or 3)
                {
                    for (int e = random.Next(1, 3); e > 0; e--)
                    {
                        input[random.Next(input.Length)] ^= (byte)(1 << random.Next(8));
                    }
                }

                if (m % 4 == 2)
                {
                    input = input.AsSpan(0, random.Next(input.Length + 1)).ToArray();
                }

                int room = m >= 4 ? random.Next((2 * length) + 2) : (2 * length) + 100;
                byte[] expected = new byte[room];
                OperationStatus status = serial.Decompress(input, expected, out _, out int written);
                byte[] actual = new byte[room];
                string because = $"seed {seed}, trial {trial}, case {m}, {layout}, {room} bytes of room";
                try
                {
                    int result = await parallel.DecompressAsync(input, actual, random.Next(2, 6), TestContext.Current.CancellationToken);
                    Assert.True(status == OperationStatus.Done, $"{because}: Decompress says {status} ({serial.LastError})");
                    Assert.Equal(written, result);
                    Assert.True(expected.AsSpan(0, written).SequenceEqual(actual.AsSpan(0, written)), because);
                }
                catch (Exception e) when (e is InvalidDataException or ArgumentException)
                {
                    Assert.True(status != OperationStatus.Done, $"{because}: DecompressAsync threw {e.Message}");
                    Assert.Equal(status == OperationStatus.DestinationTooSmall, e is ArgumentException);
                }

                Assert.Equal(serial.LastError, parallel.LastError);
            }
        }
    }

    [Fact]
    public async Task ACancelledCallStartsNothing()
    {
        byte[] data = Shapes.Make(new Random(67), 400_000, 2);
        byte[] file = XzSamples.Encode(data, 1, Check.Crc64, 0, 0, XzSamples.Layout.Threads, new Random(67));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await new XzDecompressor().DecompressAsync(file, new byte[data.Length], 4, cancelled.Token));
    }

    /// <summary>
    /// A worker that cannot be started, once others are: the exception comes once they have ended, and the
    /// destination is the caller's again.
    /// </summary>
    [Fact]
    public async Task AWorkerThatCannotStartLeavesNoneWriting()
    {
        byte[] data = Shapes.Make(new Random(73), 12 << 20, 2);
        byte[] file = new byte[data.Length];
        var compressor = new XzCompressor(new XzCompressionOptions { Preset = 0, BlockSize = 128 << 10 });
        file = file.AsSpan(0, await compressor.CompressAsync(data, file, cancellationToken: TestContext.Current.CancellationToken)).ToArray();
        int workers = 0;
        var decompressor = new XzDecompressor
        {
            WorkerFault = () =>
            {
                if (++workers == 3)
                {
                    // Late enough for the two others to be at work.
                    Thread.Sleep(5);
                    throw new OutOfMemoryException("A fault, for the test.");
                }
            },
        };
        byte[] back = new byte[data.Length];
        await Assert.ThrowsAsync<OutOfMemoryException>(async () => await decompressor.DecompressAsync(file, back, 4, TestContext.Current.CancellationToken));
        byte[] left = (byte[])back.Clone();
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.True(left.AsSpan().SequenceEqual(back), "a worker still wrote after the call");

        // The decompressor goes on.
        decompressor.WorkerFault = null;
        Assert.Equal(data.Length, await decompressor.DecompressAsync(file, back, 4, TestContext.Current.CancellationToken));
        Assert.True(data.AsSpan().SequenceEqual(back));
    }

    /// <summary>
    /// The token stops the blocks not started yet, on the calling thread too: one after the other there, or
    /// again there once a worker's has failed.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ACancelledCallStopsBetweenTwoBlocks(int degree)
    {
        byte[] data = Shapes.Make(new Random(79), 400_000, 2);
        byte[] file = new byte[data.Length];
        var compressor = new XzCompressor(new XzCompressionOptions { Preset = 0, BlockSize = 200_000 });
        file = file.AsSpan(0, await compressor.CompressAsync(data, file, cancellationToken: TestContext.Current.CancellationToken)).ToArray();
        file[file.Length * 3 / 4] ^= 0x40;

        // Read once by the pass through the file, once for each of its two blocks, the second damaged, then
        // from its start again; or, on one thread, from its start alone.
        using var source = new CancellingMemory(file, degree == 1 ? 1 : 4);
        ValueTask<int> call = new XzDecompressor().DecompressAsync(source.Memory, new byte[data.Length], degree, source.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await call);
    }

    /// <summary>A file whose <paramref name="last"/>th reading cancels the token.</summary>
    private sealed class CancellingMemory(byte[] file, int last) : MemoryManager<byte>
    {
        private readonly CancellationTokenSource _source = new();
        private int _readings;

        public CancellationToken Token => _source.Token;

        /// <summary>The file, without a reading for its length.</summary>
        public override Memory<byte> Memory => CreateMemory(file.Length);

        public override Span<byte> GetSpan()
        {
            if (Interlocked.Increment(ref _readings) == last)
            {
                _source.Cancel();
            }

            return file;
        }

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing) => _source.Dispose();
    }

    /// <summary>
    /// Every error comes in the task, as an async method's, whichever path finds it: the pass on the
    /// calling thread (a file cut short, blocks without sizes, one thread), the workers (a block left to
    /// them that fails), a destination too small, a token cancelled before the call. None is thrown by
    /// the call itself.
    /// </summary>
    [Fact]
    public async Task EveryErrorComesInTheTask()
    {
        var random = new Random(71);
        byte[] data = Shapes.Make(random, 600_000, 2);
        byte[] sized = XzSamples.Encode(data, 1, Check.Crc64, 0, 0, XzSamples.Layout.Threads, random);
        byte[] unsized = XzSamples.Encode(data, 1, Check.Crc64, 0, 0, XzSamples.Layout.Blocks, random);
        byte[] damaged = (byte[])sized.Clone();
        damaged[damaged.Length / 2] ^= 0x40;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        foreach (int degree in (int[])[1, 4])
        {
            foreach ((byte[] file, int room, CancellationToken token, Type expected) in new (byte[], int, CancellationToken, Type)[]
            {
                (sized[..^7], data.Length, default, typeof(InvalidDataException)),
                (unsized[..^7], data.Length, default, typeof(InvalidDataException)),
                (damaged, data.Length, default, typeof(InvalidDataException)),
                (sized, data.Length - 1, default, typeof(ArgumentException)),
                (unsized, data.Length - 1, default, typeof(ArgumentException)),
                (sized, data.Length, cancelled.Token, typeof(TaskCanceledException)),
            })
            {
                var decompressor = new XzDecompressor();
                ValueTask<int> call = default;
                Exception? thrown = Record.Exception(() => call = decompressor.DecompressAsync(file, new byte[room], degree, token));
                Assert.True(thrown is null, $"degree {degree}, {expected.Name}: the call threw {thrown?.GetType().Name}");
                Exception? faulted = await Record.ExceptionAsync(async () => await call);
                Assert.IsType(expected, faulted, exactMatch: false);
            }
        }
    }
}
