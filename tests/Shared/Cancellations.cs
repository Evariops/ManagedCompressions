using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Tests;

/// <summary>
/// A cancelled token given to a stream's asynchronous calls: each throws at once, as those of
/// System.IO.Compression's streams do, whether or not it would have come to the underlying stream, whose
/// buffers would otherwise hide the cancellation from it. The call has done nothing: the stream goes on
/// with the next one. Linked into each library's tests.
/// </summary>
internal static class Cancellations
{
    /// <param name="openWriter">A compressing stream over the underlying stream, left open.</param>
    /// <param name="openReader">A decompressing stream over the bytes written.</param>
    public static async Task CheckAsync(Func<Stream, Stream> openWriter, Func<Stream, Stream> openReader)
    {
        CancellationToken none = TestContext.Current.CancellationToken;
        byte[] content = new byte[600_000];
        var random = new Random(7);
        for (int i = 0; i < content.Length; i++)
        {
            content[i] = (byte)(random.Next(3) == 0 ? random.Next(256) : i >> 8);
        }

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var bytes = new MemoryStream();
        Stream writer = openWriter(bytes);
        await writer.WriteAsync(content.AsMemory(0, 200_000), none);
        await Throws(() => writer.WriteAsync(content.AsMemory(0, 10), cancelled.Token).AsTask());
        await Throws(() => writer.WriteAsync(content.AsMemory(0, 400_000), cancelled.Token).AsTask());
        await Throws(() => writer.WriteAsync(content, 0, 10, cancelled.Token));
        await Throws(() => writer.FlushAsync(cancelled.Token));
        await writer.WriteAsync(content.AsMemory(200_000), none);
        await writer.DisposeAsync();

        // Cancelled between two reads, with content decoded already or input in the buffer.
        using var later = new CancellationTokenSource();
        bytes.Position = 0;
        Stream reader = openReader(bytes);
        byte[] back = new byte[content.Length + 1];
        int read = await reader.ReadAsync(back.AsMemory(0, 1000), later.Token);
        Assert.True(read > 0);
        await later.CancelAsync();
        await Throws(() => reader.ReadAsync(back.AsMemory(read, 1000), later.Token).AsTask());
        await Throws(() => reader.ReadAsync(Memory<byte>.Empty, later.Token).AsTask());
        await Throws(() => reader.ReadAsync(back, read, 1000, later.Token));
        await Throws(() => reader.CopyToAsync(new MemoryStream(), later.Token));
        await Throws(() => reader.FlushAsync(later.Token));
        read += await reader.ReadAtLeastAsync(back.AsMemory(read), back.Length - read, throwOnEndOfStream: false, none);
        await reader.DisposeAsync();
        Assert.True(content.AsSpan().SequenceEqual(back.AsSpan(0, read)), "the content read back is another");

        // In the middle of a copy, by a destination that does not look at the token itself.
        using var copying = new CancellationTokenSource();
        reader = openReader(new MemoryStream(bytes.ToArray()));
        var destination = new CancellingStream(copying);
        await Throws(() => reader.CopyToAsync(destination, copying.Token));
        Assert.Equal(1, destination.Writes);

        static async Task Throws(Func<Task> call)
        {
            Task task = call();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.True(task.IsCanceled);
        }
    }

    /// <summary>A destination that cancels at its first write, and takes them all.</summary>
    private sealed class CancellingStream(CancellationTokenSource source) : MemoryStream
    {
        public int Writes { get; private set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Writes++;
            source.Cancel();
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
