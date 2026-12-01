using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Xz.Tests;

/// <summary>
/// <see cref="XzStream"/> and <see cref="LzmaStream"/> over their lives: the codecs they take from their
/// pool and put back, and their disposal while an asynchronous operation runs.
/// </summary>
public sealed class StreamLifetimeTests
{
    /// <summary>
    /// A stream that creates its own codec takes it from a pool, and puts it back when disposed of: a
    /// reused encoder writes the bytes a new one writes, after a large content or a small one, and a
    /// reused decoder reads them back. One stream disposed of twice puts its codec back once, so that two
    /// streams open at once never share one.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(6)]
    public void PooledCodecsWriteAndReadAsNewOnes(int preset)
    {
        var random = new Random(53 + preset);
        byte[] large = Shapes.Make(random, 300_000, 3);
        byte[] small = Shapes.Make(random, 3_000, 2);
        CompressionLevel level = preset switch { 0 => CompressionLevel.Fastest, 6 => CompressionLevel.Optimal, _ => (CompressionLevel)(-1) };
        foreach (byte[] data in (byte[][])[large, small, large, small])
        {
            byte[] xz = Compress(data, s => new XzStream(s, new XzEncoder(preset), leaveOpen: true));
            byte[] lzma = Compress(data, s => new LzmaStream(s, new LzmaEncoder(preset), leaveOpen: true));
            if (preset == 1)
            {
                // No level is preset 1: the options of a new codec, which is not kept.
                Assert.Equal(xz, Compress(data, s => new XzStream(s, new XzCompressionOptions { Preset = 1 }, leaveOpen: true)));
                Assert.Equal(lzma, Compress(data, s => new LzmaStream(s, LzmaOptions.FromPreset(1), leaveOpen: true)));
            }
            else
            {
                Assert.Equal(xz, Compress(data, s => new XzStream(s, level, leaveOpen: true)));
                Assert.Equal(lzma, Compress(data, s => new LzmaStream(s, level, leaveOpen: true)));
            }

            Assert.True(data.AsSpan().SequenceEqual(Decompress(new XzStream(new MemoryStream(xz), CompressionMode.Decompress))));
            Assert.True(data.AsSpan().SequenceEqual(Decompress(new LzmaStream(new MemoryStream(lzma), CompressionMode.Decompress))));
        }

        var twice = new XzStream(new MemoryStream(), CompressionMode.Compress);
        twice.Write(small);
        twice.Dispose();
        twice.Dispose();
        var first = new MemoryStream();
        var second = new MemoryStream();
        using (var a = new XzStream(first, CompressionMode.Compress, leaveOpen: true))
        using (var b = new XzStream(second, CompressionMode.Compress, leaveOpen: true))
        {
            for (int at = 0; at < large.Length; at += 50_000)
            {
                a.Write(large, at, Math.Min(50_000, large.Length - at));
                b.Write(small);
            }
        }

        Assert.True(large.AsSpan().SequenceEqual(Decompress(new XzStream(new MemoryStream(first.ToArray()), CompressionMode.Decompress))));
        Assert.Equal(small.Length * ((large.Length + 49_999) / 50_000), Decompress(new XzStream(new MemoryStream(second.ToArray()), CompressionMode.Decompress)).Length);
    }

    /// <summary>
    /// Disposed of while an asynchronous read waits on the underlying stream, the stream does not give
    /// the buffer being filled back to the pool, from which another stream could rent it meanwhile.
    /// </summary>
    [Fact]
    public async Task DisposingDuringAPendingReadLeavesTheReadItsBuffer()
    {
        foreach (bool lzma in (bool[])[false, true])
        {
            var pending = new Pending();
            Stream stream = lzma ? new LzmaStream(pending, CompressionMode.Decompress) : new XzStream(pending, CompressionMode.Decompress);
            ValueTask<int> read = stream.ReadAsync(new byte[100], TestContext.Current.CancellationToken);
            Memory<byte> held = await pending.ReadStarted;
            Assert.False(ReturnedToThePool(held, stream.Dispose));
            pending.Complete(0);
            await Assert.ThrowsAnyAsync<Exception>(() => read.AsTask());
        }
    }

    /// <summary>
    /// Disposed of while an asynchronous write waits on the underlying stream, the stream does not end
    /// its content through the buffer being sent, nor give that buffer back to the pool.
    /// </summary>
    [Fact]
    public async Task DisposingDuringAPendingWriteLeavesTheWriteItsBuffer()
    {
        byte[] data = new byte[400_000];
        new Random(59).NextBytes(data);
        foreach (bool lzma in (bool[])[false, true])
        {
            var pending = new Pending();
            Stream stream = lzma ? new LzmaStream(pending, CompressionLevel.Fastest) : new XzStream(pending, CompressionLevel.Fastest);
            ValueTask write = stream.WriteAsync(data, TestContext.Current.CancellationToken);
            Memory<byte> held = await pending.WriteStarted;
            await Assert.ThrowsAsync<InvalidOperationException>(() => stream.FlushAsync(TestContext.Current.CancellationToken));
            Assert.False(ReturnedToThePool(held, stream.Dispose));
            Assert.Equal(0, pending.SynchronousWrites);
            pending.Complete(0);
            await Assert.ThrowsAnyAsync<Exception>(() => write.AsTask());
        }
    }

    private static byte[] Compress(byte[] data, Func<Stream, Stream> open)
    {
        var output = new MemoryStream();
        using (Stream stream = open(output))
        {
            stream.Write(data);
        }

        return output.ToArray();
    }

    private static byte[] Decompress(Stream stream)
    {
        using (stream)
        {
            var content = new MemoryStream();
            stream.CopyTo(content);
            return content.ToArray();
        }
    }

    /// <summary>
    /// Whether <paramref name="dispose"/> gives the array under <paramref name="buffer"/> back to
    /// <see cref="ArrayPool{T}.Shared"/>: the pool keeps, for this thread, the last array of a size it
    /// was given back, and rents it out again first. The thread's slot is emptied before.
    /// </summary>
    private static bool ReturnedToThePool(ReadOnlyMemory<byte> buffer, Action dispose)
    {
        Assert.True(MemoryMarshal.TryGetArray(buffer, out ArraySegment<byte> segment));
        byte[] array = segment.Array!;
        byte[] emptied = ArrayPool<byte>.Shared.Rent(array.Length);
        dispose();
        byte[] next = ArrayPool<byte>.Shared.Rent(array.Length);
        bool returned = ReferenceEquals(next, array);
        if (!returned)
        {
            ArrayPool<byte>.Shared.Return(next);
        }

        ArrayPool<byte>.Shared.Return(emptied);
        return returned;
    }

    /// <summary>
    /// A stream whose first asynchronous read or write waits until <see cref="Complete"/>, and tells
    /// which buffer it was handed; a second one meanwhile fails with an <see cref="IOException"/>, rather
    /// than wait for ever.
    /// </summary>
    private sealed class Pending : Stream
    {
        private readonly TaskCompletionSource<Memory<byte>> _readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Memory<byte>> _writeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<int> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Memory<byte>> ReadStarted => _readStarted.Task;

        public Task<Memory<byte>> WriteStarted => _writeStarted.Task;

        public int SynchronousWrites { get; private set; }

        public override bool CanRead => true;

        public override bool CanWrite => true;

        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public void Complete(int read) => _done.SetResult(read);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_readStarted.TrySetResult(buffer) && !_done.Task.IsCompleted)
            {
                throw new IOException("a second read reached the underlying stream while the first one ran");
            }

            return await _done.Task;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_writeStarted.TrySetResult(MemoryMarshal.AsMemory(buffer)) && !_done.Task.IsCompleted)
            {
                throw new IOException("a second write reached the underlying stream while the first one ran");
            }

            await _done.Task;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => SynchronousWrites++;

        public override void Write(ReadOnlySpan<byte> buffer) => SynchronousWrites++;

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
