using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using Xunit;

namespace ManagedCompressions.Lz4.Tests;

/// <summary>
/// What an <see cref="Lz4Stream"/> and an <see cref="Lz4FrameDecoder"/> do with input that ends early,
/// input past their frames, frames by the hundred thousand, sizes that frames claim, arguments out of
/// range, and calls after the stream is disposed of. Other LZ4 frame decoders allocated buffers of the
/// largest block size for each frame header, so that a stream of tiny frames kept allocating (lz4-java,
/// CVE-2026-106450), or reserved memory for the size a block declared before any of it arrived (netty,
/// CVE-2026-42583). A stream disposed of returns its codec to a pool every stream of the process
/// shares: none of its calls may reach that codec again.
/// </summary>
public sealed class StreamMisuseTests
{
    private static readonly byte[] Content = MakeContent();
    private static readonly byte[] Frame = Compress(Content);

    [Fact]
    public void A_stream_that_ends_inside_a_frame_is_refused()
    {
        foreach (int length in new[] { 1, 4, 6, 7, Frame.Length / 2, Frame.Length - 4, Frame.Length - 1 })
        {
            using var lz4 = new Lz4Stream(new MemoryStream(Frame[..length]), CompressionMode.Decompress);
            Assert.Throws<InvalidDataException>(() => lz4.CopyTo(Stream.Null));
        }
    }

    [Fact]
    public void Bytes_past_the_frames_are_refused_rather_than_read_again()
    {
        foreach (byte[] tail in new[] { new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }, new byte[100], [0x04, 0x22, 0x4D] })
        {
            using var lz4 = new Lz4Stream(new MemoryStream([.. Frame, .. tail]), CompressionMode.Decompress);
            Assert.Throws<InvalidDataException>(() => lz4.CopyTo(Stream.Null));
        }
    }

    [Fact]
    public void Skippable_frames_by_the_hundred_thousand_are_read_in_a_loop()
    {
        byte[] skippable = new byte[8 * 200_000];
        for (int i = 0; i < 200_000; i++)
        {
            BitConverter.TryWriteBytes(skippable.AsSpan(i * 8), 0x184D2A50u + (uint)(i & 15));
        }

        using var lz4 = new Lz4Stream(new MemoryStream([.. skippable, .. Frame, .. skippable]), CompressionMode.Decompress);
        var read = new MemoryStream();
        lz4.CopyTo(read);
        Assert.True(Content.AsSpan().SequenceEqual(read.ToArray()));
    }

    /// <summary>
    /// A hundred thousand frames of 4 MiB blocks, each of one byte or none, read through one stream: the
    /// decoder's buffers are allocated once, for the bytes that arrive, not for the block size each
    /// header declares.
    /// </summary>
    [Fact]
    public void Tiny_frames_of_large_blocks_allocate_once()
    {
        var options = new Lz4FrameCompressionOptions { BlockSize = Lz4BlockSize.Max4MB, BlockChecksum = true, ContentChecksum = true };
        byte[] one = Encode(options, [0x2A]);
        byte[] none = Encode(options, []);
        Assert.Equal(0x70, one[5] & 0x70);
        var stream = new MemoryStream();
        for (int i = 0; i < 50_000; i++)
        {
            stream.Write(one);
            stream.Write(none);
        }

        stream.Position = 0;
        using var lz4 = new Lz4Stream(stream, CompressionMode.Decompress);
        byte[] buffer = new byte[4096];
        lz4.ReadExactly(buffer.AsSpan(0, 10));
        long before = GC.GetAllocatedBytesForCurrentThread();
        long total = 10;
        int read;
        while ((read = lz4.Read(buffer)) > 0)
        {
            Assert.True(buffer.AsSpan(0, read).IndexOfAnyExcept((byte)0x2A) < 0);
            total += read;
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(50_000, total);
        Assert.True(allocated < 1 << 20, $"{allocated} bytes allocated for 100,000 frames");
    }

    /// <summary>
    /// A frame of 4 MiB blocks whose first block declares a megabyte or more and sends a hundred bytes:
    /// the decoder holds room for what arrived, not for what the block declares. Then the rest in
    /// pieces, into a destination smaller than a block: the room grows with what the blocks need.
    /// </summary>
    [Fact]
    public void A_block_claims_no_memory_before_its_bytes_arrive()
    {
        var options = new Lz4FrameCompressionOptions { BlockSize = Lz4BlockSize.Max4MB };
        byte[] content = Lz4BlockTests.Shaped(new Random(9), 4 << 20, 2);
        byte[] frame = Encode(options, content);
        int header = 7;
        uint declared = BitConverter.ToUInt32(frame, header);
        Assert.InRange(declared, 1u << 20, 4u << 20);

        var decoder = new Lz4FrameDecoder();
        byte[] output = new byte[content.Length];
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(OperationStatus.NeedMoreData, decoder.Decompress(frame.AsSpan(0, header + 4 + 100), output.AsSpan(0, 1000), out int consumed, out int written));
        long claimed = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(claimed < 256 << 10, $"{claimed} bytes held for 100 bytes of a block that declares {declared}");

        // The rest in pieces, into destinations smaller than a block: the content reads back, and the
        // room grown along the way (some of it garbage once grown past) stays within twice the blocks'.
        int position = consumed;
        OperationStatus status;
        do
        {
            int room = Math.Min(output.Length - written, 100_000);
            status = decoder.Decompress(frame.AsSpan(position, Math.Min(frame.Length - position, 300_000)), output.AsSpan(written, room), out int taken, out int wrote);
            position += taken;
            written += wrote;
        }
        while (status is OperationStatus.NeedMoreData or OperationStatus.DestinationTooSmall);

        Assert.Equal(OperationStatus.Done, status);
        Assert.True(content.AsSpan().SequenceEqual(output.AsSpan(0, written)));
        long all = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(all < 16 << 20, $"{all} bytes for a frame of 4 MiB blocks gathered in pieces");
    }

    [Fact]
    public void Arguments_out_of_range_are_refused()
    {
        using var lz4 = new Lz4Stream(new MemoryStream(Frame), CompressionMode.Decompress);
        byte[] buffer = new byte[16];
        Assert.ThrowsAny<ArgumentException>(() => lz4.Read(buffer, 0, -1));
        Assert.ThrowsAny<ArgumentException>(() => lz4.Read(buffer, -1, 4));
        Assert.ThrowsAny<ArgumentException>(() => lz4.Read(buffer, 8, 9));
        Assert.ThrowsAny<ArgumentException>(() => lz4.Read(null!, 0, 1));
        using var compress = new Lz4Stream(Stream.Null, CompressionMode.Compress);
        Assert.ThrowsAny<ArgumentException>(() => compress.Write(buffer, 0, -1));
        Assert.ThrowsAny<ArgumentException>(() => compress.Write(buffer, 12, 5));
        Assert.ThrowsAny<ArgumentException>(() => compress.SetSourceLength(-1));
    }

    [Fact]
    public void A_stream_disposed_of_reaches_its_codec_no_more_while_another_stream_holds_it()
    {
        // Two decompressions in turn on a thread: the second takes from the pool the codec the first returned.
        var first = new Lz4Stream(new MemoryStream(Frame), CompressionMode.Decompress);
        first.CopyTo(Stream.Null);
        first.Dispose();
        using var second = new Lz4Stream(new MemoryStream(Frame), CompressionMode.Decompress);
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
        var compress = new Lz4Stream(firstOut, CompressionLevel.Optimal, leaveOpen: true);
        compress.Write(Content);
        compress.Dispose();
        var secondOut = new MemoryStream();
        using (var other = new Lz4Stream(secondOut, CompressionLevel.Optimal, leaveOpen: true))
        {
            other.Write(Content.AsSpan(0, 1000));
            Assert.Throws<ObjectDisposedException>(() => compress.Write(Content));
            Assert.Throws<ObjectDisposedException>(() => compress.WriteByte(1));
            Assert.Throws<ObjectDisposedException>(() => compress.Flush());
            Assert.Throws<ObjectDisposedException>(() => compress.SetSourceLength(10));
            Assert.Throws<ObjectDisposedException>(() => compress.WriteAsync(Content, TestContext.Current.CancellationToken).AsTask().GetAwaiter().GetResult());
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
        byte[] content = Lz4BlockTests.Shaped(new Random(79), 1_500_000, 2);
        await ManagedCompressions.Tests.ReadsAfterARefusal.CheckAsync(s => new Lz4Stream(s, CompressionMode.Decompress), content, Compress(content));
    }

    /// <summary>
    /// An underlying stream that holds nothing at all reads as empty, through every read, as .NET's
    /// streams read it; the first byte of a frame alone is still refused (see
    /// <see cref="ManagedCompressions.Tests.EmptyUnderlyingStreams"/>).
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task An_empty_underlying_stream_reads_as_empty() =>
        await ManagedCompressions.Tests.EmptyUnderlyingStreams.CheckAsync(s => new Lz4Stream(s, CompressionMode.Decompress), Compress(new byte[1000]));

    /// <summary>
    /// A stream used in the direction it was not opened for throws what .NET's streams throw, member by
    /// member: an invalid operation for a read or a write, not supported for a copy (see
    /// <see cref="ManagedCompressions.Tests.WrongDirection"/>).
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task The_wrong_direction_throws_as_with_dotnets_streams() =>
        await ManagedCompressions.Tests.WrongDirection.CheckAsync(s => new Lz4Stream(s, CompressionMode.Compress), s => new Lz4Stream(s, CompressionMode.Decompress));

    /// <summary>
    /// Disposed of on one thread while a read or a write runs on another, blocked in the underlying
    /// stream: the call keeps its codec and buffers, another call is refused, and the streams opened next
    /// get neither (see <see cref="ManagedCompressions.Tests.DisposalDuringACall"/>).
    /// </summary>
    [Fact]
    public void A_stream_disposed_of_during_a_call_on_another_thread_leaves_the_call_its_codec()
    {
        byte[] content = Lz4BlockTests.Shaped(new Random(77), 3_000_000, 2);
        ManagedCompressions.Tests.DisposalDuringACall.Read(s => new Lz4Stream(s, CompressionMode.Decompress), "_decoder", content, Compress(content));
        byte[] noise = new byte[3_000_000];
        new Random(78).NextBytes(noise);
        ManagedCompressions.Tests.DisposalDuringACall.Write(s => new Lz4Stream(s, CompressionLevel.Fastest), "_encoder", noise, Decompress);
        ManagedCompressions.Tests.DisposalDuringACall.Flush(s => new Lz4Stream(s, CompressionLevel.Fastest), "_encoder", noise, Decompress);
        ManagedCompressions.Tests.DisposalDuringACall.Flush(s => new Lz4Stream(s, CompressionLevel.Fastest, leaveOpen: true), "_encoder", noise, Decompress);
    }

    private static byte[] Decompress(byte[] frame)
    {
        using var lz4 = new Lz4Stream(new MemoryStream(frame), CompressionMode.Decompress);
        var content = new MemoryStream();
        lz4.CopyTo(content);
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
        var compressor = new Lz4FrameCompressor(new Lz4FrameCompressionOptions { ContentChecksum = true });
        byte[] frame = new byte[compressor.GetMaxCompressedLength(content.Length)];
        return frame[..compressor.Compress(content, frame)];
    }

    /// <summary>The frame an encoder writes for <paramref name="content"/> in one call, its block size the options' (the one-shot compressor picks its own).</summary>
    private static byte[] Encode(Lz4FrameCompressionOptions options, byte[] content)
    {
        var encoder = new Lz4FrameEncoder(options);
        byte[] frame = new byte[encoder.GetMaxCompressedLength(content.Length)];
        Assert.Equal(OperationStatus.Done, encoder.Compress(content, frame, out _, out int written, isFinalBlock: true));
        return frame[..written];
    }
}
