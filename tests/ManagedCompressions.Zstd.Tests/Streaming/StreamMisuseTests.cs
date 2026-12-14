using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using Xunit;

namespace ManagedCompressions.Zstd.Tests.Streaming;

/// <summary>
/// What a <see cref="ZstdStream"/> does with input that ends early, input past its frames, arguments out
/// of range, and calls after it is disposed of: other wrappers looped forever on the first two (dpkg,
/// CVE-2026-2219), and on a negative length (zstd-jni, CVE-2026-89045), or wrote through a codec they had
/// let go of (zstd-jni, CVE-2026-87877). A stream disposed of returns its codec to a pool every stream of
/// the process shares: none of its calls may reach that codec again.
/// </summary>
public sealed class StreamMisuseTests
{
    private static readonly byte[] Content = MakeContent();
    private static readonly byte[] Frame = Compress(Content);

    [Fact]
    public void A_stream_that_ends_inside_a_frame_is_refused()
    {
        foreach (int length in new[] { 1, 4, 6, Frame.Length / 2, Frame.Length - 1 })
        {
            using var zstd = new ZstdStream(new MemoryStream(Frame[..length]), CompressionMode.Decompress);
            Assert.Throws<InvalidDataException>(() => zstd.CopyTo(Stream.Null));
        }
    }

    [Fact]
    public void Bytes_past_the_frames_are_refused_rather_than_read_again()
    {
        using var zstd = new ZstdStream(new MemoryStream([.. Frame, 1, 2, 3, 4, 5, 6, 7, 8, 9]), CompressionMode.Decompress);
        Assert.Throws<InvalidDataException>(() => zstd.CopyTo(Stream.Null));
    }

    [Fact]
    public void Skippable_frames_by_the_hundred_thousand_are_read_in_a_loop()
    {
        byte[] skippable = new byte[8 * 200_000];
        for (int i = 0; i < 200_000; i++)
        {
            BitConverter.TryWriteBytes(skippable.AsSpan(i * 8), 0x184D2A50u);
        }

        using var zstd = new ZstdStream(new MemoryStream([.. skippable, .. Frame]), CompressionMode.Decompress);
        var read = new MemoryStream();
        zstd.CopyTo(read);
        Assert.True(Content.AsSpan().SequenceEqual(read.ToArray()));
    }

    [Fact]
    public void Arguments_out_of_range_are_refused()
    {
        using var zstd = new ZstdStream(new MemoryStream(Frame), CompressionMode.Decompress);
        byte[] buffer = new byte[16];
        Assert.ThrowsAny<ArgumentException>(() => zstd.Read(buffer, 0, -1));
        Assert.ThrowsAny<ArgumentException>(() => zstd.Read(buffer, -1, 4));
        Assert.ThrowsAny<ArgumentException>(() => zstd.Read(buffer, 8, 9));
        Assert.ThrowsAny<ArgumentException>(() => zstd.Read(null!, 0, 1));
        using var compress = new ZstdStream(Stream.Null, CompressionMode.Compress);
        Assert.ThrowsAny<ArgumentException>(() => compress.Write(buffer, 0, -1));
        Assert.ThrowsAny<ArgumentException>(() => compress.Write(buffer, 12, 5));
    }

    [Fact]
    public void A_stream_disposed_of_reaches_its_codec_no_more_while_another_stream_holds_it()
    {
        // Two decompressions in turn on a thread: the second takes from the pool the codec the first returned.
        var first = new ZstdStream(new MemoryStream(Frame), CompressionMode.Decompress);
        first.CopyTo(Stream.Null);
        first.Dispose();
        using var second = new ZstdStream(new MemoryStream(Frame), CompressionMode.Decompress);
        byte[] half = new byte[Content.Length / 2];
        second.ReadExactly(half);

        byte[] buffer = new byte[64];
        Assert.Throws<ObjectDisposedException>(() => first.Read(buffer));
        Assert.Throws<ObjectDisposedException>(() => first.Read(buffer, 0, buffer.Length));
        Assert.Throws<ObjectDisposedException>(() => first.ReadByte());
        Assert.Throws<ObjectDisposedException>(() => first.CopyTo(Stream.Null));
        Assert.Throws<ObjectDisposedException>(() => first.ReadAsync(buffer, TestContext.Current.CancellationToken).AsTask().GetAwaiter().GetResult());
        Assert.Throws<ObjectDisposedException>(() => first.Flush());
        Assert.Throws<ObjectDisposedException>(() => first.BaseStream);
        Assert.False(first.CanRead);
        first.Dispose();

        // The second stream reads on as if the first had never been called.
        byte[] rest = new byte[Content.Length - half.Length];
        second.ReadExactly(rest);
        Assert.Equal(0, second.Read(buffer));
        Assert.True(Content.AsSpan(0, half.Length).SequenceEqual(half));
        Assert.True(Content.AsSpan(half.Length).SequenceEqual(rest));

        // And the same for compression, whose encoders are pooled too.
        var firstOut = new MemoryStream();
        var compress = new ZstdStream(firstOut, CompressionLevel.Optimal, leaveOpen: true);
        compress.Write(Content);
        compress.Dispose();
        var secondOut = new MemoryStream();
        using (var other = new ZstdStream(secondOut, CompressionLevel.Optimal, leaveOpen: true))
        {
            other.Write(Content.AsSpan(0, 1000));
            Assert.Throws<ObjectDisposedException>(() => compress.Write(Content));
            Assert.Throws<ObjectDisposedException>(() => compress.WriteByte(1));
            Assert.Throws<ObjectDisposedException>(() => compress.Flush());
            Assert.Throws<ObjectDisposedException>(() => compress.SetSourceLength(10));
            other.Write(Content.AsSpan(1000));
        }

        Assert.True(firstOut.ToArray().AsSpan().SequenceEqual(secondOut.ToArray()));
    }

    /// <summary>
    /// A frame cut short, or with a byte changed, read again after its refusal, as a retry policy
    /// around a read loop does: the same refusal each time, nothing more given out (see
    /// <see cref="ManagedCompressions.Tests.ReadsAfterARefusal"/>).
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task A_frame_read_again_after_its_refusal_is_refused_again_with_nothing_more_given_out()
    {
        byte[] content = Support.DataKinds.Generate("text", 1_500_000, 79);
        await ManagedCompressions.Tests.ReadsAfterARefusal.CheckAsync(s => new ZstdStream(s, CompressionMode.Decompress), content, Compress(content));
    }

    /// <summary>
    /// An underlying stream that holds nothing at all reads as empty, through every read, as .NET's
    /// streams read it; the first byte of a frame alone is still refused (see
    /// <see cref="ManagedCompressions.Tests.EmptyUnderlyingStreams"/>).
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task An_empty_underlying_stream_reads_as_empty() =>
        await ManagedCompressions.Tests.EmptyUnderlyingStreams.CheckAsync(s => new ZstdStream(s, CompressionMode.Decompress), Compress(new byte[1000]));

    /// <summary>
    /// A stream used in the direction it was not opened for throws what .NET's streams throw, member by
    /// member: an invalid operation for a read or a write, not supported for a copy (see
    /// <see cref="ManagedCompressions.Tests.WrongDirection"/>).
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task The_wrong_direction_throws_as_with_dotnets_streams() =>
        await ManagedCompressions.Tests.WrongDirection.CheckAsync(s => new ZstdStream(s, CompressionMode.Compress), s => new ZstdStream(s, CompressionMode.Decompress));

    /// <summary>
    /// Disposed of on one thread while a read or a write runs on another, blocked in the underlying
    /// stream: the call keeps its codec and buffers, another call is refused, and the streams opened next
    /// get neither (see <see cref="ManagedCompressions.Tests.DisposalDuringACall"/>).
    /// </summary>
    [Fact]
    public void A_stream_disposed_of_during_a_call_on_another_thread_leaves_the_call_its_codec()
    {
        byte[] content = Support.DataKinds.Generate("text", 3_000_000, 77);
        ManagedCompressions.Tests.DisposalDuringACall.Read(s => new ZstdStream(s, CompressionMode.Decompress), "_decoder", content, Compress(content));
        byte[] noise = new byte[3_000_000];
        new Random(78).NextBytes(noise);
        ManagedCompressions.Tests.DisposalDuringACall.Write(s => new ZstdStream(s, CompressionLevel.Fastest), "_encoder", noise, Decompress);
        ManagedCompressions.Tests.DisposalDuringACall.Flush(s => new ZstdStream(s, CompressionLevel.Fastest), "_encoder", noise, Decompress);
        ManagedCompressions.Tests.DisposalDuringACall.Flush(s => new ZstdStream(s, CompressionLevel.Fastest, leaveOpen: true), "_encoder", noise, Decompress);
    }

    private static byte[] Decompress(byte[] frame)
    {
        using var zstd = new ZstdStream(new MemoryStream(frame), CompressionMode.Decompress);
        var content = new MemoryStream();
        zstd.CopyTo(content);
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
        byte[] frame = new byte[ZstdCompressor.GetMaxCompressedLength(content.Length)];
        Assert.Equal(OperationStatus.Done, new ZstdCompressor(3).Compress(content, frame, out _, out int written));
        return frame[..written];
    }
}
