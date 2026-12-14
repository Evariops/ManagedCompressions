using System;
using System.IO;
using System.IO.Compression;
using Xunit;

namespace ManagedCompressions.Brotli.Tests;

/// <summary>
/// What a <see cref="BrotliCompressionStream"/> does with input that ends early, input past its stream,
/// arguments out of range, and calls after it is disposed of: other wrappers looped forever on input
/// past the stream (Envoy, CVE-2024-32976) or on a negative length (zstd-jni, CVE-2026-89045). The
/// decoder's buffers go back to the shared array pool when the stream is disposed of: none of its calls
/// may reach them again.
/// </summary>
public sealed class StreamMisuseTests
{
    private static readonly byte[] Content = MakeContent();
    private static readonly byte[] Compressed = Compress(Content);

    [Fact]
    public void A_stream_that_ends_early_is_refused()
    {
        foreach (int length in new[] { 1, 4, Compressed.Length / 2, Compressed.Length - 1 })
        {
            using var brotli = new BrotliCompressionStream(new MemoryStream(Compressed[..length]), CompressionMode.Decompress);
            Assert.Throws<InvalidDataException>(() => brotli.CopyTo(Stream.Null));
        }
    }

    [Fact]
    public void Bytes_past_the_stream_end_the_read_rather_than_loop()
    {
        foreach (int extra in new[] { 1, 9, 100_000 })
        {
            byte[] input = [.. Compressed, .. new byte[extra]];
            using var brotli = new BrotliCompressionStream(new MemoryStream(input), CompressionMode.Decompress);
            var read = new MemoryStream();
            brotli.CopyTo(read);
            Assert.True(Content.AsSpan().SequenceEqual(read.ToArray()));
            Assert.Equal(0, brotli.Read(new byte[16]));
        }
    }

    [Fact]
    public void Arguments_out_of_range_are_refused()
    {
        using var brotli = new BrotliCompressionStream(new MemoryStream(Compressed), CompressionMode.Decompress);
        byte[] buffer = new byte[16];
        Assert.ThrowsAny<ArgumentException>(() => brotli.Read(buffer, 0, -1));
        Assert.ThrowsAny<ArgumentException>(() => brotli.Read(buffer, -1, 4));
        Assert.ThrowsAny<ArgumentException>(() => brotli.Read(buffer, 8, 9));
        Assert.ThrowsAny<ArgumentException>(() => brotli.Read(null!, 0, 1));
        using var compress = new BrotliCompressionStream(Stream.Null, CompressionMode.Compress);
        Assert.ThrowsAny<ArgumentException>(() => compress.Write(buffer, 0, -1));
        Assert.ThrowsAny<ArgumentException>(() => compress.Write(buffer, 12, 5));
    }

    [Fact]
    public void A_stream_disposed_of_reaches_its_buffers_no_more()
    {
        var first = new BrotliCompressionStream(new MemoryStream(Compressed), CompressionMode.Decompress);
        byte[] some = new byte[1000];
        first.ReadExactly(some);
        first.Dispose();

        // Another stream takes from the shared pool the buffers the first returned.
        using var second = new BrotliCompressionStream(new MemoryStream(Compressed), CompressionMode.Decompress);
        byte[] half = new byte[Content.Length / 2];
        second.ReadExactly(half);

        byte[] buffer = new byte[64];
        Assert.Throws<ObjectDisposedException>(() => first.Read(buffer));
        Assert.Throws<ObjectDisposedException>(() => first.Read(buffer, 0, buffer.Length));
        Assert.Throws<ObjectDisposedException>(() => first.ReadByte());
        Assert.Throws<ObjectDisposedException>(() => first.CopyTo(Stream.Null));
        Assert.Throws<ObjectDisposedException>(() => first.ReadAsync(buffer, TestContext.Current.CancellationToken).AsTask().GetAwaiter().GetResult());
        Assert.False(first.CanRead);
        first.Dispose();

        byte[] rest = new byte[Content.Length - half.Length];
        second.ReadExactly(rest);
        Assert.True(Content.AsSpan(0, half.Length).SequenceEqual(half));
        Assert.True(Content.AsSpan(half.Length).SequenceEqual(rest));

        var compress = new BrotliCompressionStream(new MemoryStream(), CompressionMode.Compress);
        compress.Write(Content.AsSpan(0, 1000));
        compress.Dispose();
        Assert.Throws<ObjectDisposedException>(() => compress.Write(Content));
        Assert.Throws<ObjectDisposedException>(() => compress.WriteByte(1));
        Assert.Throws<ObjectDisposedException>(() => compress.Flush());
    }

    /// <summary>
    /// A stream cut short, or with a byte changed, read again after its refusal, as a retry policy
    /// around a read loop does: the same refusal each time, nothing more given out (see
    /// <see cref="ManagedCompressions.Tests.ReadsAfterARefusal"/>).
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task A_stream_read_again_after_its_refusal_is_refused_again_with_nothing_more_given_out()
    {
        byte[] content = new byte[1_500_000];
        new Random(79).NextBytes(content.AsSpan(0, 500_000));
        await ManagedCompressions.Tests.ReadsAfterARefusal.CheckAsync(s => new BrotliCompressionStream(s, CompressionMode.Decompress), content, Compress(content));
    }

    /// <summary>
    /// An underlying stream that holds nothing at all reads as empty, through every read, as .NET's
    /// streams read it; the first byte of a stream alone is still refused (see
    /// <see cref="ManagedCompressions.Tests.EmptyUnderlyingStreams"/>).
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task An_empty_underlying_stream_reads_as_empty() =>
        await ManagedCompressions.Tests.EmptyUnderlyingStreams.CheckAsync(s => new BrotliCompressionStream(s, CompressionMode.Decompress), Compress(new byte[1000]));

    /// <summary>
    /// A stream used in the direction it was not opened for throws what .NET's streams throw, member by
    /// member: an invalid operation for a read or a write, not supported for a copy (see
    /// <see cref="ManagedCompressions.Tests.WrongDirection"/>).
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task The_wrong_direction_throws_as_with_dotnets_streams() =>
        await ManagedCompressions.Tests.WrongDirection.CheckAsync(s => new BrotliCompressionStream(s, CompressionMode.Compress), s => new BrotliCompressionStream(s, CompressionMode.Decompress));

    /// <summary>
    /// Disposed of on one thread while a read or a write runs on another, blocked in the underlying
    /// stream: the call keeps its codec and the decoder's pooled buffers, another call is refused, and the
    /// streams opened next get none of them (see <see cref="ManagedCompressions.Tests.DisposalDuringACall"/>).
    /// </summary>
    [Fact]
    public void A_stream_disposed_of_during_a_call_on_another_thread_leaves_the_call_its_codec()
    {
        byte[] content = new byte[3_000_000];
        new Random(77).NextBytes(content.AsSpan(0, 1_000_000));
        ManagedCompressions.Tests.DisposalDuringACall.Read(s => new BrotliCompressionStream(s, CompressionMode.Decompress), "_decoder", content, Compress(content));
        byte[] noise = new byte[3_000_000];
        new Random(78).NextBytes(noise);
        ManagedCompressions.Tests.DisposalDuringACall.Write(s => new BrotliCompressionStream(s, CompressionLevel.Fastest), "_encoder", noise, Decompress);
    }

    private static byte[] Decompress(byte[] stream)
    {
        using var brotli = new BrotliCompressionStream(new MemoryStream(stream), CompressionMode.Decompress);
        var content = new MemoryStream();
        brotli.CopyTo(content);
        return content.ToArray();
    }

    private static byte[] MakeContent()
    {
        byte[] content = new byte[300_000];
        new Random(5).NextBytes(content.AsSpan(0, 100_000));
        return content;
    }

    private static byte[] Compress(byte[] content)
    {
        byte[] stream = new byte[BrotliCompressor.GetMaxCompressedLength(content.Length)];
        Assert.True(new BrotliCompressor(5).TryCompress(content, stream, out int written));
        return stream[..written];
    }
}
